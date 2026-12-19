using Flowbit.Infrastructure.Entities;
using Flowbit.Infrastructure.Repositories;
using Flowbit.Service.Models;
using Flowbit.Service.Services;
using Flowbit.Shared.Models;
using Npgsql;
using Xunit;
using static Flowbit.Tests.LeaseRoundTestData;

namespace Flowbit.Tests;

/// <summary>
/// PERF-01 phase 4: without a guaranteed share, a lease round chooses the jobs the round it replaced
/// chose, in the same order, and writes the same job and attempt rows. Each case builds a queue in a
/// database of its own, runs <see cref="ReferenceLeaseRound"/> in a transaction that is rolled back,
/// then the repository's round, and compares. The generated queues run many rounds, changing leased
/// jobs in between, so that later rounds meet recovered leases, retries, and instances at their cap.
/// </summary>
[Collection(PostgresApiCollection.Name)]
public sealed class LeaseRoundComparisonTests(PostgresApiFixture fixture)
{
    [Theory]
    [InlineData(20261218)]
    [InlineData(20261219)]
    [InlineData(20261220)]
    public async Task GeneratedQueues_EveryRoundChoosesWhatTheReplacedRoundChose(int seed)
    {
        await using var database = await ComparisonDatabase.CreateAsync(fixture.ConnectionString, "lease_round");
        var random = new Random(seed);
        await GenerateAsync(database, random);

        var seen = new Coverage();
        for (var round = 0; round < 60; round++)
        {
            int[] counts = [1, 3, 8, 32];
            var maxCount = counts[random.Next(counts.Length)];
            int[] activityCounts = [0, Math.Max(1, maxCount / 2), maxCount];
            int[] caps = [1, 2, 4];
            int[] shares = [0, 1, int.MaxValue];
            var request = new WorkflowJobLeaseRequest(
                $"comparison-{seed}-{round}",
                maxCount,
                activityCounts[random.Next(activityCounts.Length)],
                caps[random.Next(caps.Length)],
                LeaseDuration,
                shares[random.Next(shares.Length)]);

            var leased = await CompareRoundAsync(database, request);
            await seen.AddAsync(database, leased);
            await ChangeLeasedJobsAsync(database, leased, random);
        }

        // The generated queues reach the cases: every state a round can lease from, both classes in
        // one round, jobs with and without an instance, share jobs, and several priorities.
        Assert.True(seen.Queued > 0, "No queued job was leased.");
        Assert.True(seen.Retried > 0, "No retried job was leased.");
        Assert.True(seen.RecoveredRunning > 0, "No expired running lease was recovered.");
        Assert.True(seen.RecoveredResults > 0, "No expired result-ready lease was recovered.");
        Assert.True(seen.RoundsWithBothClasses > 0, "No round leased both classes.");
        Assert.True(seen.WithoutInstance > 0, "No job without an instance was leased.");
        Assert.True(seen.ShareJobs > 0, "No share job was leased.");
        Assert.True(seen.Priorities.Count > 1, "Only one priority was leased.");
    }

    [Fact]
    public async Task MoreKeysThanTheFrontierHolds()
    {
        await using var database = await ComparisonDatabase.CreateAsync(fixture.ConnectionString, "lease_round");
        var (definition, instances) = await AddInstancesAsync(database, "many-keys", 300);
        await AddJobsAsync(database, instances.SelectMany((instance, index) => new[]
        {
            NewJob(definition, instance, WorkflowJobClasses.Control, dueDaysAgo: 1 + index % 7),
            NewJob(definition, instance, WorkflowJobClasses.Activity, dueDaysAgo: 1 + index % 5)
        }));

        foreach (var maxCount in new[] { 1, 8, 32 })
        {
            var leased = await CompareRoundAsync(database, Request(maxCount, maxCount));
            Assert.Equal(maxCount, leased.Length);
        }
    }

    [Fact]
    public async Task OneInstanceWithMoreDueJobsAtTheHeadThanTheFrontierHolds()
    {
        await using var database = await ComparisonDatabase.CreateAsync(fixture.ConnectionString, "lease_round");
        var (definition, instances) = await AddInstancesAsync(database, "busy-head", 4);
        // 300 due jobs of one instance stand before the other three instances' jobs, so the first 64
        // due jobs hold one fairness key where a round asks for eight.
        await AddJobsAsync(database, Enumerable.Range(0, 300)
            .Select(index => NewJob(definition, instances[0], WorkflowJobClasses.Control, dueDaysAgo: 30, dueOffsetSeconds: index))
            .Concat(instances.Skip(1).Select(instance => NewJob(definition, instance, WorkflowJobClasses.Control, dueDaysAgo: 2)))
            .Concat(Enumerable.Range(0, 200)
                .Select(index => NewJob(definition, instances[0], WorkflowJobClasses.Activity, dueDaysAgo: 30, dueOffsetSeconds: index)))
            .Concat(instances.Skip(1).Select(instance => NewJob(definition, instance, WorkflowJobClasses.Activity, dueDaysAgo: 2))));

        // Control jobs take all four keys, so the activity jobs wait for the next round.
        var first = await CompareRoundAsync(database, Request(8, 8));
        Assert.Equal(4, first.Length);
        await CompleteAsync(database, first);
        var second = await CompareRoundAsync(database, Request(8, 8));
        Assert.Equal(4, second.Length);
    }

    [Fact]
    public async Task PrioritiesAndJobsDueLater()
    {
        await using var database = await ComparisonDatabase.CreateAsync(fixture.ConnectionString, "lease_round");
        var (definition, instances) = await AddInstancesAsync(database, "priorities", 120);
        await AddJobsAsync(database, instances.SelectMany((instance, index) => new[]
        {
            // A third of the jobs are due later, also in the highest priority.
            NewJob(definition, instance, WorkflowJobClasses.Control, dueDaysAgo: index % 3 == 0 ? -5 : 1 + index % 9, priority: index % 4 - 1),
            NewJob(definition, instance, WorkflowJobClasses.Activity, dueDaysAgo: index % 3 == 1 ? -5 : 1 + index % 9, priority: index % 3)
        }));

        var leased = await CompareRoundAsync(database, Request(32, 32));
        Assert.Equal(32, leased.Length);
        await using var db = database.CreateDbContext();
        var jobs = db.WorkflowJobs.Where(job => leased.Contains(job.Id)).ToList();
        Assert.All(jobs, job => Assert.True(job.DueAt <= DateTimeOffset.UtcNow));
        // Control jobs come first, and the highest priority leads.
        Assert.Equal(2, jobs.Single(job => job.Id == leased[0]).Priority);
        Assert.Equal(WorkflowJobClasses.Control, jobs.Single(job => job.Id == leased[0]).QueueClass);
    }

    [Fact]
    public async Task InstancesAtTheirCapShareJobsAndOneKeyAcrossBothClasses()
    {
        await using var database = await ComparisonDatabase.CreateAsync(fixture.ConnectionString, "lease_round");
        var (definition, instances) = await AddInstancesAsync(database, "bounds", 6);
        var jobs = new List<WorkflowJobEntity>();
        // Instance 0 runs two activity jobs with a live lease and has more queued.
        jobs.AddRange(Enumerable.Range(0, 2).Select(_ => Running(NewJob(definition, instances[0], WorkflowJobClasses.Activity, 3), expiresInDays: 1)));
        jobs.AddRange(Enumerable.Range(0, 3).Select(_ => NewJob(definition, instances[0], WorkflowJobClasses.Activity, 3)));
        // Instance 1 has a due control job and a due activity job: one key, so one job in a round.
        jobs.Add(NewJob(definition, instances[1], WorkflowJobClasses.Control, 2));
        jobs.Add(NewJob(definition, instances[1], WorkflowJobClasses.Activity, 4));
        // Instance 2: an expired running lease, instance 3: an expired result, instance 4: an exhausted lease.
        jobs.Add(Running(NewJob(definition, instances[2], WorkflowJobClasses.Activity, 2), expiresInDays: -1));
        jobs.Add(Running(NewJob(definition, instances[3], WorkflowJobClasses.Activity, 2), expiresInDays: -1, resultReady: true));
        jobs.Add(Running(NewJob(definition, instances[4], WorkflowJobClasses.Activity, 2), expiresInDays: -1, attempts: 4));
        // Without an instance the workflow key is the fairness key: a timer start, a delivery job of a
        // small broadcast, and two share jobs.
        jobs.Add(NewJob(definition, null, WorkflowJobClasses.Control, 5, kind: WorkflowJobKinds.TimerStart));
        jobs.Add(NewJob(definition, null, WorkflowJobClasses.Activity, 4, kind: WorkflowJobKinds.SignalBroadcastDeliver, phase: SignalBroadcastWriter.DeliverPhase));
        jobs.Add(NewJob(definition, null, WorkflowJobClasses.Activity, 6, kind: WorkflowJobKinds.SignalBroadcastDeliver, phase: SignalDeliveryShares.SharePhase));
        jobs.Add(NewJob(definition, null, WorkflowJobClasses.Activity, 7, kind: WorkflowJobKinds.SignalBroadcastDeliver, phase: SignalDeliveryShares.SharePhase));
        await AddJobsAsync(database, jobs);

        var exhausted = jobs[9].Id;
        var all = new List<long>();
        foreach (var shares in new[] { 0, 1, int.MaxValue, int.MaxValue })
        {
            var leased = await CompareRoundAsync(database, Request(8, 8, maxPerInstance: 2, maxSignalShareCount: shares));
            Assert.DoesNotContain(exhausted, leased);
            all.AddRange(leased);
        }

        // The capped instance's queued jobs stayed queued, and the exhausted lease became an incident.
        await using var db = database.CreateDbContext();
        Assert.Equal(3, db.WorkflowJobs.Count(job => job.InstanceId == instances[0] && job.Status == WorkflowJobStatuses.Queued));
        Assert.Equal(WorkflowJobStatuses.Incident, db.WorkflowJobs.Single(job => job.Id == exhausted).Status);
        Assert.Contains(jobs[7].Id, all);
        Assert.Contains(jobs[8].Id, all);
    }

    [Fact]
    public void TheLoadTestsRankingCheckTimesTheStatementTheWorkerRuns()
    {
        // sql/lease-ranking.sql carries a copy of the ranking statement with numbered parameters.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AGENTS.md")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var script = File.ReadAllText(Path.Combine(
            root.FullName, "Flowbit", "tools", "LifecycleLoadTest", "sql", "lease-ranking.sql"));
        var statement = WorkflowJobRepository.QueuedCandidatesSql
            .Replace("@queue_class", "$1")
            .Replace("@signal_shares_allowed", "$2")
            .Replace("@enforce_instance_cap", "$3")
            .Replace("@max_per_instance", "$4")
            .Replace("@frontier_limit", "$5")
            .Replace("@candidate_limit", "$6");
        static string Squeeze(string text) =>
            string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains(Squeeze(statement), Squeeze(script));
        Assert.DoesNotContain("@", Squeeze(statement));
    }

    /// <summary>
    /// Runs the reference round in a transaction that is rolled back, then the repository's round, and
    /// expects the same job ids in the same order with the same job and attempt rows.
    /// </summary>
    private static async Task<long[]> CompareRoundAsync(ComparisonDatabase database, WorkflowJobLeaseRequest request)
    {
        long[] expected;
        string[] expectedRows;
        await using (var connection = await database.DataSource.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            expected = [.. await ReferenceLeaseRound.LeaseAsync(connection, transaction, request, CancellationToken.None)];
            expectedRows = await RowsAsync(connection, transaction, expected);
            await transaction.RollbackAsync();
        }

        await using var db = database.CreateDbContext();
        var repository = new WorkflowJobRepository(db, database.DataSource);
        var leases = await repository.LeaseRunnableAsync(request, CancellationToken.None);
        var actual = leases.Select(lease => lease.Job.Id).ToArray();
        Assert.Equal(expected, actual);

        await using var after = await database.DataSource.OpenConnectionAsync();
        Assert.Equal(expectedRows, await RowsAsync(after, null, actual));
        // Each lease names the attempt it wrote.
        Assert.All(leases, lease =>
        {
            Assert.Equal(request.WorkerId, lease.Job.WorkerId);
            Assert.Equal(lease.LeaseToken, lease.Job.LeaseToken);
            Assert.Equal(lease.LeaseGeneration, lease.Job.LeaseGeneration);
            Assert.Equal(lease.AttemptNumber, lease.Job.AttemptCount);
        });
        return actual;
    }

    /// <summary>The leased jobs and their attempts as text, without tokens and times.</summary>
    private static async Task<string[]> RowsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long[] ids)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT j."Id" || ' ' || j."Status" || ' attempts ' || j."AttemptCount" || ' generation ' || j."LeaseGeneration"
                   || ' worker ' || coalesce(j."WorkerId", '-') || ' started ' || (j."StartedAt" IS NOT NULL)
                   || ' [' || coalesce((
                       SELECT string_agg(a."AttemptNumber" || ':' || a."Status" || ':' || a."LeaseGeneration" || ':'
                                         || coalesce(a."WorkerId", '-') || ':' || coalesce(a."FailureCode", '-'),
                                         ', ' ORDER BY a."AttemptNumber")
                       FROM flowbit.workflow_job_attempts AS a
                       WHERE a."JobId" = j."Id"), '') || ']'
            FROM flowbit.workflow_jobs AS j
            WHERE j."Id" = ANY(@ids)
            ORDER BY j."Id"
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("ids", ids);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return [.. rows];
    }

    private static async Task GenerateAsync(ComparisonDatabase database, Random random)
    {
        var definitions = new List<WorkflowDefinitionEntity>();
        var instances = new List<(WorkflowDefinitionEntity Definition, long Id)>();
        for (var index = 0; index < 4; index++)
        {
            var (definition, ids) = await AddInstancesAsync(database, $"generated-{index}", 12);
            definitions.Add(definition);
            instances.AddRange(ids.Select(id => (definition, id)));
        }

        var jobs = new List<WorkflowJobEntity>();
        for (var index = 0; index < 500; index++)
        {
            var queueClass = random.Next(2) == 0 ? WorkflowJobClasses.Control : WorkflowJobClasses.Activity;
            // Some instances own many jobs, and a few jobs share a due time.
            var owner = instances[(int)(Math.Pow(random.NextDouble(), 2) * instances.Count)];
            var withoutInstance = random.Next(100) < 15;
            var definition = withoutInstance ? definitions[random.Next(definitions.Count)] : owner.Definition;
            var due = random.Next(100) < 30 ? -random.Next(1, 10) : random.Next(1, 10);
            var priority = random.Next(100) switch { < 80 => 0, < 90 => 5, _ => -3 };
            var job = withoutInstance
                ? queueClass == WorkflowJobClasses.Control
                    ? NewJob(definition, null, queueClass, due, priority, WorkflowJobKinds.TimerStart)
                    : NewJob(definition, null, queueClass, due, priority, WorkflowJobKinds.SignalBroadcastDeliver,
                        random.Next(2) == 0 ? SignalBroadcastWriter.DeliverPhase : SignalDeliveryShares.SharePhase)
                : NewJob(definition, owner.Id, queueClass, due, priority, dueOffsetSeconds: random.Next(4) * 3600);
            switch (random.Next(100))
            {
                case < 5:
                    job.Status = WorkflowJobStatuses.Retry;
                    job.AttemptCount = random.Next(1, 4);
                    break;
                case < 12:
                    Running(job, expiresInDays: -1, attempts: random.Next(1, 4));
                    break;
                case < 16:
                    Running(job, expiresInDays: -1, resultReady: true);
                    break;
                case < 20:
                    Running(job, expiresInDays: 1);
                    break;
                case < 22:
                    Running(job, expiresInDays: -1, attempts: 4);
                    break;
                case < 25:
                    job.Status = WorkflowJobStatuses.Completed;
                    job.CompletedAt = DateTimeOffset.UtcNow.AddDays(-1);
                    break;
            }

            jobs.Add(job);
        }

        await AddJobsAsync(database, jobs);
    }

    /// <summary>
    /// Changes some of the jobs a round leased, so that later rounds find completed work, retries,
    /// and leases and results to recover.
    /// </summary>
    private static async Task ChangeLeasedJobsAsync(ComparisonDatabase database, long[] leased, Random random)
    {
        foreach (var group in leased.GroupBy(_ => random.Next(6)))
        {
            var sql = group.Key switch
            {
                0 or 1 => """
                    UPDATE flowbit.workflow_jobs
                    SET "Status" = 'completed', "CompletedAt" = clock_timestamp(), "WorkerId" = NULL, "LeaseToken" = NULL, "LeaseExpiresAt" = NULL
                    WHERE "Id" = ANY(@ids)
                    """,
                2 => """
                    UPDATE flowbit.workflow_jobs SET "LeaseExpiresAt" = clock_timestamp() - interval '1 day'
                    WHERE "Id" = ANY(@ids)
                    """,
                3 => """
                    UPDATE flowbit.workflow_jobs
                    SET "Status" = 'resultReady', "ResultReadyAt" = clock_timestamp(), "LeaseExpiresAt" = clock_timestamp() - interval '1 day'
                    WHERE "Id" = ANY(@ids)
                    """,
                4 => """
                    UPDATE flowbit.workflow_jobs
                    SET "Status" = 'retry', "DueAt" = clock_timestamp() - interval '1 day', "WorkerId" = NULL, "LeaseToken" = NULL, "LeaseExpiresAt" = NULL
                    WHERE "Id" = ANY(@ids) AND "AttemptCount" < "MaxAttempts"
                    """,
                _ => null
            };
            if (sql is null)
            {
                continue;
            }

            await using var connection = await database.DataSource.OpenConnectionAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("ids", group.ToArray());
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class Coverage
    {
        public int Queued { get; private set; }
        public int Retried { get; private set; }
        public int RecoveredRunning { get; private set; }
        public int RecoveredResults { get; private set; }
        public int RoundsWithBothClasses { get; private set; }
        public int WithoutInstance { get; private set; }
        public int ShareJobs { get; private set; }
        public HashSet<int> Priorities { get; } = [];

        /// <summary>Counts what a round leased, from the rows it left.</summary>
        public async Task AddAsync(ComparisonDatabase database, long[] leased)
        {
            await using var db = database.CreateDbContext();
            // A recovered running lease leaves its earlier attempt marked as lost.
            var jobs = db.WorkflowJobs.Where(job => leased.Contains(job.Id))
                .Select(job => new
                {
                    job.QueueClass, job.Status, job.AttemptCount, job.InstanceId, job.Kind, job.Phase, job.Priority,
                    LostBefore = job.Attempts.Any(attempt => attempt.AttemptNumber == job.AttemptCount - 1
                        && attempt.Status == WorkflowJobAttemptStatuses.LeaseLost)
                })
                .ToList();
            foreach (var job in jobs)
            {
                Priorities.Add(job.Priority);
                if (job.InstanceId is null) WithoutInstance++;
                if (SignalDeliveryShares.IsShareJob(job.Kind, job.Phase)) ShareJobs++;
                if (job.Status == WorkflowJobStatuses.ResultReady) RecoveredResults++;
                else if (job.LostBefore) RecoveredRunning++;
                else if (job.AttemptCount > 1) Retried++;
                else Queued++;
            }

            if (jobs.Select(job => job.QueueClass).Distinct().Count() == 2) RoundsWithBothClasses++;
        }
    }
}

using System.Diagnostics;
using System.Text.Json;
using Flowbit.Infrastructure.Data;
using Flowbit.Infrastructure.Entities;
using Flowbit.Infrastructure.Repositories;
using Flowbit.Service.Abstractions;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Flowbit.Tests;

/// <summary>
/// The finish-order scan of PERF-01 phase 3: positions, the revisit queue for locked instances and
/// released rows, turns and runs that continue, and the preview. In a database of its own, shared by
/// the class and emptied before each test, so other tests' old instances never reach these scans.
/// </summary>
[Collection(PostgresApiCollection.Name)]
public sealed class RetentionScanTests(PostgresApiFixture fixture) : IAsyncLifetime
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static ComparisonDatabase? database;
    private static string connectionString = string.Empty;

    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly Clock clock = new(Start);
    private RetentionDataSource source = null!;
    private RetentionRepository repository = null!;
    private long definitionId;

    public async Task InitializeAsync()
    {
        await Gate.WaitAsync();
        try
        {
            if (database is null)
            {
                database = await ComparisonDatabase.CreateAsync(fixture.ConnectionString, "retention_scan");
                connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
                    { Database = database.DatabaseName }.ConnectionString;
            }
        }
        finally
        {
            Gate.Release();
        }

        await ExecuteAsync("""
            TRUNCATE flowbit.workflow_definitions, flowbit.shared_variables, flowbit.workflow_jobs,
                flowbit.workflow_job_snapshots, flowbit.workflow_incidents, flowbit.retention_revisits CASCADE;
            UPDATE flowbit.retention_policies SET "RetentionDays"=NULL, "IsInitialized"=TRUE, "Revision"="Revision"+1;
            UPDATE flowbit.retention_coordinator SET "CurrentRunJson"=NULL, "LastRunJson"=NULL, "LeaseOwner"=NULL,
                "LeaseExpiresAt"=NULL, "NextScheduledAt"='2100-01-01', "ScanPositionsJson"=NULL;
            """);
        source = new RetentionDataSource(connectionString);
        repository = new RetentionRepository(source, clock);
        await using var db = database!.CreateDbContext();
        var definition = new WorkflowDefinitionEntity { Name = "scan", WorkflowKey = "scan", Version = 1,
            Definition = new WorkflowModel { Id = "scan", Name = "scan" }, IsPublished = true };
        db.WorkflowDefinitions.Add(definition);
        await db.SaveChangesAsync();
        definitionId = definition.Id;
    }

    public async Task DisposeAsync() => await source.DisposeAsync();

    [Fact]
    public async Task ASecondRunReadsNoInstanceBehindThePosition()
    {
        var early = await InstanceAsync(60);
        await HistoryAsync(early, 3);
        await PolicyAsync(RetentionCategories.WorkflowHistory, 30);
        await RunAsync();
        Assert.Equal(0, await CountAsync("instance_history", early));

        // A row that appears behind the position is not read again; an instance after it is.
        await HistoryAsync(early, 1);
        var later = await InstanceAsync(50);
        await HistoryAsync(later, 2);
        await RunAsync();
        Assert.Equal(1, await CountAsync("instance_history", early));
        Assert.Equal(0, await CountAsync("instance_history", later));
        var run = (await repository.GetAsync(default)).LastRun!;
        Assert.Equal(2, run.Categories.Single(c => c.Category == RetentionCategories.WorkflowHistory).DeletedRows);
        Assert.Equal(Start.AddDays(-50), await ProcessedThroughAsync(RetentionCategories.WorkflowHistory));
    }

    [Fact]
    public async Task LongerShorterAndKeptForeverPeriodsContinueFromThePosition()
    {
        var oldest = await InstanceAsync(100);
        var middle = await InstanceAsync(60);
        var newest = await InstanceAsync(20);
        foreach (var id in new[] { oldest, middle, newest }) await HistoryAsync(id, 1);

        await PolicyAsync(RetentionCategories.WorkflowHistory, 90);
        await RunAsync();
        Assert.Equal(new long[] { 0, 1, 1 }, await CountsAsync("instance_history", oldest, middle, newest));
        Assert.Equal(Start.AddDays(-100), await ProcessedThroughAsync(RetentionCategories.WorkflowHistory));

        // A longer period puts the cutoff behind the position: nothing to do, and the position stays.
        await PolicyAsync(RetentionCategories.WorkflowHistory, 365);
        await RunAsync();
        Assert.Equal(new long[] { 0, 1, 1 }, await CountsAsync("instance_history", oldest, middle, newest));
        Assert.Equal(Start.AddDays(-100), await ProcessedThroughAsync(RetentionCategories.WorkflowHistory));

        // A shorter one continues from the position.
        await PolicyAsync(RetentionCategories.WorkflowHistory, 30);
        await RunAsync();
        Assert.Equal(new long[] { 0, 0, 1 }, await CountsAsync("instance_history", oldest, middle, newest));

        // Keep forever leaves the position as it was; a period set afterwards continues from it.
        await PolicyAsync(RetentionCategories.WorkflowHistory, null);
        await RunAsync();
        Assert.Equal(Start.AddDays(-60), await ProcessedThroughAsync(RetentionCategories.WorkflowHistory));
        await PolicyAsync(RetentionCategories.WorkflowHistory, 10);
        await RunAsync();
        Assert.Equal(new long[] { 0, 0, 0 }, await CountsAsync("instance_history", oldest, middle, newest));
        Assert.Equal(Start.AddDays(-20), await ProcessedThroughAsync(RetentionCategories.WorkflowHistory));
        Assert.Null(await ProcessedThroughAsync(RetentionCategories.NodeActivity));
        Assert.Null(await ProcessedThroughAsync(RetentionCategories.CompletedJobs));
    }

    [Fact]
    public async Task ALockedInstanceIsQueuedWhileTheOthersOfItsBatchArePruned_AndALaterRunPrunesIt()
    {
        var first = await InstanceAsync(60);
        var locked = await InstanceAsync(60);
        var last = await InstanceAsync(60);
        foreach (var id in new[] { first, locked, last }) await HistoryAsync(id, 2);
        await PolicyAsync(RetentionCategories.WorkflowHistory, 30);

        await using (var runtime = database!.CreateDbContext())
        await using (var hold = await runtime.Database.BeginTransactionAsync())
        {
            _ = await runtime.WorkflowInstances.FromSqlInterpolated(
                $"SELECT * FROM flowbit.workflow_instances WHERE \"Id\"={locked} FOR UPDATE").SingleAsync();
            await RunAsync();
        }
        Assert.Equal(new long[] { 0, 2, 0 }, await CountsAsync("instance_history", first, locked, last));
        Assert.Equal(new[] { locked }, await QueuedAsync("instance_history"));
        // The position passed it: the scan does not come back to it.
        Assert.Equal(Start.AddDays(-60), await ProcessedThroughAsync(RetentionCategories.WorkflowHistory));
        Assert.Null((await InstanceRowAsync(locked)).HistoryPrunedAt);

        await RunAsync();
        Assert.Equal(new long[] { 0, 0, 0 }, await CountsAsync("instance_history", first, locked, last));
        Assert.Empty(await QueuedAsync("instance_history"));
        Assert.Equal(Start, (await InstanceRowAsync(locked)).HistoryPrunedAt);
    }

    [Fact]
    public async Task VariableHistoryAfterNodeActivityQueuesTheReleasedVisit_AndNodeActivityRemovesIt()
    {
        var instance = await InstanceAsync(60);
        var (pinnedByOld, pinnedByCurrent) = (await VisitsAsync(instance, 2)) switch { var v => (v[0], v[1]) };
        var old = await VariableAsync(instance, "amount", visit: pinnedByOld);
        await VariableAsync(instance, "amount", visit: pinnedByCurrent);

        await PolicyAsync(RetentionCategories.NodeActivity, 30);
        await RunAsync();
        Assert.Equal(2, await CountAsync("node_executions", instance));
        Assert.Empty(await QueuedAsync("node_executions"));

        await PolicyAsync(RetentionCategories.VariableHistory, 30);
        await RunAsync();
        await using var db = database!.CreateDbContext();
        Assert.False(await db.InstanceVariables.AnyAsync(row => row.Id == old));
        Assert.Equal(new[] { pinnedByCurrent }, await db.NodeExecutions.Where(row => row.InstanceId == instance)
            .Select(row => row.Id).ToArrayAsync());
        Assert.Empty(await QueuedAsync("node_executions"));
        Assert.Equal(Start, (await InstanceRowAsync(instance)).NodeActivityPrunedAt);
    }

    [Fact]
    public async Task AnAuditReleasedByVariableHistoryIsRemovedByAdministrativeAudits()
    {
        var instance = await InstanceAsync(60);
        var (released, kept) = (await AuditsAsync(instance, 2)) switch { var a => (a[0], a[1]) };
        await VariableAsync(instance, "amount", audit: released);
        await VariableAsync(instance, "amount", audit: kept);

        await PolicyAsync(RetentionCategories.AdministrativeAudits, 30);
        await RunAsync();
        Assert.Equal(2, await CountAsync("instance_variable_updates", instance));

        await PolicyAsync(RetentionCategories.VariableHistory, 30);
        await RunAsync();
        await using var db = database!.CreateDbContext();
        Assert.Equal(new[] { kept }, await db.InstanceVariableUpdates.Where(row => row.InstanceId == instance)
            .Select(row => row.Id).ToArrayAsync());
        Assert.Empty(await QueuedAsync("instance_variable_updates"));
    }

    [Fact]
    public async Task ASharedRevisionReleasedBySharedHistoryLetsNodeActivityRemoveTheVisit()
    {
        var instance = await InstanceAsync(60);
        var visit = (await VisitsAsync(instance, 1))[0];
        long sharedId;
        await using (var db = database!.CreateDbContext())
        {
            var variable = new SharedVariableEntity { Key = "scan.shared", DataType = "string", Status = "active",
                CurrentRevision = 1, ValueRevision = 0, CreatedByKind = "user", CreatedById = "test",
                UpdatedByKind = "user", UpdatedById = "test" };
            db.SharedVariables.Add(variable);
            await db.SaveChangesAsync();
            sharedId = variable.Id;
            var revisions = Enumerable.Range(1, 2).Select(n => new SharedVariableRevisionEntity
            {
                SharedVariableId = sharedId, Revision = 1_000 + n, Operation = "set", HasValue = true, ValueChanged = true,
                ValueJson = JsonDocument.Parse("\"value\""), CallerKind = "user", CallerId = "test", Source = "test",
                CreatedAt = Start.AddDays(-60), InstanceId = instance, WorkflowDefinitionId = definitionId,
                NodeExecutionId = n == 1 ? visit : null
            }).ToArray();
            db.SharedVariableRevisions.AddRange(revisions);
            await db.SaveChangesAsync();
            variable.CurrentRevision = revisions[1].Revision; variable.ValueRevision = revisions[1].Revision;
            db.SharedVariableCurrentValues.Add(new() { SharedVariableId = sharedId, SourceRevisionId = revisions[1].Id,
                Revision = revisions[1].Revision, ValueJson = JsonDocument.Parse("\"value\"") });
            await db.SaveChangesAsync();
        }

        await PolicyAsync(RetentionCategories.NodeActivity, 30);
        await RunAsync();
        Assert.Equal(1, await CountAsync("node_executions", instance));

        await PolicyAsync(RetentionCategories.SharedVariableHistory, 30);
        await RunAsync();
        Assert.Equal(0, await CountAsync("node_executions", instance));
        Assert.Empty(await QueuedAsync("node_executions"));
    }

    [Fact]
    public async Task WithNodeActivityKeptForeverNothingIsQueuedOrRemoved()
    {
        var instance = await InstanceAsync(60);
        var visits = await VisitsAsync(instance, 2);
        await VariableAsync(instance, "amount", visit: visits[0]);
        await VariableAsync(instance, "amount", visit: visits[1]);

        await PolicyAsync(RetentionCategories.VariableHistory, 30);
        await RunAsync();
        Assert.Equal(1, await CountAsync("instance_variables", instance));
        Assert.Equal(2, await CountAsync("node_executions", instance));
        Assert.Empty(await QueuedAsync("node_executions"));
    }

    [Fact]
    public async Task ATurnEndsAfterItsTime_AndTheNextRunIsDueAtOnce()
    {
        for (var index = 0; index < 12; index++) await HistoryAsync(await InstanceAsync(60 + index), 1);
        await PolicyAsync(RetentionCategories.WorkflowHistory, 30);
        await RunAsync(batchSize: 1, turnMilliseconds: 1);

        var status = await repository.GetAsync(default);
        Assert.Equal("budgetReached", status.LastRun!.Status);
        Assert.Equal(Start, status.NextScheduledAt);
        Assert.InRange(await ExecuteScalarAsync<long>("SELECT count(*) FROM flowbit.instance_history"), 1, 11);

        // The next run continues at once and, with its turn long enough, finishes.
        var tick = await repository.ProcessBatchAsync(Options(1), default);
        Assert.True(tick.HasActiveRun);
        await DrainAsync(Options(1));
        Assert.Equal(0, await ExecuteScalarAsync<long>("SELECT count(*) FROM flowbit.instance_history"));
        status = await repository.GetAsync(default);
        Assert.Equal("succeeded", status.LastRun!.Status);
        Assert.Equal(Start.AddHours(1), status.NextScheduledAt);
    }

    [Fact]
    public async Task ABacklogInWorkflowHistoryDoesNotKeepCompletedJobsFromItsTurn()
    {
        for (var index = 0; index < 5; index++) await HistoryAsync(await InstanceAsync(60), 2);
        long jobId;
        await using (var db = database!.CreateDbContext())
        {
            var job = Job(Start.AddDays(-60));
            db.WorkflowJobs.Add(job);
            await db.SaveChangesAsync();
            jobId = job.Id;
        }
        await PolicyAsync(RetentionCategories.WorkflowHistory, 30);
        await PolicyAsync(RetentionCategories.CompletedJobs, 30);
        await RunAsync(batchSize: 1, maxCategoryBatches: 4);

        var run = (await repository.GetAsync(default)).LastRun!;
        Assert.Equal("budgetReached", run.Categories.Single(c => c.Category == RetentionCategories.WorkflowHistory).Status);
        Assert.Equal("succeeded", run.Categories.Single(c => c.Category == RetentionCategories.CompletedJobs).Status);
        await using var verify = database!.CreateDbContext();
        Assert.False(await verify.WorkflowJobs.AnyAsync(job => job.Id == jobId));
        Assert.True(await verify.InstanceHistory.AnyAsync());
    }

    [Fact]
    public async Task PreviewCountsWhatTheNextRunsWouldMeetFromThePosition()
    {
        var scanned = await InstanceAsync(60);
        var pinned = await HistoryAsync(scanned, 2);
        await PinAsync(scanned, pinned[0]);
        await PolicyAsync(RetentionCategories.WorkflowHistory, 30);
        await RunAsync();
        Assert.Equal(1, await CountAsync("instance_history", scanned));

        var next = await InstanceAsync(50);
        var rows = await HistoryAsync(next, 3);
        await PinAsync(next, rows[0]);
        var preview = await repository.PreviewAsync(new(RetentionCategories.WorkflowHistory, 30), default);
        Assert.False(preview.IsLowerBound);
        Assert.Equal(Start.AddDays(-30), preview.Cutoff);
        Assert.Equal(new[] { ("instance_history", 2L, 1L), ("sequence_flow_occurrences", 0L, 0L) },
            preview.Tables.Select(t => (t.Table, t.EligibleCount, t.ProtectedCount)).ToArray());
    }

    [Fact]
    public async Task PreviewIsALowerBoundAtItsRowLimit()
    {
        var instance = await InstanceAsync(60);
        await ExecuteAsync($"""
            INSERT INTO flowbit.instance_history ("InstanceId","WorkflowDefinitionId","FromStepId","ToStepId","PerformedAt")
            SELECT {instance}, {definitionId}, 1, 2, '2026-10-01' FROM generate_series(1, 10001)
            """);
        var preview = await repository.PreviewAsync(new(RetentionCategories.WorkflowHistory, 30), default);
        Assert.True(preview.IsLowerBound);
        Assert.Equal(10_000, preview.Tables.Single(t => t.Table == "instance_history").EligibleCount);
    }

    [Fact]
    public async Task PreviewEndsWithALowerBoundInsteadOfFailingWhenATableIsHeld()
    {
        var instance = await InstanceAsync(60);
        await HistoryAsync(instance, 2);
        await using var holder = new NpgsqlConnection(connectionString);
        await holder.OpenAsync();
        await using var hold = await holder.BeginTransactionAsync();
        await using (var lockTable = new NpgsqlCommand(
            "LOCK TABLE flowbit.sequence_flow_occurrences IN ACCESS EXCLUSIVE MODE", holder, hold))
        {
            await lockTable.ExecuteNonQueryAsync();
        }

        var clockTime = Stopwatch.StartNew();
        var preview = await repository.PreviewAsync(new(RetentionCategories.WorkflowHistory, 30), default);
        Assert.True(clockTime.Elapsed < TimeSpan.FromSeconds(4), $"The preview took {clockTime.Elapsed}.");
        Assert.True(preview.IsLowerBound);
        Assert.Equal(new[] { ("instance_history", 2L, 0L), ("sequence_flow_occurrences", 0L, 0L) },
            preview.Tables.Select(t => (t.Table, t.EligibleCount, t.ProtectedCount)).ToArray());
        await hold.RollbackAsync();
    }

    [Fact]
    public async Task PreviewKeepsTheCountsOfTheTableItWasReadingWhenItsTimeRunsOut()
    {
        await using (var db = database!.CreateDbContext())
        {
            db.WorkflowInstances.AddRange(Enumerable.Range(0, 600).Select(_ => new WorkflowInstanceEntity
            {
                WorkflowDefinitionId = definitionId, WorkflowKey = "scan", Status = "completed",
                CreatedAt = Start.AddDays(-61), UpdatedAt = Start.AddDays(-60), FinishedAt = Start.AddDays(-60)
            }));
            await db.SaveChangesAsync();
        }
        await ExecuteAsync($"""
            INSERT INTO flowbit.instance_history ("InstanceId","WorkflowDefinitionId","FromStepId","ToStepId","PerformedAt")
            SELECT "Id", {definitionId}, 1, 2, '2026-10-01' FROM flowbit.workflow_instances
            """);
        var whole = await repository.PreviewAsync(new(RetentionCategories.WorkflowHistory, 30), default);
        Assert.False(whole.IsLowerBound);
        Assert.Equal(600, whole.Tables.Single(t => t.Table == "instance_history").EligibleCount);

        // Each reading of this clock moves it 800 ms. The probe, the first 500 instances, and their
        // rows fit in the preview's 3 seconds; reading the next 500 instances does not.
        var slow = new RetentionRepository(source, new SteppingClock(Start, TimeSpan.FromMilliseconds(800)));
        var preview = await slow.PreviewAsync(new(RetentionCategories.WorkflowHistory, 30), default);
        Assert.True(preview.IsLowerBound);
        Assert.Equal(new[] { ("instance_history", 500L, 0L), ("sequence_flow_occurrences", 0L, 0L) },
            preview.Tables.Select(t => (t.Table, t.EligibleCount, t.ProtectedCount)).ToArray());
    }

    [Fact]
    public async Task PreviewSamplesResolvedIncidentsOldestFirstThroughTheirAgeIndex()
    {
        // 12,000 incidents resolved 100 days ago, then 20,000 resolved 5 days ago. No resolved
        // incident is protected, so the counts cannot show the order the sample reads in; the plan
        // of its statement does: the age index, read in its own order, with no sort.
        await ExecuteAsync($"""
            INSERT INTO flowbit.workflow_incidents ("OriginalJobId","WorkflowDefinitionId","WorkflowKey","NodeId",
                "NodeName","Type","Status","Summary","ResolvedBy","CreatedAt","UpdatedAt","ResolvedAt")
            SELECT n, {definitionId}, 'scan', 1, 'task', 'job_failed', 'resolved', 'failed', 'test',
                '{Start.AddDays(-101):O}'::timestamptz, '{Start.AddDays(-100):O}'::timestamptz,
                '{Start.AddDays(-100):O}'::timestamptz + n * interval '1 second'
            FROM generate_series(1, 12000) AS n;
            INSERT INTO flowbit.workflow_incidents ("OriginalJobId","WorkflowDefinitionId","WorkflowKey","NodeId",
                "NodeName","Type","Status","Summary","ResolvedBy","CreatedAt","UpdatedAt","ResolvedAt")
            SELECT n, {definitionId}, 'scan', 1, 'task', 'job_failed', 'resolved', 'failed', 'test',
                '{Start.AddDays(-6):O}'::timestamptz, '{Start.AddDays(-5):O}'::timestamptz,
                '{Start.AddDays(-5):O}'::timestamptz + n * interval '1 second'
            FROM generate_series(1, 20000) AS n;
            ANALYZE flowbit.workflow_incidents;
            """);
        var preview = await repository.PreviewAsync(new(RetentionCategories.ResolvedIncidents, 30), default);
        Assert.True(preview.IsLowerBound);
        Assert.Equal(new[] { ("workflow_incidents", 10_000L, 0L) },
            preview.Tables.Select(t => (t.Table, t.EligibleCount, t.ProtectedCount)).ToArray());

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var explain = new NpgsqlCommand("EXPLAIN (FORMAT JSON) "
            + RetentionRepository.PreviewSampleStatement(RetentionCategories.ResolvedIncidents, "workflow_incidents"),
            connection);
        explain.Parameters.AddWithValue("cutoff", Start.AddDays(-30));
        var plan = (string)(await explain.ExecuteScalarAsync())!;
        Assert.Contains("\"Index Name\": \"IX_workflow_incidents_ResolvedAt_Id\"", plan);
        Assert.DoesNotContain("\"Node Type\": \"Sort\"", plan);
    }

    [Fact]
    public async Task PreviewSamplesCompletedJobsOldestFirst()
    {
        // 10,000 jobs finished 40 days ago, then one protected job, created last, that finished
        // 100 days ago: an id-ordered sample would miss it, an age-ordered one counts it first.
        await using (var db = database!.CreateDbContext())
        {
            db.WorkflowJobs.AddRange(Enumerable.Range(0, 10_000).Select(_ => Job(Start.AddDays(-40))));
            await db.SaveChangesAsync();
            var oldest = Job(Start.AddDays(-100));
            db.WorkflowJobs.Add(oldest);
            await db.SaveChangesAsync();
            // A token still waits on it, which protects it.
            var waiting = await InstanceAsync(1);
            db.ExecutionTokens.Add(new ExecutionTokenEntity { InstanceId = waiting, NodeId = 1, NodeName = "task",
                NodeType = "serviceTask", Status = "active", WaitState = "asyncBefore", WaitingJobId = oldest.Id });
            await db.SaveChangesAsync();
        }
        var preview = await repository.PreviewAsync(new(RetentionCategories.CompletedJobs, 30), default);
        Assert.True(preview.IsLowerBound);
        var jobs = preview.Tables.Single(t => t.Table == "workflow_jobs");
        Assert.Equal((9_999L, 1L), (jobs.EligibleCount, jobs.ProtectedCount));
        Assert.Equal(new[] { "workflow_jobs", "workflow_job_attempts", "workflow_job_snapshots" },
            preview.Tables.Select(t => t.Table).ToArray());
    }

    [Fact]
    public async Task PreviewAnswersForEveryCategory_AndKeepForeverHasNothingToCount()
    {
        await HistoryAsync(await InstanceAsync(60), 1);
        foreach (var category in RetentionCategories.All)
        {
            foreach (var days in new[] { 240, 1, 36_500 })
            {
                var preview = await repository.PreviewAsync(new(category, days), default);
                Assert.False(preview.IsLowerBound);
                Assert.NotEmpty(preview.Tables);
            }
            var forever = await repository.PreviewAsync(new(category, null), default);
            Assert.Null(forever.Cutoff);
            Assert.Empty(forever.Tables);
        }
    }

    private RetentionExecutionOptions Options(int batchSize, int? maxCategoryBatches = null, int turnMilliseconds = 30_000) => new()
    {
        WorkerId = "scan-test", BatchSize = batchSize, MaxRunnableJobs = int.MaxValue,
        MaxQueueLagSeconds = int.MaxValue, MaxCategoryBatches = maxCategoryBatches,
        CategoryTurnMilliseconds = turnMilliseconds
    };

    private async Task RunAsync(int batchSize = 250, int? maxCategoryBatches = null, int turnMilliseconds = 30_000)
    {
        await repository.RequestRunAsync("scan-test", default);
        await DrainAsync(Options(batchSize, maxCategoryBatches, turnMilliseconds));
    }

    private async Task DrainAsync(RetentionExecutionOptions options)
    {
        for (var tick = 0; tick < 500; tick++)
        {
            if (!(await repository.ProcessBatchAsync(options, default)).HasActiveRun) return;
        }
        Assert.Fail("The retention run did not finish within the test's tick budget.");
    }

    private async Task PolicyAsync(string category, int? days)
    {
        var policy = (await repository.GetAsync(default)).Policies.Single(item => item.Category == category);
        await repository.UpdatePolicyAsync(category, new(days, policy.Revision), "scan-test", default);
    }

    private async Task<DateTimeOffset?> ProcessedThroughAsync(string category) =>
        (await repository.GetAsync(default)).Policies.Single(item => item.Category == category).ProcessedThrough;

    private async Task<long> InstanceAsync(int finishedDaysAgo)
    {
        await using var db = database!.CreateDbContext();
        var instance = new WorkflowInstanceEntity { WorkflowDefinitionId = definitionId, WorkflowKey = "scan",
            Status = "completed", CreatedAt = Start.AddDays(-finishedDaysAgo - 1),
            UpdatedAt = Start.AddDays(-finishedDaysAgo), FinishedAt = Start.AddDays(-finishedDaysAgo) };
        db.WorkflowInstances.Add(instance);
        await db.SaveChangesAsync();
        return instance.Id;
    }

    private async Task<WorkflowInstanceEntity> InstanceRowAsync(long id)
    {
        await using var db = database!.CreateDbContext();
        return await db.WorkflowInstances.AsNoTracking().SingleAsync(row => row.Id == id);
    }

    private async Task<long[]> HistoryAsync(long instanceId, int count)
    {
        await using var db = database!.CreateDbContext();
        var rows = Enumerable.Range(0, count).Select(_ => new InstanceHistoryEntity { InstanceId = instanceId,
            WorkflowDefinitionId = definitionId, FromStepId = 1, ToStepId = 2, PerformedAt = Start.AddDays(-61) }).ToArray();
        db.InstanceHistory.AddRange(rows);
        await db.SaveChangesAsync();
        return rows.Select(row => row.Id).ToArray();
    }

    private async Task PinAsync(long instanceId, long historyId)
    {
        await using var db = database!.CreateDbContext();
        db.MessageDeliveryReceipts.Add(new() { InstanceId = instanceId, IdempotencyKey = $"pin-{historyId}",
            WaitHistoryId = historyId, CorrelationHeaderName = "Idempotency-Key" });
        await db.SaveChangesAsync();
    }

    private async Task<long[]> VisitsAsync(long instanceId, int count)
    {
        await using var db = database!.CreateDbContext();
        var token = new ExecutionTokenEntity { InstanceId = instanceId, NodeId = 1, NodeName = "Visit", NodeType = "task", Status = "completed" };
        db.ExecutionTokens.Add(token);
        await db.SaveChangesAsync();
        var at = Start.AddDays(-61);
        var visits = Enumerable.Range(0, count).Select(_ => new NodeExecutionEntity
        {
            InstanceId = instanceId, WorkflowDefinitionId = definitionId, ExecutionTokenId = token.Id, NodeId = 1,
            NodeName = "Visit", NodeType = "task", Status = "completed", CompletionReason = "normal",
            CreatedAt = at, StartedAt = at, UpdatedAt = at, CompletedAt = at
        }).ToArray();
        db.NodeExecutions.AddRange(visits);
        await db.SaveChangesAsync();
        return visits.Select(visit => visit.Id).ToArray();
    }

    private async Task<long[]> AuditsAsync(long instanceId, int count)
    {
        await using var db = database!.CreateDbContext();
        var audits = Enumerable.Range(0, count).Select(_ => new InstanceVariableUpdateAuditEntity
        {
            InstanceId = instanceId, WorkflowDefinitionId = definitionId, PerformedBy = "test", PerformedAt = Start.AddDays(-61)
        }).ToArray();
        db.InstanceVariableUpdates.AddRange(audits);
        await db.SaveChangesAsync();
        return audits.Select(audit => audit.Id).ToArray();
    }

    /// <summary>A variable row; the latest row of a name is its current value, through the projection trigger.</summary>
    private async Task<long> VariableAsync(long instanceId, string name, long? visit = null, long? audit = null)
    {
        await using var db = database!.CreateDbContext();
        var row = new InstanceVariableEntity { InstanceId = instanceId, VariableName = name, ValueJson = JsonDocument.Parse("1"),
            NodeExecutionId = visit, InstanceVariableUpdateAuditId = audit };
        db.InstanceVariables.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private WorkflowJobEntity Job(DateTimeOffset completedAt) => new()
    {
        WorkflowDefinitionId = definitionId, WorkflowKey = "scan", ActivationId = Guid.NewGuid(), NodeId = 1,
        NodeName = "task", NodeType = "serviceTask", Kind = "asyncBefore", QueueClass = "control", Phase = "before",
        Status = "completed", DueAt = completedAt, CreatedAt = completedAt, UpdatedAt = completedAt,
        CompletedAt = completedAt, MaxAttempts = 1, AttemptCount = 1
    };

    private async Task<long> CountAsync(string table, long instanceId) =>
        await ExecuteScalarAsync<long>($"SELECT count(*) FROM flowbit.{table} WHERE \"InstanceId\"={instanceId}");

    private async Task<long[]> CountsAsync(string table, params long[] instanceIds)
    {
        var counts = new List<long>();
        foreach (var id in instanceIds) counts.Add(await CountAsync(table, id));
        return counts.ToArray();
    }

    private async Task<long[]> QueuedAsync(string table)
    {
        await using var db = database!.CreateDbContext();
        return await db.RetentionRevisits.Where(row => row.TableName == table).OrderBy(row => row.InstanceId)
            .Select(row => row.InstanceId).ToArrayAsync();
    }

    private static async Task ExecuteAsync(string sql)
    {
        await using var command = database!.DataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ExecuteScalarAsync<T>(string sql)
    {
        await using var command = database!.DataSource.CreateCommand(sql);
        return (T)Convert.ChangeType((await command.ExecuteScalarAsync())!, typeof(T));
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>A clock whose elapsed time moves <paramref name="step"/> each time it is read.</summary>
    private sealed class SteppingClock(DateTimeOffset now, TimeSpan step) : TimeProvider
    {
        private long ticks;
        public override DateTimeOffset GetUtcNow() => now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Add(ref ticks, step.Ticks);
    }
}

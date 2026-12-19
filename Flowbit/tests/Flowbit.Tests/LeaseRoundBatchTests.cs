using Flowbit.Infrastructure.Repositories;
using Flowbit.Service.Models;
using Npgsql;
using Xunit;
using static Flowbit.Tests.LeaseRoundTestData;

namespace Flowbit.Tests;

/// <summary>
/// PERF-01 phase 4: a round leases its chosen jobs in one batch. A lease that another Worker's
/// committed lease makes fail, at the per-instance cap, leaves its job untouched and does not
/// disturb the leases after it in the batch.
/// </summary>
[Collection(PostgresApiCollection.Name)]
public sealed class LeaseRoundBatchTests(PostgresApiFixture fixture)
{
    [Fact]
    public async Task ALeaseThatAnotherWorkerOutranAtTheCapLeavesItsJobAndTheRestOfTheBatchIsLeased()
    {
        await using var database = await ComparisonDatabase.CreateAsync(fixture.ConnectionString, "lease_batch");
        var (definition, instances) = await AddInstancesAsync(database, "outran", 5);
        // The contested instance's first job is due before every other job, so its lease is the first
        // statement after the advisory locks. Its second job is the one the other Worker leases.
        var contested = NewJob(definition, instances[0], WorkflowJobClasses.Activity, dueDaysAgo: 9);
        var otherWorkersJob = NewJob(definition, instances[0], WorkflowJobClasses.Activity, dueDaysAgo: 2);
        var others = instances.Skip(1)
            .Select((instance, index) => NewJob(definition, instance, WorkflowJobClasses.Activity, dueDaysAgo: 5, dueOffsetSeconds: index))
            .ToArray();
        await AddJobsAsync(database, [contested, otherWorkersJob, .. others]);

        // The other Worker holds the contested instance's advisory lock and leases its second job,
        // without committing yet.
        await using var holder = await database.DataSource.OpenConnectionAsync();
        await using var hold = await holder.BeginTransactionAsync();
        await using (var lease = new NpgsqlCommand(
            """
            SELECT pg_advisory_xact_lock(@instance_id);
            UPDATE flowbit.workflow_jobs
            SET "Status" = 'running', "AttemptCount" = 1, "WorkerId" = 'other-worker', "LeaseToken" = gen_random_uuid(),
                "LeaseGeneration" = 1, "LeaseExpiresAt" = clock_timestamp() + interval '10 minutes',
                "HeartbeatAt" = clock_timestamp(), "StartedAt" = clock_timestamp()
            WHERE "Id" = @job_id;
            """,
            holder,
            hold))
        {
            lease.Parameters.AddWithValue("instance_id", instances[0]);
            lease.Parameters.AddWithValue("job_id", otherWorkersJob.Id);
            await lease.ExecuteNonQueryAsync();
        }

        // This round sees the contested instance below its cap of one, chooses its first job, and
        // waits in its lease batch for the instance's advisory lock.
        await using var db = database.CreateDbContext();
        var repository = new WorkflowJobRepository(db, database.DataSource);
        var round = repository.LeaseRunnableAsync(Request(8, 8, maxPerInstance: 1), CancellationToken.None);
        await WaitForAdvisoryLockWaitAsync(database);
        await hold.CommitAsync();
        var leased = await round;

        Assert.Equal(others.Select(job => job.Id), leased.Select(lease => lease.Job.Id));
        Assert.All(leased, lease => Assert.Equal(1, lease.AttemptNumber));
        await using var check = database.CreateDbContext();
        var contestedRow = check.WorkflowJobs.Single(job => job.Id == contested.Id);
        Assert.Equal(WorkflowJobStatuses.Queued, contestedRow.Status);
        Assert.Equal(0, contestedRow.AttemptCount);
        Assert.Null(contestedRow.LeaseToken);
        Assert.False(check.WorkflowJobAttempts.Any(attempt => attempt.JobId == contested.Id));
        foreach (var job in others)
        {
            Assert.Equal(1, check.WorkflowJobAttempts.Count(attempt => attempt.JobId == job.Id));
        }
    }

    private static async Task WaitForAdvisoryLockWaitAsync(ComparisonDatabase database)
    {
        await using var connection = await database.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT count(*)
            FROM pg_stat_activity
            WHERE datname = current_database() AND wait_event_type = 'Lock' AND wait_event = 'advisory'
            """,
            connection);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while ((long)(await command.ExecuteScalarAsync())! == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "The round never waited for the advisory lock.");
            await Task.Delay(20);
        }
    }
}

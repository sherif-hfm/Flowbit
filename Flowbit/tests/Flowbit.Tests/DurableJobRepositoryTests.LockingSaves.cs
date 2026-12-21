using System.Data.Common;
using System.Text.Json;
using Flowbit.Infrastructure.Data;
using Flowbit.Infrastructure.Repositories;
using Flowbit.Service.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Flowbit.Tests;

/// <summary>
/// PERF-01 phase 4: a change of a leased job's state is saved in the transaction that locked the
/// job's row. Inside EF's automatic savepoint the update ran under a subtransaction id, the row
/// version it replaced got a multixact as its xmax, and PostgreSQL never marked that version's
/// index entries dead during a scan. Every round's statements for expired leases then read the
/// entry of every job that had left 'running' until the next vacuum. Phase 5 turned the savepoints
/// off for every save, and this test keeps checking the five changes of a job's state.
/// </summary>
public sealed partial class DurableJobRepositoryTests
{
    [Fact]
    public async Task JobStateChangesSaveInTheLockingTransactionWithoutASavepoint()
    {
        var suffix = $"locking-save-{Guid.NewGuid():N}";
        var leaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10);
        long? snapshotId = null;
        try
        {
            WorkflowJobFence staged, retried, failed, control;
            await using (var setup = fixture.CreateDbContext())
            {
                var definition = NewDefinition(suffix);
                setup.WorkflowDefinitions.Add(definition);
                await setup.SaveChangesAsync();
                var instance = NewInstance(definition, suffix);
                setup.WorkflowInstances.Add(instance);
                await setup.SaveChangesAsync();

                // Running jobs whose leases are live: no other test's round can take them.
                var jobs = Enumerable.Range(0, 4)
                    .Select(index => NewExpiredJob(
                        definition,
                        instance.Id,
                        suffix,
                        index,
                        WorkflowJobStatuses.Running,
                        leaseExpiresAt))
                    .ToArray();
                setup.WorkflowJobs.AddRange(jobs);
                await setup.SaveChangesAsync();
                var fences = jobs
                    .Select(job => new WorkflowJobFence(
                        job.Id,
                        job.WorkerId!,
                        job.LeaseToken!.Value,
                        job.LeaseGeneration))
                    .ToArray();
                (staged, retried, failed, control) = (fences[0], fences[1], fences[2], fences[3]);
            }

            var savepoints = new SavepointCounter();
            var now = DateTimeOffset.UtcNow;
            var result = new WorkflowJobResultRecord(
                JsonDocument.Parse("""{"status":200}""").RootElement.Clone(),
                null,
                "service_task_failed",
                "The call failed.");

            // Each change runs as the engine runs it: the job is locked first, in the same transaction.
            var snapshot = await InLockingTransactionAsync(savepoints, staged, (repository, fence) =>
                repository.SaveStageAsync(
                    fence,
                    new WorkflowJobStageRecord(
                        null,
                        new Dictionary<string, JsonElement>(),
                        new Dictionary<string, long>(),
                        null,
                        now),
                    1_000_000,
                    default));
            snapshotId = Assert.IsType<WorkflowJobSnapshotRecord>(snapshot).Id;
            Assert.True(await LastUpdatedByItsLockingTransactionAsync(staged.JobId));

            Assert.True(await InLockingTransactionAsync(savepoints, staged, (repository, fence) =>
                repository.SaveResultReadyAsync(fence, result, default)));
            Assert.True(await LastUpdatedByItsLockingTransactionAsync(staged.JobId));

            Assert.True(await InLockingTransactionAsync(savepoints, staged, (repository, fence) =>
                repository.CompleteAsync(fence, default)));
            Assert.True(await LastUpdatedByItsLockingTransactionAsync(staged.JobId));

            Assert.True(await InLockingTransactionAsync(savepoints, retried, (repository, fence) =>
                repository.ScheduleRetryAsync(fence, now.AddMinutes(1), result, default)));
            Assert.True(await LastUpdatedByItsLockingTransactionAsync(retried.JobId));

            Assert.NotNull(await InLockingTransactionAsync(savepoints, failed, (repository, fence) =>
                repository.OpenIncidentAsync(fence, "job_execution_failed", "The job failed.", null, default)));
            Assert.True(await LastUpdatedByItsLockingTransactionAsync(failed.JobId));

            Assert.Equal(0, savepoints.Count);

            // The control: a save of the locked row with EF's savepoint, as every save had before
            // phase 5 turned them off, and the row shows it, so the two checks above can fail.
            await using (var db = CountingContext(savepoints))
            {
                db.Database.AutoSavepointsEnabled = true;
                await using var transaction = await db.Database.BeginTransactionAsync();
                var repository = new WorkflowJobRepository(db, fixture.DataSource);
                Assert.NotNull(await repository.GetForUpdateAsync(control.JobId, default));
                var tracked = await db.WorkflowJobs.SingleAsync(job => job.Id == control.JobId);
                tracked.UpdatedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync();
                await transaction.CommitAsync();
            }

            Assert.Equal(1, savepoints.Count);
            Assert.False(await LastUpdatedByItsLockingTransactionAsync(control.JobId));

            await using var verification = fixture.CreateDbContext();
            var statuses = await verification.WorkflowJobs
                .Where(job => job.WorkflowKey == suffix)
                .OrderBy(job => job.Id)
                .Select(job => job.Status)
                .ToArrayAsync();
            Assert.Equal(
                [
                    WorkflowJobStatuses.Completed,
                    WorkflowJobStatuses.Retry,
                    WorkflowJobStatuses.Incident,
                    WorkflowJobStatuses.Running
                ],
                statuses);
        }
        finally
        {
            await DeleteWorkflowAsync(suffix);
            if (snapshotId is not null)
            {
                await using var cleanup = fixture.CreateDbContext();
                await cleanup.WorkflowJobSnapshots
                    .Where(snapshot => snapshot.Id == snapshotId)
                    .ExecuteDeleteAsync();
            }
        }
    }

    private async Task<T> InLockingTransactionAsync<T>(
        SavepointCounter savepoints,
        WorkflowJobFence fence,
        Func<WorkflowJobRepository, WorkflowJobFence, Task<T>> change)
    {
        await using var db = CountingContext(savepoints);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var repository = new WorkflowJobRepository(db, fixture.DataSource);
        Assert.NotNull(await repository.GetForUpdateAsync(fence.JobId, default));
        var result = await change(repository, fence);
        await transaction.CommitAsync();
        return result;
    }

    private AppDbContext CountingContext(SavepointCounter savepoints) =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(fixture.DataSource, FlowbitDatabase.ConfigureProvider)
            .AddInterceptors(savepoints)
            .Options);

    // True when the row's xmax is 0 or the id that wrote the row. Under a savepoint the row's
    // xmin is the subtransaction's id, while its xmax keeps the lock of the outer transaction.
    private async Task<bool> LastUpdatedByItsLockingTransactionAsync(long jobId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.Database
            .SqlQuery<bool>(
                $"""
                SELECT "xmax"::text IN ('0', "xmin"::text) AS "Value"
                FROM flowbit.workflow_jobs
                WHERE "Id" = {jobId}
                """)
            .SingleAsync();
    }

    private sealed class SavepointCounter : DbTransactionInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override ValueTask<InterceptionResult> CreatingSavepointAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return ValueTask.FromResult(result);
        }
    }
}

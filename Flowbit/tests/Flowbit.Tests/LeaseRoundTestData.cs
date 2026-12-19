using Flowbit.Infrastructure.Entities;
using Flowbit.Service.Models;
using Flowbit.Shared.Models;
using Npgsql;

namespace Flowbit.Tests;

/// <summary>
/// Queues for the lease round tests of PERF-01 phase 4, built in a <see cref="ComparisonDatabase"/>
/// so that a round sees only the jobs of its own test.
/// </summary>
internal static class LeaseRoundTestData
{
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(10);

    public static WorkflowJobLeaseRequest Request(
        int maxCount,
        int maxActivityCount,
        int maxPerInstance = 4,
        int maxSignalShareCount = int.MaxValue,
        int activityFirstCount = 0) =>
        new(
            $"lease-round-{Guid.NewGuid():N}",
            maxCount,
            maxActivityCount,
            maxPerInstance,
            LeaseDuration,
            maxSignalShareCount,
            activityFirstCount);

    public static async Task<(WorkflowDefinitionEntity Definition, long[] Instances)> AddInstancesAsync(
        ComparisonDatabase database,
        string workflowKey,
        int count)
    {
        await using var db = database.CreateDbContext();
        var definition = new WorkflowDefinitionEntity
        {
            Name = workflowKey,
            WorkflowKey = workflowKey,
            Version = 1,
            Definition = new WorkflowModel { Id = workflowKey, Name = workflowKey },
            IsPublished = true
        };
        db.WorkflowDefinitions.Add(definition);
        await db.SaveChangesAsync();
        var instances = Enumerable.Range(0, count)
            .Select(_ => new WorkflowInstanceEntity
            {
                WorkflowDefinitionId = definition.Id,
                WorkflowKey = workflowKey,
                Status = "running",
                StartedBy = "lease-round"
            })
            .ToArray();
        db.WorkflowInstances.AddRange(instances);
        await db.SaveChangesAsync();
        return (definition, instances.Select(instance => instance.Id).ToArray());
    }

    public static async Task AddJobsAsync(ComparisonDatabase database, IEnumerable<WorkflowJobEntity> jobs)
    {
        await using var db = database.CreateDbContext();
        db.WorkflowJobs.AddRange(jobs);
        await db.SaveChangesAsync();
    }

    /// <summary>A queued job. A negative <paramref name="dueDaysAgo"/> makes it due later.</summary>
    public static WorkflowJobEntity NewJob(
        WorkflowDefinitionEntity definition,
        long? instanceId,
        string queueClass,
        int dueDaysAgo,
        int priority = 0,
        string kind = WorkflowJobKinds.AsyncBefore,
        string phase = "before",
        int dueOffsetSeconds = 0)
    {
        var now = DateTimeOffset.UtcNow;
        return new WorkflowJobEntity
        {
            InstanceId = instanceId,
            WorkflowDefinitionId = definition.Id,
            WorkflowKey = definition.WorkflowKey,
            ActivationId = Guid.NewGuid(),
            NodeId = 1,
            NodeName = "job",
            NodeType = kind == WorkflowJobKinds.TimerStart ? "timerStartEvent" : "serviceTask",
            Kind = kind,
            QueueClass = queueClass,
            Phase = phase,
            Status = WorkflowJobStatuses.Queued,
            Priority = priority,
            MaxAttempts = 4,
            FailureHandling = WorkflowJobFailureHandling.BoundaryFirst,
            RetryDelays = [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)],
            // Whole days away from the clock, so no job comes due during a test.
            DueAt = new DateTimeOffset(now.Year, now.Month, now.Day, 12, 0, 0, TimeSpan.Zero)
                .AddDays(-dueDaysAgo - (dueDaysAgo > 0 ? 1 : -1))
                .AddSeconds(dueOffsetSeconds),
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    /// <summary>Gives a job a lease that expires in the past or the future, with its attempt row.</summary>
    public static WorkflowJobEntity Running(WorkflowJobEntity job, int expiresInDays, int attempts = 1, bool resultReady = false)
    {
        var expiresAt = DateTimeOffset.UtcNow.AddDays(expiresInDays);
        job.Status = resultReady ? WorkflowJobStatuses.ResultReady : WorkflowJobStatuses.Running;
        job.AttemptCount = attempts;
        job.WorkerId = "earlier-worker";
        job.LeaseToken = Guid.NewGuid();
        job.LeaseGeneration = attempts;
        job.LeaseExpiresAt = expiresAt;
        job.HeartbeatAt = expiresAt.AddMinutes(-1);
        job.StartedAt = expiresAt.AddMinutes(-2);
        if (resultReady)
        {
            job.ResultReadyAt = expiresAt.AddMinutes(-1);
        }

        job.Attempts.Add(new WorkflowJobAttemptEntity
        {
            AttemptNumber = attempts,
            Status = resultReady ? WorkflowJobAttemptStatuses.ResultReady : WorkflowJobAttemptStatuses.Running,
            WorkerId = job.WorkerId,
            LeaseGeneration = job.LeaseGeneration,
            StartedAt = job.StartedAt.Value
        });
        return job;
    }

    /// <summary>Completes leased jobs, so the next round sees the queue without them.</summary>
    public static async Task CompleteAsync(ComparisonDatabase database, long[] ids)
    {
        await using var connection = await database.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            UPDATE flowbit.workflow_jobs
            SET "Status" = 'completed', "CompletedAt" = clock_timestamp(), "WorkerId" = NULL, "LeaseToken" = NULL, "LeaseExpiresAt" = NULL
            WHERE "Id" = ANY(@ids)
            """,
            connection);
        command.Parameters.AddWithValue("ids", ids);
        await command.ExecuteNonQueryAsync();
    }
}

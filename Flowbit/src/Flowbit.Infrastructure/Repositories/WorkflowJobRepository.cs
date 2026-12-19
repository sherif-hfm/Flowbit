using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Flowbit.Infrastructure.Data;
using Flowbit.Infrastructure.Entities;
using Flowbit.Service.Abstractions;
using Flowbit.Service.Models;
using Flowbit.Service.Services;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Flowbit.Infrastructure.Repositories;

public sealed class WorkflowJobRepository(
    AppDbContext dbContext,
    NpgsqlDataSource dataSource) : IWorkflowJobRepository
{
    private const int FailureDescriptionLimit = 1000;
    private const int CleanupMaxBatchesPerRun = 20;
    private static readonly TimeSpan CleanupTimeBudget = TimeSpan.FromSeconds(30);

    public async Task<WorkflowJobRecord> EnqueueAsync(
        WorkflowJobCreateRecord create,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(create.AutomaticActivationCount);
        var now = DateTimeOffset.UtcNow;
        var entity = CreateEntity(create, now);

        dbContext.WorkflowJobs.Add(entity);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception)
            when ((create.TimerSubscriptionId is not null
                      && create.ScheduledOccurrenceAt is not null
                   || create.ConditionalBoundarySubscriptionId is not null
                      && create.ConditionalBoundaryOccurrence is not null)
                  && exception.InnerException is PostgresException
                  {
                      SqlState: PostgresErrorCodes.UniqueViolation
                  })
        {
            dbContext.Entry(entity).State = EntityState.Detached;
            var existing = create.TimerSubscriptionId is not null
                ? await dbContext.WorkflowJobs.AsNoTracking().SingleAsync(job =>
                        job.TimerSubscriptionId == create.TimerSubscriptionId
                        && job.ScheduledOccurrenceAt == create.ScheduledOccurrenceAt,
                    cancellationToken)
                : await dbContext.WorkflowJobs.AsNoTracking().SingleAsync(job =>
                        job.ConditionalBoundarySubscriptionId
                            == create.ConditionalBoundarySubscriptionId
                        && job.ConditionalBoundaryOccurrence
                            == create.ConditionalBoundaryOccurrence,
                    cancellationToken);
            return MapJob(existing);
        }
        await dbContext.Database.ExecuteSqlRawAsync(
            "SELECT pg_notify('flowbit_jobs', '')",
            cancellationToken);
        return MapJob(entity);
    }

    public async Task<IReadOnlyList<WorkflowJobRecord>> EnqueueManyAsync(
        IReadOnlyList<WorkflowJobCreateRecord> creates,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(creates);
        if (creates.Count == 0)
        {
            return [];
        }

        var now = DateTimeOffset.UtcNow;
        var entities = new WorkflowJobEntity[creates.Count];
        for (var index = 0; index < creates.Count; index++)
        {
            var create = creates[index]
                ?? throw new ArgumentException("A workflow job batch cannot contain a null item.", nameof(creates));
            ArgumentOutOfRangeException.ThrowIfNegative(create.AutomaticActivationCount);
            entities[index] = CreateEntity(create, now);
        }

        dbContext.WorkflowJobs.AddRange(entities);
        await dbContext.SaveChangesAsync(cancellationToken);
        await dbContext.Database.ExecuteSqlRawAsync(
            "SELECT pg_notify('flowbit_jobs', '')",
            cancellationToken);
        return entities.Select(MapJob).ToArray();
    }

    public async Task<WorkflowJobRecord> EnqueueIncidentAsync(
        WorkflowJobCreateRecord create,
        string type,
        string summary,
        string? details,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(create.AutomaticActivationCount);
        var ownsTransaction = dbContext.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var now = DateTimeOffset.UtcNow;
        var job = new WorkflowJobEntity
        {
            InstanceId = create.InstanceId,
            WorkflowDefinitionId = create.WorkflowDefinitionId,
            WorkflowKey = create.WorkflowKey,
            TokenId = create.TokenId,
            MultiInstanceExecutionId = create.MultiInstanceExecutionId,
            AutomaticMultiInstanceItemId = create.AutomaticMultiInstanceItemId,
            MultiInstanceControlGeneration = create.MultiInstanceControlGeneration,
            UserTaskId = create.UserTaskId,
            TimerSubscriptionId = create.TimerSubscriptionId,
            ConditionalBoundarySubscriptionId = create.ConditionalBoundarySubscriptionId,
            ConditionalBoundaryOccurrence = create.ConditionalBoundaryOccurrence,
            CallInvocationId = create.CallInvocationId,
            ActivationId = create.ActivationId,
            AutomaticActivationCount = create.AutomaticActivationCount,
            NodeId = create.NodeId,
            NodeName = create.NodeName,
            NodeType = create.NodeType,
            Kind = create.Kind,
            QueueClass = create.QueueClass,
            Phase = create.Phase,
            Status = WorkflowJobStatuses.Incident,
            Priority = create.Priority,
            MaxAttempts = create.MaxAttempts,
            FailureHandling = create.FailureHandling,
            RetryDelays = create.RetryDelays.ToArray(),
            DueAt = create.DueAt,
            ScheduledOccurrenceAt = create.ScheduledOccurrenceAt,
            PayloadJson = CloneDocument(create.Payload),
            SnapshotId = create.SnapshotId,
            LastFailureCode = Truncate(type, 100),
            LastFailureDescription = Truncate(details ?? summary, FailureDescriptionLimit),
            CreatedAt = now,
            UpdatedAt = now
        };
        dbContext.WorkflowJobs.Add(job);
        // The generated job id is also the incident's immutable OriginalJobId.
        // Both saves remain in the caller's instance transaction (or the short
        // transaction owned by this method), so no observable job-only state is
        // possible.
        await dbContext.SaveChangesAsync(cancellationToken);

        var incident = new WorkflowIncidentEntity
        {
            JobId = job.Id,
            OriginalJobId = job.Id,
            Job = job,
            InstanceId = job.InstanceId,
            WorkflowDefinitionId = job.WorkflowDefinitionId,
            WorkflowKey = job.WorkflowKey,
            NodeId = job.NodeId,
            NodeName = job.NodeName,
            Type = Truncate(type, 100) ?? "jobFailure",
            Status = WorkflowIncidentStatuses.Open,
            Summary = Truncate(summary, 500) ?? "Workflow job paused.",
            Details = Truncate(details, 4000),
            CreatedAt = now,
            UpdatedAt = now
        };
        job.Incidents.Add(incident);
        dbContext.WorkflowIncidents.Add(incident);
        await dbContext.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
        return MapJob(job);
    }

    public async Task<WorkflowJobRecord?> GetAsync(
        long jobId,
        CancellationToken cancellationToken)
    {
        var entity = await dbContext.WorkflowJobs
            .AsNoTracking()
            .Include(job => job.Incidents.Where(incident =>
                incident.Status == WorkflowIncidentStatuses.Open))
            .SingleOrDefaultAsync(job => job.Id == jobId, cancellationToken);
        return entity is null ? null : MapJob(entity);
    }

    public async Task<WorkflowJobRecord?> GetForUpdateAsync(
        long jobId,
        CancellationToken cancellationToken)
    {
        var entity = await dbContext.WorkflowJobs
            .FromSqlInterpolated(
                $"""
                SELECT *
                FROM flowbit.workflow_jobs
                WHERE "Id" = {jobId}
                FOR UPDATE
                """)
            // Leasing and fenced phase changes use SQL updates. A previously
            // tracked queued record must not hide the lease or recovery state
            // that is protected by this database lock.
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);

        if (entity is null)
        {
            return null;
        }

        return MapJob(entity);
    }

    public async Task<IReadOnlyList<WorkflowJobRecord>> ListOpenByInstanceAsync(
        long instanceId,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        List<WorkflowJobEntity> entities;
        if (forUpdate)
        {
            entities = await dbContext.WorkflowJobs
                .FromSqlInterpolated(
                    $"""
                    SELECT *
                    FROM flowbit.workflow_jobs
                    WHERE "InstanceId" = {instanceId}
                      AND "Status" IN (
                          {WorkflowJobStatuses.Queued},
                          {WorkflowJobStatuses.Running},
                          {WorkflowJobStatuses.ResultReady},
                          {WorkflowJobStatuses.Retry},
                          {WorkflowJobStatuses.Incident})
                    ORDER BY "Id"
                    FOR UPDATE
                    """)
                .ToListAsync(cancellationToken);
        }
        else
        {
            entities = await dbContext.WorkflowJobs.AsNoTracking()
                .Where(job =>
                    job.InstanceId == instanceId
                    && (job.Status == WorkflowJobStatuses.Queued
                        || job.Status == WorkflowJobStatuses.Running
                        || job.Status == WorkflowJobStatuses.ResultReady
                        || job.Status == WorkflowJobStatuses.Retry
                        || job.Status == WorkflowJobStatuses.Incident))
                .OrderBy(job => job.Id)
                .ToListAsync(cancellationToken);
        }

        return entities.Select(MapJob).ToArray();
    }

    public async Task<IReadOnlyList<WorkflowIncidentRecord>> ListOpenIncidentsByInstanceAsync(
        long instanceId,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        List<WorkflowIncidentEntity> entities;
        if (forUpdate)
        {
            entities = await dbContext.WorkflowIncidents
                .FromSqlInterpolated(
                    $"""
                    SELECT *
                    FROM flowbit.workflow_incidents
                    WHERE "InstanceId" = {instanceId}
                      AND "Status" = {WorkflowIncidentStatuses.Open}
                    ORDER BY "Id"
                    FOR UPDATE
                    """)
                .ToListAsync(cancellationToken);
        }
        else
        {
            entities = await dbContext.WorkflowIncidents.AsNoTracking()
                .Where(incident =>
                    incident.InstanceId == instanceId
                    && incident.Status == WorkflowIncidentStatuses.Open)
                .OrderBy(incident => incident.Id)
                .ToListAsync(cancellationToken);
        }

        return entities.Select(MapIncident).ToArray();
    }

    public async Task<IReadOnlyList<WorkflowJobLeaseRecord>> LeaseRunnableAsync(
        WorkflowJobLeaseRequest request,
        CancellationToken cancellationToken)
    {
        if (request.MaxCount <= 0)
        {
            return [];
        }

        // A round is four round trips whatever it leases (PERF-01 phase 4): the candidates of both
        // classes in one batch, the choice in memory, the leases in one batch, and the commit; the
        // read of the leased jobs follows. One round at a time is all a dispatcher runs, so a slot
        // stays empty for as long as a round takes.
        var activityLimit = Math.Min(request.MaxCount, Math.Max(0, request.MaxActivityCount));
        var activityFirst = Math.Clamp(request.ActivityFirstCount, 0, activityLimit);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var candidates = await ReadLeaseCandidatesAsync(
            connection,
            transaction,
            request,
            activityLimit,
            activityFirst,
            includeExhaustedLeases: true,
            cancellationToken);
        if (candidates.ExhaustedLeaseIds.Count > 0)
        {
            // Rare. Exhausted leases become incidents before any job is chosen, so the candidates
            // are read again afterwards, as when this check was a statement of its own.
            await OpenExhaustedLeaseIncidentsAsync(
                connection,
                transaction,
                candidates.ExhaustedLeaseIds,
                cancellationToken);
            candidates = await ReadLeaseCandidatesAsync(
                connection,
                transaction,
                request,
                activityLimit,
                activityFirst,
                includeExhaustedLeases: false,
                cancellationToken);
        }

        var chosen = ChooseLeaseCandidates(request, candidates, activityLimit, activityFirst);
        var selected = await LeaseChosenAsync(connection, transaction, request, chosen, cancellationToken);

        // Cancellation before this point rolls the leases back. Once they are
        // committed, finish loading them even if the caller is stopping, so a
        // draining worker runs or releases every lease it owns instead of
        // orphaning it until expiry.
        await transaction.CommitAsync(CancellationToken.None);
        if (selected.Count == 0)
        {
            return [];
        }

        var ids = selected.Select(item => item.JobId).ToArray();
        var entities = await dbContext.WorkflowJobs
            .AsNoTracking()
            .Include(job => job.Incidents.Where(incident =>
                incident.Status == WorkflowIncidentStatuses.Open))
            .Where(job => ids.Contains(job.Id))
            .ToListAsync(CancellationToken.None);
        var byId = entities.ToDictionary(job => job.Id);

        return selected
            .Where(item => byId.ContainsKey(item.JobId))
            .Select(item => new WorkflowJobLeaseRecord(
                MapJob(byId[item.JobId]),
                item.LeaseToken,
                item.LeaseGeneration,
                item.AttemptNumber))
            .ToArray();
    }

    /// <summary>
    /// Turns the exhausted leases a round's first batch found and locked
    /// (<see cref="ExhaustedLeasesSql"/>) into incidents.
    /// </summary>
    private static async Task OpenExhaustedLeaseIncidentsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyList<long> ids,
        CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return;
        }

        await ReconcileExhaustedAdministrativeBatchesAsync(
            connection,
            transaction,
            ids,
            cancellationToken);
        await ReconcileExhaustedInstanceVersionChangeBatchesAsync(
            connection,
            transaction,
            ids,
            cancellationToken);
        await ReconcileExhaustedInstanceVariableUpdateBatchesAsync(
            connection,
            transaction,
            ids,
            cancellationToken);
        await ReconcileExhaustedSignalBroadcastsAsync(
            connection,
            transaction,
            ids,
            cancellationToken);

        await using (var attempts = new NpgsqlCommand(
            """
            UPDATE flowbit.workflow_job_attempts
            SET "Status" = 'leaseLost',
                "FinishedAt" = clock_timestamp(),
                "FailureCode" = 'leaseExpired',
                "FailureDescription" = 'The final permitted worker attempt lost its lease.'
            WHERE "JobId" = ANY(@ids)
              AND "Status" IN ('running', 'resultReady')
            """,
            connection,
            transaction))
        {
            attempts.Parameters.AddWithValue("ids", ids.ToArray());
            await attempts.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var incidents = new NpgsqlCommand(
            """
            INSERT INTO flowbit.workflow_incidents
                ("JobId", "OriginalJobId", "InstanceId", "WorkflowDefinitionId", "WorkflowKey",
                 "NodeId", "NodeName", "Type", "Status", "Summary", "Details",
                 "CreatedAt", "UpdatedAt")
            SELECT j."Id", j."Id", j."InstanceId", j."WorkflowDefinitionId", j."WorkflowKey",
                   j."NodeId", j."NodeName", 'lease_exhausted', 'open',
                   'Workflow job exhausted its attempts after a worker lease expired.',
                   'The external operation may have occurred. Review downstream idempotency before retrying.',
                   clock_timestamp(), clock_timestamp()
            FROM flowbit.workflow_jobs AS j
            WHERE j."Id" = ANY(@ids)
            ON CONFLICT ("JobId", "Status") WHERE "Status" = 'open' DO NOTHING
            """,
            connection,
            transaction))
        {
            incidents.Parameters.AddWithValue("ids", ids.ToArray());
            await incidents.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var jobs = new NpgsqlCommand(
            """
            UPDATE flowbit.workflow_jobs
            SET "Status" = 'incident',
                "WorkerId" = NULL,
                "LeaseToken" = NULL,
                "LeaseExpiresAt" = NULL,
                "HeartbeatAt" = NULL,
                "LastFailureCode" = 'lease_exhausted',
                "LastFailureDescription" = 'The final permitted worker attempt lost its lease.',
                "UpdatedAt" = clock_timestamp()
            WHERE "Id" = ANY(@ids)
            """,
            connection,
            transaction);
        jobs.Parameters.AddWithValue("ids", ids.ToArray());
        await jobs.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ReconcileExhaustedAdministrativeBatchesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyCollection<long> exhaustedJobIds,
        CancellationToken cancellationToken)
    {
        var batchIds = new List<long>();
        await using (var batches = new NpgsqlCommand(
            """
            SELECT batch."Id"
            FROM flowbit.administrative_action_batches AS batch
            WHERE (batch."PreparationJobId" = ANY(@jobIds)
                   AND batch."Status" = 'preparing')
               OR (batch."ExecutionJobId" = ANY(@jobIds)
                   AND (batch."Status" IN ('queued', 'running')
                        OR (batch."Status" = 'cancelled'
                            AND EXISTS (
                                SELECT 1
                                FROM flowbit.administrative_action_batch_items AS item
                                WHERE item."BatchId" = batch."Id"
                                  AND item."Status" = 'queued'))))
            ORDER BY batch."Id"
            FOR UPDATE
            """,
            connection,
            transaction))
        {
            batches.Parameters.AddWithValue("jobIds", exhaustedJobIds.ToArray());
            await using var reader = await batches.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                batchIds.Add(reader.GetInt64(0));
            }
        }
        if (batchIds.Count == 0)
        {
            return;
        }

        await using (var items = new NpgsqlCommand(
            """
            UPDATE flowbit.administrative_action_batch_items
            SET "Status" = 'failed',
                "ErrorCode" = 'lease_exhausted',
                "ErrorDescription" = 'The final permitted worker attempt lost its lease.',
                "UpdatedAt" = clock_timestamp(),
                "CompletedAt" = clock_timestamp()
            WHERE "BatchId" = ANY(@batchIds)
              AND "Status" IN ('preparing', 'eligible', 'queued')
            """,
            connection,
            transaction))
        {
            items.Parameters.AddWithValue("batchIds", batchIds.ToArray());
            await items.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var parents = new NpgsqlCommand(
            """
            WITH counts AS (
                SELECT selected."BatchId",
                       COUNT(item."Id")::integer AS "TotalItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'eligible')::integer
                           AS "EligibleItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'ineligible')::integer
                           AS "IneligibleItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'queued')::integer
                           AS "QueuedItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'succeeded')::integer
                           AS "SucceededItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'skipped')::integer
                           AS "SkippedItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'failed')::integer
                           AS "FailedItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'cancelled')::integer
                           AS "CancelledItemCount"
                FROM unnest(@batchIds::bigint[]) AS selected("BatchId")
                LEFT JOIN flowbit.administrative_action_batch_items AS item
                    ON item."BatchId" = selected."BatchId"
                GROUP BY selected."BatchId"
            )
            UPDATE flowbit.administrative_action_batches AS batch
            SET "Status" = CASE
                    WHEN batch."Status" = 'cancelled' THEN 'cancelled'
                    ELSE 'failed'
                END,
                "TotalItemCount" = counts."TotalItemCount",
                "EligibleItemCount" = counts."EligibleItemCount",
                "IneligibleItemCount" = counts."IneligibleItemCount",
                "QueuedItemCount" = counts."QueuedItemCount",
                "SucceededItemCount" = counts."SucceededItemCount",
                "SkippedItemCount" = counts."SkippedItemCount",
                "FailedItemCount" = counts."FailedItemCount",
                "CancelledItemCount" = counts."CancelledItemCount",
                "IssuesJson" = jsonb_build_array(jsonb_build_object(
                    'Code', 'lease_exhausted',
                    'Message', 'The final permitted worker attempt lost its lease.')),
                "UpdatedAt" = clock_timestamp(),
                "CompletedAt" = CASE
                    WHEN batch."Status" = 'cancelled'
                        THEN COALESCE(batch."CompletedAt", clock_timestamp())
                    ELSE clock_timestamp()
                END
            FROM counts
            WHERE batch."Id" = counts."BatchId"
            """,
            connection,
            transaction);
        parents.Parameters.AddWithValue("batchIds", batchIds.ToArray());
        await parents.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ReconcileExhaustedInstanceVersionChangeBatchesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyCollection<long> exhaustedJobIds,
        CancellationToken cancellationToken)
    {
        var batchIds = new List<long>();
        await using (var batches = new NpgsqlCommand(
            """
            SELECT batch."Id"
            FROM flowbit.workflow_instance_version_change_batches AS batch
            WHERE (batch."PreparationJobId" = ANY(@jobIds)
                   AND batch."Status" = 'preparing')
               OR (batch."ExecutionJobId" = ANY(@jobIds)
                   AND (batch."Status" IN ('queued', 'running')
                        OR (batch."Status" = 'cancelled'
                            AND EXISTS (
                                SELECT 1
                                FROM flowbit.workflow_instance_version_change_batch_items AS item
                                WHERE item."BatchId" = batch."Id"
                                  AND item."Status" = 'queued'))))
            ORDER BY batch."Id"
            FOR UPDATE
            """,
            connection,
            transaction))
        {
            batches.Parameters.AddWithValue("jobIds", exhaustedJobIds.ToArray());
            await using var reader = await batches.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                batchIds.Add(reader.GetInt64(0));
            }
        }
        if (batchIds.Count == 0)
        {
            return;
        }

        await using (var items = new NpgsqlCommand(
            """
            UPDATE flowbit.workflow_instance_version_change_batch_items
            SET "Status" = 'failed',
                "ErrorCode" = 'lease_exhausted',
                "ErrorDescription" = 'The final permitted worker attempt lost its lease.',
                "UpdatedAt" = clock_timestamp(),
                "CompletedAt" = clock_timestamp()
            WHERE "BatchId" = ANY(@batchIds)
              AND "Status" IN ('preparing', 'eligible', 'queued')
            """,
            connection,
            transaction))
        {
            items.Parameters.AddWithValue("batchIds", batchIds.ToArray());
            await items.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var parents = new NpgsqlCommand(
            """
            WITH counts AS (
                SELECT selected."BatchId",
                       COUNT(item."Id")::integer AS "TotalItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'eligible')::integer
                           AS "EligibleItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'ineligible')::integer
                           AS "IneligibleItemCount",
                       COUNT(*) FILTER (
                           WHERE item."Status" = 'ineligible'
                             AND (item."ErrorCode" IS NULL
                                  OR item."ErrorCode" NOT IN (
                                      'stale_since_selection',
                                      'stale_since_preparation',
                                      'stale')))::integer
                           AS "BlockedItemCount",
                       COUNT(*) FILTER (
                           WHERE item."WarningsJson" IS NOT NULL
                             AND jsonb_typeof(item."WarningsJson") = 'array'
                             AND jsonb_array_length(item."WarningsJson") > 0)::integer
                           AS "WarningItemCount",
                       COUNT(*) FILTER (
                           WHERE item."Status" IN ('ineligible', 'skipped')
                             AND item."ErrorCode" IN (
                                 'stale_since_selection',
                                 'stale_since_preparation',
                                 'stale'))::integer
                           AS "StaleItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'queued')::integer
                           AS "QueuedItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'succeeded')::integer
                           AS "SucceededItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'skipped')::integer
                           AS "SkippedItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'failed')::integer
                           AS "FailedItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'cancelled')::integer
                           AS "CancelledItemCount"
                FROM unnest(@batchIds::bigint[]) AS selected("BatchId")
                LEFT JOIN flowbit.workflow_instance_version_change_batch_items AS item
                    ON item."BatchId" = selected."BatchId"
                GROUP BY selected."BatchId"
            )
            UPDATE flowbit.workflow_instance_version_change_batches AS batch
            SET "Status" = CASE
                    WHEN batch."Status" = 'cancelled' THEN 'cancelled'
                    ELSE 'failed'
                END,
                "TotalItemCount" = counts."TotalItemCount",
                "EligibleItemCount" = counts."EligibleItemCount",
                "IneligibleItemCount" = counts."IneligibleItemCount",
                "BlockedItemCount" = counts."BlockedItemCount",
                "WarningItemCount" = counts."WarningItemCount",
                "StaleItemCount" = counts."StaleItemCount",
                "QueuedItemCount" = counts."QueuedItemCount",
                "SucceededItemCount" = counts."SucceededItemCount",
                "SkippedItemCount" = counts."SkippedItemCount",
                "FailedItemCount" = counts."FailedItemCount",
                "CancelledItemCount" = counts."CancelledItemCount",
                "IssuesJson" = jsonb_build_array(jsonb_build_object(
                    'Code', 'lease_exhausted',
                    'Message', 'The final permitted worker attempt lost its lease.')),
                "UpdatedAt" = clock_timestamp(),
                "CompletedAt" = CASE
                    WHEN batch."Status" = 'cancelled'
                        THEN COALESCE(batch."CompletedAt", clock_timestamp())
                    ELSE clock_timestamp()
                END
            FROM counts
            WHERE batch."Id" = counts."BatchId"
            """,
            connection,
            transaction);
        parents.Parameters.AddWithValue("batchIds", batchIds.ToArray());
        await parents.ExecuteNonQueryAsync(cancellationToken);
    }

    // A signal delivery job whose final lease expired fails its own pending deliveries,
    // those of its broadcast and definition, and recounts the broadcast. A share job of a
    // split definition fails only its own share, through the same condition its page query
    // uses (EVENT-04G); the other jobs of the definition keep delivering. Like cancel, it
    // locks the broadcast before the delivery rows. A delivery of a broadcast whose expiry
    // has passed did not run either, so it ends as expired rather than failed (EVENT-04E).
    // The recount derives the status from the rows as SignalBroadcastRepository's
    // RefreshCountsAsync does; the two statements change together.
    private static async Task ReconcileExhaustedSignalBroadcastsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyCollection<long> exhaustedJobIds,
        CancellationToken cancellationToken)
    {
        var broadcastIds = new List<long>();
        await using (var broadcasts = new NpgsqlCommand(
            """
            SELECT broadcast."Id"
            FROM flowbit.signal_broadcasts AS broadcast
            WHERE broadcast."Id" IN (
                SELECT link."BroadcastId"
                FROM flowbit.signal_broadcast_jobs AS link
                WHERE link."JobId" = ANY(@jobIds))
            ORDER BY broadcast."Id"
            FOR UPDATE
            """,
            connection,
            transaction))
        {
            broadcasts.Parameters.AddWithValue("jobIds", exhaustedJobIds.ToArray());
            await using var reader = await broadcasts.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                broadcastIds.Add(reader.GetInt64(0));
            }
        }
        if (broadcastIds.Count == 0)
        {
            return;
        }

        // The clock is read once, so one job's deliveries all end on one side of the expiry.
        await using (var deliveries = new NpgsqlCommand(
            $$"""
            WITH database_now AS (SELECT clock_timestamp() AS value)
            UPDATE flowbit.signal_deliveries AS delivery
            SET "Status" = CASE WHEN expired.yes THEN 'skipped' ELSE 'failed' END,
                "ResultCode" = CASE WHEN expired.yes THEN 'broadcast_expired' ELSE 'lease_exhausted' END,
                "ResultDescription" = CASE
                    WHEN expired.yes THEN NULL
                    ELSE 'The final permitted worker attempt lost its lease.'
                END,
                "AttemptCount" = CASE
                    WHEN expired.yes THEN delivery."AttemptCount"
                    ELSE delivery."AttemptCount" + 1
                END,
                "UpdatedAt" = database_now.value,
                "CompletedAt" = database_now.value
            FROM flowbit.signal_broadcast_jobs AS link
            JOIN flowbit.signal_broadcasts AS broadcast ON broadcast."Id" = link."BroadcastId"
            CROSS JOIN database_now
            CROSS JOIN LATERAL (
                SELECT COALESCE(broadcast."ExpiresAt" <= database_now.value, FALSE) AS yes
            ) AS expired
            WHERE link."JobId" = ANY(@jobIds)
              AND delivery."BroadcastId" = link."BroadcastId"
              AND delivery."WorkflowDefinitionId" = link."WorkflowDefinitionId"
              AND delivery."Status" = 'pending'
              AND {{SignalDeliveryShareSql.Condition("delivery", "link.\"ShareIndex\"", "link.\"ShareCount\"")}}
            """,
            connection,
            transaction))
        {
            deliveries.Parameters.AddWithValue("jobIds", exhaustedJobIds.ToArray());
            await deliveries.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var recount = new NpgsqlCommand(
            """
            WITH counts AS (
                SELECT
                    delivery."BroadcastId",
                    count(*) FILTER (WHERE delivery."Status" = 'pending')::int AS pending,
                    count(*) FILTER (WHERE delivery."Status" = 'delivered')::int AS delivered,
                    count(*) FILTER (WHERE delivery."Status" = 'skipped')::int AS skipped,
                    count(*) FILTER (WHERE delivery."Status" = 'failed')::int AS failed,
                    count(*) FILTER (WHERE delivery."Status" = 'cancelled')::int AS cancelled,
                    count(*) FILTER (WHERE delivery."Status" = 'skipped'
                                       AND delivery."ResultCode" = 'broadcast_expired')::int AS expired
                FROM flowbit.signal_deliveries AS delivery
                WHERE delivery."BroadcastId" = ANY(@broadcastIds)
                GROUP BY delivery."BroadcastId"
            )
            UPDATE flowbit.signal_broadcasts AS broadcast
            SET "DeliveredCount" = counts.delivered,
                "SkippedCount" = counts.skipped,
                "FailedCount" = counts.failed,
                "CancelledCount" = counts.cancelled,
                "ExpiredCount" = counts.expired,
                "Status" = CASE
                    WHEN broadcast."Status" IN ('cancelled', 'expired') THEN broadcast."Status"
                    WHEN counts.pending > 0 THEN 'delivering'
                    WHEN counts.expired > 0 THEN 'expired'
                    WHEN counts.failed > 0 THEN 'completedWithIssues'
                    ELSE 'completed'
                END,
                "CompletedAt" = CASE
                    WHEN broadcast."Status" NOT IN ('cancelled', 'expired') AND counts.pending > 0 THEN NULL
                    ELSE COALESCE(broadcast."CompletedAt", clock_timestamp())
                END,
                "UpdatedAt" = clock_timestamp()
            FROM counts
            WHERE broadcast."Id" = counts."BroadcastId"
            """,
            connection,
            transaction);
        recount.Parameters.AddWithValue("broadcastIds", broadcastIds.ToArray());
        await recount.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ReconcileExhaustedInstanceVariableUpdateBatchesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyCollection<long> exhaustedJobIds,
        CancellationToken cancellationToken)
    {
        var batchIds = new HashSet<long>();
        await using (var batches = new NpgsqlCommand(
            """
            SELECT batch."Id"
            FROM flowbit.instance_variable_update_batch_jobs AS link
            INNER JOIN flowbit.instance_variable_update_batches AS batch
                ON batch."Id" = link."BatchId"
            WHERE link."JobId" = ANY(@jobIds)
              AND (
                    (link."Phase" = 'prepare' AND batch."Status" = 'preparing')
                    OR
                    (link."Phase" = 'execute'
                     AND (batch."Status" IN ('queued', 'running')
                          OR (batch."Status" = 'cancelled'
                              AND EXISTS (
                                  SELECT 1
                                  FROM flowbit.instance_variable_update_batch_items AS pending
                                  WHERE pending."BatchId" = batch."Id"
                                    AND pending."Status" = 'queued'))))
                  )
            ORDER BY batch."Id"
            FOR UPDATE OF batch
            """,
            connection,
            transaction))
        {
            batches.Parameters.AddWithValue("jobIds", exhaustedJobIds.ToArray());
            await using var reader = await batches.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                batchIds.Add(reader.GetInt64(0));
            }
        }
        if (batchIds.Count == 0)
        {
            return;
        }

        await using (var items = new NpgsqlCommand(
            """
            UPDATE flowbit.instance_variable_update_batch_items AS item
            SET "Status" = 'failed',
                "ErrorCode" = 'lease_exhausted',
                "ErrorDescription" = 'The final permitted worker attempt lost its lease.',
                "UpdatedAt" = clock_timestamp(),
                "CompletedAt" = clock_timestamp()
            FROM flowbit.instance_variable_update_batch_jobs AS link
            WHERE link."JobId" = ANY(@jobIds)
              AND item."BatchId" = link."BatchId"
              AND item."CapturedWorkflowDefinitionId" = link."WorkflowDefinitionId"
              AND (
                    (link."Phase" = 'prepare' AND item."Status" = 'preparing')
                    OR
                    (link."Phase" = 'execute' AND item."Status" = 'queued')
                  )
            """,
            connection,
            transaction))
        {
            items.Parameters.AddWithValue("jobIds", exhaustedJobIds.ToArray());
            await items.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var parents = new NpgsqlCommand(
            """
            WITH counts AS (
                SELECT selected."BatchId",
                       COUNT(item."Id")::integer AS "TotalItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'preparing')::integer
                           AS "PreparingItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'eligible')::integer
                           AS "EligibleItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'ineligible')::integer
                           AS "IneligibleItemCount",
                       COUNT(*) FILTER (
                           WHERE item."WarningsJson" IS NOT NULL
                             AND jsonb_typeof(item."WarningsJson") = 'array'
                             AND jsonb_array_length(item."WarningsJson") > 0)::integer
                           AS "WarningItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'queued')::integer
                           AS "QueuedItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'succeeded')::integer
                           AS "SucceededItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'skipped')::integer
                           AS "SkippedItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'failed')::integer
                           AS "FailedItemCount",
                       COUNT(*) FILTER (WHERE item."Status" = 'cancelled')::integer
                           AS "CancelledItemCount"
                FROM unnest(@batchIds::bigint[]) AS selected("BatchId")
                LEFT JOIN flowbit.instance_variable_update_batch_items AS item
                    ON item."BatchId" = selected."BatchId"
                GROUP BY selected."BatchId"
            )
            UPDATE flowbit.instance_variable_update_batches AS batch
            SET "Status" = CASE
                    WHEN batch."Status" = 'cancelled' THEN 'cancelled'
                    WHEN batch."Status" = 'preparing'
                         AND counts."PreparingItemCount" = 0
                         AND counts."EligibleItemCount" > 0 THEN 'ready'
                    WHEN batch."Status" = 'preparing'
                         AND counts."PreparingItemCount" = 0 THEN 'completedWithIssues'
                    WHEN batch."Status" IN ('queued', 'running')
                         AND counts."QueuedItemCount" = 0 THEN 'completedWithIssues'
                    ELSE batch."Status"
                END,
                "TotalItemCount" = counts."TotalItemCount",
                "EligibleItemCount" = counts."EligibleItemCount",
                "IneligibleItemCount" = counts."IneligibleItemCount",
                "WarningItemCount" = counts."WarningItemCount",
                "QueuedItemCount" = counts."QueuedItemCount",
                "SucceededItemCount" = counts."SucceededItemCount",
                "SkippedItemCount" = counts."SkippedItemCount",
                "FailedItemCount" = counts."FailedItemCount",
                "CancelledItemCount" = counts."CancelledItemCount",
                "IssuesJson" = jsonb_build_array(jsonb_build_object(
                    'Code', 'lease_exhausted',
                    'Message', 'A workflow-version phase job exhausted its attempts after its final worker lease expired.')),
                "PreparedAt" = CASE
                    WHEN batch."Status" = 'preparing'
                         AND counts."PreparingItemCount" = 0
                        THEN COALESCE(batch."PreparedAt", clock_timestamp())
                    ELSE batch."PreparedAt"
                END,
                "UpdatedAt" = clock_timestamp(),
                "CompletedAt" = CASE
                    WHEN batch."Status" = 'cancelled'
                         AND counts."QueuedItemCount" = 0
                        THEN COALESCE(batch."CompletedAt", clock_timestamp())
                    WHEN batch."Status" = 'preparing'
                         AND counts."PreparingItemCount" = 0
                         AND counts."EligibleItemCount" = 0
                        THEN clock_timestamp()
                    WHEN batch."Status" IN ('queued', 'running')
                         AND counts."QueuedItemCount" = 0
                        THEN clock_timestamp()
                    ELSE batch."CompletedAt"
                END
            FROM counts
            WHERE batch."Id" = counts."BatchId"
            """,
            connection,
            transaction);
        parents.Parameters.AddWithValue("batchIds", batchIds.ToArray());
        await parents.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> HeartbeatAsync(
        WorkflowJobFence fence,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        var affected = await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE flowbit.workflow_jobs
            SET "HeartbeatAt" = clock_timestamp(),
                "LeaseExpiresAt" = clock_timestamp() + {leaseDuration},
                "UpdatedAt" = clock_timestamp()
            WHERE "Id" = {fence.JobId}
              AND "WorkerId" = {fence.WorkerId}
              AND "LeaseToken" = {fence.LeaseToken}
              AND "LeaseGeneration" = {fence.LeaseGeneration}
              AND "Status" IN ('running', 'resultReady')
              AND "LeaseExpiresAt" > clock_timestamp()
            """,
            cancellationToken);
        return affected == 1;
    }

    public async Task<bool> IsLeaseAliveAsync(
        WorkflowJobFence fence,
        CancellationToken cancellationToken)
    {
        // A plain MVCC read never waits for a concurrent finalizer's row lock.
        // It observes the old live fence until that transaction commits and
        // then promptly observes completion/cancellation on the next check.
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT EXISTS
            (
                SELECT 1
                FROM flowbit.workflow_jobs
                WHERE "Id" = @job_id
                  AND "WorkerId" = @worker_id
                  AND "LeaseToken" = @lease_token
                  AND "LeaseGeneration" = @lease_generation
                  AND "Status" IN ('running', 'resultReady')
                  AND "LeaseExpiresAt" > clock_timestamp()
            )
            """,
            connection);
        command.Parameters.AddWithValue("job_id", fence.JobId);
        command.Parameters.AddWithValue("worker_id", fence.WorkerId);
        command.Parameters.AddWithValue("lease_token", fence.LeaseToken);
        command.Parameters.AddWithValue("lease_generation", fence.LeaseGeneration);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken) ?? false);
    }

    public async Task<WorkflowJobSnapshotRecord?> SaveStageAsync(
        WorkflowJobFence fence,
        WorkflowJobStageRecord stage,
        int maxSnapshotBytes,
        CancellationToken cancellationToken)
    {
        var ownsTransaction = dbContext.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var job = await FindFencedTrackedAsync(fence, WorkflowJobStatuses.Running, cancellationToken);
        if (job is null)
        {
            return null;
        }

        if (job.SnapshotId is not null)
        {
            return await GetSnapshotAsync(job.SnapshotId.Value, cancellationToken);
        }

        using var variables = ToDocument(stage.Variables);
        using var outputVersions = ToDocument(stage.OutputVariableVersions);
        using var sharedVariableRevisions = stage.SharedVariableRevisions is null
            ? null
            : ToDocument(stage.SharedVariableRevisions);
        using var sharedOutputValueVersions = stage.SharedOutputValueVersions is null
            ? null
            : ToDocument(stage.SharedOutputValueVersions);
        using var invocation = CloneDocument(stage.Invocation);
        using var flowInfo = CloneDocument(stage.FlowInfo);
        var size = Utf8Size(invocation)
            + Utf8Size(variables)
            + Utf8Size(outputVersions)
            + Utf8Size(sharedVariableRevisions)
            + Utf8Size(sharedOutputValueVersions)
            + Utf8Size(flowInfo);
        if (size > maxSnapshotBytes)
        {
            throw new InvalidOperationException(
                $"Workflow job snapshot is {size} bytes; the configured maximum is {maxSnapshotBytes} bytes.");
        }

        var entity = new WorkflowJobSnapshotEntity
        {
            Kind = job.Kind,
            InvocationJson = CloneDocument(invocation),
            VariablesJson = CloneDocument(variables)!,
            OutputVariableVersionsJson = CloneDocument(outputVersions)!,
            SharedVariableRevisionsJson = CloneDocument(sharedVariableRevisions),
            SharedOutputValueVersionsJson = CloneDocument(sharedOutputValueVersions),
            FlowInfoJson = CloneDocument(flowInfo),
            EvaluationTime = stage.EvaluationTime,
            SizeBytes = size,
            CreatedAt = DateTimeOffset.UtcNow
        };
        dbContext.WorkflowJobSnapshots.Add(entity);
        await SaveInLockingTransactionAsync(cancellationToken);
        job.SnapshotId = entity.Id;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveInLockingTransactionAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
        return MapSnapshot(entity);
    }

    public async Task<WorkflowJobSnapshotRecord?> GetSnapshotAsync(
        long snapshotId,
        CancellationToken cancellationToken)
    {
        var entity = await dbContext.WorkflowJobSnapshots
            .AsNoTracking()
            .SingleOrDefaultAsync(snapshot => snapshot.Id == snapshotId, cancellationToken);
        return entity is null ? null : MapSnapshot(entity);
    }

    public async Task<bool> SaveResultReadyAsync(
        WorkflowJobFence fence,
        WorkflowJobResultRecord result,
        CancellationToken cancellationToken)
    {
        var ownsTransaction = dbContext.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var job = await FindFencedTrackedAsync(fence, WorkflowJobStatuses.Running, cancellationToken);
        if (job is null)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        job.Status = WorkflowJobStatuses.ResultReady;
        job.ResultJson = CloneDocument(result.Result);
        job.ErrorJson = CloneDocument(result.Error);
        job.LastFailureCode = Truncate(result.FailureCode, 100);
        job.LastFailureDescription = Truncate(result.FailureDescription, FailureDescriptionLimit);
        job.ResultReadyAt = now;
        job.UpdatedAt = now;

        var attempt = await GetCurrentAttemptAsync(job, cancellationToken);
        if (attempt is not null)
        {
            attempt.Status = WorkflowJobAttemptStatuses.ResultReady;
            attempt.FailureCode = job.LastFailureCode;
            attempt.FailureDescription = job.LastFailureDescription;
        }

        await SaveInLockingTransactionAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
        return true;
    }

    public async Task<bool> ReleaseResultReadyLeaseAsync(
        WorkflowJobFence fence,
        TimeSpan retryAfter,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(retryAfter, TimeSpan.Zero);
        var affected = await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE flowbit.workflow_jobs
            SET "LeaseExpiresAt" = clock_timestamp() + {retryAfter},
                "HeartbeatAt" = clock_timestamp(),
                "UpdatedAt" = clock_timestamp()
            WHERE "Id" = {fence.JobId}
              AND "WorkerId" = {fence.WorkerId}
              AND "LeaseToken" = {fence.LeaseToken}
              AND "LeaseGeneration" = {fence.LeaseGeneration}
              AND "Status" = 'resultReady'
              AND "LeaseExpiresAt" > clock_timestamp()
            """,
            cancellationToken);
        // A delayed release becomes runnable at its persisted deadline, which
        // idle dispatchers already observe through GetNextWakeAtAsync.
        if (affected == 1 && retryAfter == TimeSpan.Zero)
        {
            await dbContext.Database.ExecuteSqlRawAsync(
                "SELECT pg_notify('flowbit_jobs', '')",
                cancellationToken);
        }
        return affected == 1;
    }

    public async Task<bool> ReleaseLeaseAsync(
        WorkflowJobFence fence,
        CancellationToken cancellationToken)
    {
        // The attempt was counted when the lease was taken, so recovery by
        // another replica follows the same attempt rules as lease expiry. A
        // running attempt is closed as a worker shutdown, so its history does
        // not read as an expired lease; a result-ready attempt stays open for
        // finalization by the next lease.
        var affected = await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            WITH fenced AS
            (
                SELECT "Id", "Status", "AttemptCount"
                FROM flowbit.workflow_jobs
                WHERE "Id" = {fence.JobId}
                  AND "WorkerId" = {fence.WorkerId}
                  AND "LeaseToken" = {fence.LeaseToken}
                  AND "LeaseGeneration" = {fence.LeaseGeneration}
                  AND "Status" IN ('running', 'resultReady')
                  AND "LeaseExpiresAt" > clock_timestamp()
                FOR UPDATE
            ),
            closed_attempt AS
            (
                UPDATE flowbit.workflow_job_attempts AS a
                SET "Status" = 'leaseLost',
                    "FinishedAt" = clock_timestamp(),
                    "FailureCode" = 'workerShutdown',
                    "FailureDescription" = 'The worker stopped before the attempt finished and released its lease.'
                FROM fenced
                WHERE fenced."Status" = 'running'
                  AND a."JobId" = fenced."Id"
                  AND a."AttemptNumber" = fenced."AttemptCount"
                  AND a."LeaseGeneration" = {fence.LeaseGeneration}
                  AND a."Status" = 'running'
            )
            UPDATE flowbit.workflow_jobs AS j
            SET "LeaseExpiresAt" = clock_timestamp(),
                "HeartbeatAt" = clock_timestamp(),
                "UpdatedAt" = clock_timestamp()
            FROM fenced
            WHERE j."Id" = fenced."Id"
            """,
            cancellationToken);
        if (affected == 1)
        {
            await dbContext.Database.ExecuteSqlRawAsync(
                "SELECT pg_notify('flowbit_jobs', '')",
                cancellationToken);
        }
        return affected == 1;
    }

    public async Task<bool> CompleteAsync(
        WorkflowJobFence fence,
        CancellationToken cancellationToken)
    {
        var ownsTransaction = dbContext.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var job = await FindFencedTrackedAsync(
            fence,
            [WorkflowJobStatuses.Running, WorkflowJobStatuses.ResultReady],
            cancellationToken);
        if (job is null)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        job.Status = WorkflowJobStatuses.Completed;
        job.CompletedAt = now;
        job.UpdatedAt = now;
        ClearLease(job);

        var attempt = await GetCurrentAttemptAsync(job, cancellationToken);
        if (attempt is not null)
        {
            attempt.Status = WorkflowJobAttemptStatuses.Completed;
            attempt.FinishedAt = now;
        }

        await SaveInLockingTransactionAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
        return true;
    }

    public async Task<bool> ScheduleRetryAsync(
        WorkflowJobFence fence,
        DateTimeOffset dueAt,
        WorkflowJobResultRecord failure,
        CancellationToken cancellationToken)
    {
        var ownsTransaction = dbContext.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var job = await FindFencedTrackedAsync(
            fence,
            [WorkflowJobStatuses.Running, WorkflowJobStatuses.ResultReady],
            cancellationToken);
        if (job is null || job.AttemptCount >= job.MaxAttempts)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        job.Status = WorkflowJobStatuses.Retry;
        job.DueAt = dueAt;
        job.ResultJson = null;
        job.ErrorJson = CloneDocument(failure.Error);
        job.ResultReadyAt = null;
        job.LastFailureCode = Truncate(failure.FailureCode, 100);
        job.LastFailureDescription = Truncate(failure.FailureDescription, FailureDescriptionLimit);
        job.UpdatedAt = now;
        ClearLease(job);

        var attempt = await GetCurrentAttemptAsync(job, cancellationToken);
        if (attempt is not null)
        {
            attempt.Status = WorkflowJobAttemptStatuses.Failed;
            attempt.FinishedAt = now;
            attempt.FailureCode = job.LastFailureCode;
            attempt.FailureDescription = job.LastFailureDescription;
        }

        await SaveInLockingTransactionAsync(cancellationToken);
        await dbContext.Database.ExecuteSqlRawAsync(
            "SELECT pg_notify('flowbit_jobs', '')",
            cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
        return true;
    }

    public async Task<WorkflowIncidentRecord?> OpenIncidentAsync(
        WorkflowJobFence fence,
        string type,
        string summary,
        string? details,
        CancellationToken cancellationToken)
    {
        var ownsTransaction = dbContext.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var job = await FindFencedTrackedAsync(
            fence,
            [WorkflowJobStatuses.Running, WorkflowJobStatuses.ResultReady],
            cancellationToken);
        if (job is null)
        {
            return null;
        }

        await dbContext.Entry(job)
            .Collection(item => item.Incidents)
            .Query()
            .Where(incident => incident.Status == WorkflowIncidentStatuses.Open)
            .LoadAsync(cancellationToken);
        var existingIncident = job.Incidents.SingleOrDefault(incident =>
            incident.Status == WorkflowIncidentStatuses.Open);
        if (existingIncident is not null)
        {
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            return MapIncident(existingIncident);
        }

        var now = DateTimeOffset.UtcNow;
        var incident = new WorkflowIncidentEntity
        {
            JobId = job.Id,
            OriginalJobId = job.Id,
            InstanceId = job.InstanceId,
            WorkflowDefinitionId = job.WorkflowDefinitionId,
            WorkflowKey = job.WorkflowKey,
            NodeId = job.NodeId,
            NodeName = job.NodeName,
            Type = Truncate(type, 100) ?? "jobFailure",
            Status = WorkflowIncidentStatuses.Open,
            Summary = Truncate(summary, 500) ?? "Workflow job failed.",
            Details = Truncate(details, 4000),
            CreatedAt = now,
            UpdatedAt = now
        };
        dbContext.WorkflowIncidents.Add(incident);

        job.Status = WorkflowJobStatuses.Incident;
        job.UpdatedAt = now;
        ClearLease(job);

        var attempt = await GetCurrentAttemptAsync(job, cancellationToken);
        if (attempt is not null)
        {
            attempt.Status = WorkflowJobAttemptStatuses.Failed;
            attempt.FinishedAt = now;
            attempt.FailureCode = incident.Type;
            attempt.FailureDescription = Truncate(details ?? summary, FailureDescriptionLimit);
        }

        await SaveInLockingTransactionAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
        return MapIncident(incident);
    }

    public Task<int> CancelByInstanceAsync(
        long instanceId,
        string reason,
        CancellationToken cancellationToken) =>
        CancelAsync(
            dbContext.WorkflowJobs.Where(job => job.InstanceId == instanceId),
            reason,
            cancellationToken);

    public Task<int> CancelByTokenIdsAsync(
        long instanceId,
        IReadOnlyCollection<long> tokenIds,
        string reason,
        CancellationToken cancellationToken)
    {
        if (tokenIds.Count == 0)
        {
            return Task.FromResult(0);
        }

        return CancelAsync(
            dbContext.WorkflowJobs.Where(job =>
                job.InstanceId == instanceId
                && job.TokenId != null
                && tokenIds.Contains(job.TokenId.Value)),
            reason,
            cancellationToken);
    }

    public Task<int> CancelByTimerSubscriptionIdsAsync(
        IReadOnlyCollection<long> timerSubscriptionIds,
        string reason,
        CancellationToken cancellationToken)
    {
        if (timerSubscriptionIds.Count == 0)
        {
            return Task.FromResult(0);
        }

        return CancelAsync(
            dbContext.WorkflowJobs.Where(job =>
                job.TimerSubscriptionId != null
                && timerSubscriptionIds.Contains(job.TimerSubscriptionId.Value)),
            reason,
            cancellationToken);
    }

    public Task<int> CancelOtherJobsByTokenIdsAsync(
        long instanceId,
        IReadOnlyCollection<long> tokenIds,
        long? exceptJobId,
        string reason,
        CancellationToken cancellationToken)
    {
        if (tokenIds.Count == 0)
        {
            return Task.FromResult(0);
        }

        // A call message outlives its sender's token: it is the only thing that can
        // still deliver the result or stop the descendants.
        return CancelAsync(
            dbContext.WorkflowJobs.Where(job =>
                job.InstanceId == instanceId
                && job.TokenId != null
                && tokenIds.Contains(job.TokenId.Value)
                && job.Kind != WorkflowJobKinds.CallResume
                && job.Kind != WorkflowJobKinds.CallCancel
                && (exceptJobId == null || job.Id != exceptJobId.Value)),
            reason,
            cancellationToken);
    }

    public async Task<int> CancelCallMessageIncidentAsync(
        long invocationId,
        string kind,
        string reason,
        CancellationToken cancellationToken)
    {
        // CancelAsync reads its source again after changing the status, so the selection
        // cannot depend on that status.
        var jobIds = await dbContext.WorkflowJobs.AsNoTracking()
            .Where(job =>
                job.CallInvocationId == invocationId
                && job.Kind == kind
                && job.Status == WorkflowJobStatuses.Incident)
            .Select(job => job.Id)
            .ToListAsync(cancellationToken);
        return jobIds.Count == 0
            ? 0
            : await CancelAsync(
                dbContext.WorkflowJobs.Where(job => jobIds.Contains(job.Id)),
                reason,
                cancellationToken);
    }

    public Task<int> CancelTimerJobsByTokenIdsAsync(
        long instanceId,
        IReadOnlyCollection<long> tokenIds,
        long? exceptJobId,
        string reason,
        CancellationToken cancellationToken)
    {
        if (tokenIds.Count == 0)
        {
            return Task.FromResult(0);
        }

        return CancelAsync(
            dbContext.WorkflowJobs.Where(job =>
                job.InstanceId == instanceId
                && job.TokenId != null
                && tokenIds.Contains(job.TokenId.Value)
                && job.TimerSubscriptionId != null
                && (exceptJobId == null || job.Id != exceptJobId.Value)),
            reason,
            cancellationToken);
    }

    public Task<long> CountOpenByInstanceAsync(
        long instanceId,
        CancellationToken cancellationToken) => dbContext.Database.SqlQuery<long>($"""
            SELECT (
                SELECT count(*) FROM flowbit.workflow_jobs job WHERE job."InstanceId" = {instanceId}
                    AND job."Status" NOT IN ('completed', 'cancelled', 'skipped')
                    AND NOT (job."Kind" IN ('multiInstanceDispatch', 'multiInstanceComplete') AND EXISTS (
                        SELECT 1 FROM flowbit.multi_instance_executions body WHERE body."Id" = job."MultiInstanceExecutionId"
                            AND body."ActivityKind" <> 'userTask' AND body."Status" = 'active'))
            ) + (
                SELECT count(*) FROM flowbit.multi_instance_executions body WHERE body."InstanceId" = {instanceId}
                    AND body."ActivityKind" <> 'userTask' AND body."Status" = 'active'
            ) AS "Value"
            """).SingleAsync(cancellationToken);

    public async Task<WorkflowJobQueueStatisticsRecord> GetQueueStatisticsAsync(
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        // The share jobs of split signal broadcasts (EVENT-04G) are left out: a Worker holds
        // them back on purpose while its share slots are busy, so counted as runnable they would
        // read as a backlog the Worker cannot clear. The signal gauges show their pending work.
        await using var command = new NpgsqlCommand(
            """
            WITH observed AS MATERIALIZED
            (
                SELECT clock_timestamp() AS observed_at
            ),
            runnable AS MATERIALIZED
            (
                SELECT
                    j."QueueClass",
                    j."DueAt"
                FROM flowbit.workflow_jobs AS j
                CROSS JOIN observed AS o
                WHERE j."Status" IN ('queued', 'retry')
                  AND j."DueAt" <= o.observed_at
                  AND j."AttemptCount" < j."MaxAttempts"
                  AND (j."Kind" <> 'signalBroadcastDeliver' OR j."Phase" <> 'deliverShare')

                UNION ALL

                SELECT
                    j."QueueClass",
                    j."DueAt"
                FROM flowbit.workflow_jobs AS j
                CROSS JOIN observed AS o
                WHERE j."Status" = 'running'
                  AND j."LeaseExpiresAt" <= o.observed_at
                  AND j."AttemptCount" < j."MaxAttempts"
                  AND (j."Kind" <> 'signalBroadcastDeliver' OR j."Phase" <> 'deliverShare')

                UNION ALL

                SELECT
                    j."QueueClass",
                    j."DueAt"
                FROM flowbit.workflow_jobs AS j
                CROSS JOIN observed AS o
                WHERE j."Status" = 'resultReady'
                  AND j."LeaseExpiresAt" <= o.observed_at
                  AND (j."Kind" <> 'signalBroadcastDeliver' OR j."Phase" <> 'deliverShare')
            ),
            job_statistics AS
            (
                SELECT
                    count(*) AS runnable_depth,
                    min("DueAt") AS oldest_runnable_due_at,
                    count(*) FILTER (
                        WHERE "QueueClass" = 'control'
                    ) AS timer_control_runnable_count
                FROM runnable
            )
            SELECT
                s.runnable_depth,
                s.oldest_runnable_due_at,
                s.timer_control_runnable_count,
                (
                    SELECT count(*)
                    FROM flowbit.workflow_jobs AS leased
                    CROSS JOIN observed AS lease_observed
                    WHERE leased."Status" IN ('running', 'resultReady')
                      AND leased."LeaseExpiresAt" > lease_observed.observed_at
                ) AS active_lease_count,
                (
                    SELECT count(*)
                    FROM flowbit.workflow_incidents
                    WHERE "Status" = 'open'
                ) AS open_incident_count,
                o.observed_at
            FROM job_statistics AS s
            CROSS JOIN observed AS o
            """,
            connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("The workflow queue statistics query returned no row.");
        }

        static DateTimeOffset ReadUtc(NpgsqlDataReader dataReader, int ordinal) =>
            new(DateTime.SpecifyKind(dataReader.GetDateTime(ordinal), DateTimeKind.Utc));

        return new WorkflowJobQueueStatisticsRecord(
            reader.GetInt64(0),
            reader.IsDBNull(1) ? null : ReadUtc(reader, 1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            ReadUtc(reader, 5));
    }

    public Task<DateTimeOffset?> GetNextWakeAtAsync(
        CancellationToken cancellationToken) =>
        GetNextWakeAtAsync(includeSignalShares: true, cancellationToken);

    public async Task<DateTimeOffset?> GetNextWakeAtAsync(
        bool includeSignalShares,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        // A Worker with no share slot never leases the share jobs of split signal broadcasts
        // (EVENT-04G), so their due times must not keep it polling.
        await using var command = new NpgsqlCommand(
            """
            SELECT min(wake_at)
            FROM
            (
                SELECT min(j."DueAt") AS wake_at
                FROM flowbit.workflow_jobs AS j
                WHERE j."Status" IN ('queued', 'retry')
                  AND j."AttemptCount" < j."MaxAttempts"
                  AND (@include_shares OR j."Kind" <> 'signalBroadcastDeliver' OR j."Phase" <> 'deliverShare')

                UNION ALL

                SELECT min(j."LeaseExpiresAt") AS wake_at
                FROM flowbit.workflow_jobs AS j
                WHERE j."Status" = 'running'
                  AND j."AttemptCount" < j."MaxAttempts"
                  AND j."LeaseExpiresAt" IS NOT NULL
                  AND (@include_shares OR j."Kind" <> 'signalBroadcastDeliver' OR j."Phase" <> 'deliverShare')

                UNION ALL

                SELECT min(j."LeaseExpiresAt") AS wake_at
                FROM flowbit.workflow_jobs AS j
                WHERE j."Status" = 'resultReady'
                  AND j."LeaseExpiresAt" IS NOT NULL
                  AND (@include_shares OR j."Kind" <> 'signalBroadcastDeliver' OR j."Phase" <> 'deliverShare')
            ) AS durable_wakeups
            """,
            connection);
        command.Parameters.AddWithValue("include_shares", includeSignalShares);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(0))
        {
            return null;
        }

        return new DateTimeOffset(
            DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc));
    }

    public async Task<IReadOnlyDictionary<long, WorkflowInstanceJobSummaryRecord>>
        GetInstanceJobSummariesAsync(
            IReadOnlyCollection<long> instanceIds,
            CancellationToken cancellationToken)
    {
        if (instanceIds.Count == 0)
        {
            return new Dictionary<long, WorkflowInstanceJobSummaryRecord>();
        }

        var ids = instanceIds.Distinct().ToArray();
        var rows = await dbContext.WorkflowJobs
            .AsNoTracking()
            .Where(job =>
                job.InstanceId != null
                && ids.Contains(job.InstanceId.Value)
                && job.Status != WorkflowJobStatuses.Completed
                && job.Status != WorkflowJobStatuses.Cancelled
                && job.Status != WorkflowJobStatuses.Skipped)
            .GroupBy(job => job.InstanceId!.Value)
            .Select(group => new
            {
                InstanceId = group.Key,
                OpenCount = group.LongCount(),
                QueuedCount = group.LongCount(job =>
                    job.Status == WorkflowJobStatuses.Queued
                    || job.Status == WorkflowJobStatuses.Retry),
                RunningCount = group.LongCount(job =>
                    job.Status == WorkflowJobStatuses.Running
                    || job.Status == WorkflowJobStatuses.ResultReady),
                IncidentCount = group.LongCount(job =>
                    job.Status == WorkflowJobStatuses.Incident),
                NearestDueAt = group.Min(job =>
                    job.Status == WorkflowJobStatuses.Queued
                    || job.Status == WorkflowJobStatuses.Retry
                        ? (DateTimeOffset?)job.DueAt
                        : null)
            })
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(
            row => row.InstanceId,
            row => new WorkflowInstanceJobSummaryRecord(
                row.InstanceId,
                row.OpenCount,
                row.QueuedCount,
                row.RunningCount,
                row.IncidentCount,
                row.NearestDueAt));
    }

    public async Task<PagedResult<WorkflowJobRecord>> SearchJobsAsync(
        WorkflowJobQuery query,
        CancellationToken cancellationToken)
    {
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 200);
        var source = dbContext.WorkflowJobs.AsNoTracking();
        if (query.InstanceId is not null)
        {
            source = source.Where(job => job.InstanceId == query.InstanceId);
        }
        if (query.WorkflowDefinitionId is not null)
        {
            source = source.Where(job => job.WorkflowDefinitionId == query.WorkflowDefinitionId);
        }
        if (!string.IsNullOrWhiteSpace(query.WorkflowKey))
        {
            source = source.Where(job => job.WorkflowKey == query.WorkflowKey);
        }
        if (query.TokenId is not null)
        {
            source = source.Where(job => job.TokenId == query.TokenId);
        }
        if (query.Statuses.Count > 0)
        {
            source = source.Where(job => query.Statuses.Contains(job.Status));
        }
        if (query.Kinds.Count > 0)
        {
            source = source.Where(job => query.Kinds.Contains(job.Kind));
        }
        if (query.DueFrom is not null)
        {
            source = source.Where(job => job.DueAt >= query.DueFrom);
        }
        if (query.DueTo is not null)
        {
            source = source.Where(job => job.DueAt < query.DueTo);
        }

        var total = await source.LongCountAsync(cancellationToken);
        var cursorPaging = !string.IsNullOrWhiteSpace(query.Cursor);
        if (cursorPaging)
        {
            _ = WorkflowJobCursor.TryDecodeJob(
                query.Cursor,
                out var cursorUpdatedAt,
                out var cursorId);
            source = source.Where(job =>
                job.UpdatedAt < cursorUpdatedAt
                || job.UpdatedAt == cursorUpdatedAt && job.Id < cursorId);
        }
        var rows = await source
            .OrderByDescending(job => job.UpdatedAt)
            .ThenByDescending(job => job.Id)
            .Take(pageSize + 1)
            .Select(job => new
            {
                job.Id,
                job.InstanceId,
                job.WorkflowDefinitionId,
                job.WorkflowKey,
                job.TokenId,
                job.MultiInstanceExecutionId,
                job.UserTaskId,
                job.TimerSubscriptionId,
                job.ConditionalBoundarySubscriptionId,
                job.ConditionalBoundaryOccurrence,
                job.CallInvocationId,
                job.AutomaticMultiInstanceItemId,
                job.MultiInstanceControlGeneration,
                job.PublicationFenceRefreshRequested,
                job.ActivationId,
                job.AutomaticActivationCount,
                job.NodeId,
                job.NodeName,
                job.NodeType,
                job.Kind,
                job.QueueClass,
                job.Phase,
                job.Status,
                job.Priority,
                job.AttemptCount,
                job.MaxAttempts,
                job.FailureHandling,
                job.RetryDelays,
                job.DueAt,
                job.ScheduledOccurrenceAt,
                job.SnapshotId,
                job.WorkerId,
                job.LeaseToken,
                job.LeaseGeneration,
                job.LeaseExpiresAt,
                job.HeartbeatAt,
                job.LastFailureCode,
                job.LastFailureDescription,
                job.ResultReadyAt,
                IncidentId = job.Incidents
                    .Where(incident => incident.Status == WorkflowIncidentStatuses.Open)
                    .Select(incident => (long?)incident.Id)
                    .FirstOrDefault(),
                job.CreatedAt,
                job.UpdatedAt,
                job.StartedAt,
                job.CompletedAt
            })
            .ToListAsync(cancellationToken);
        var hasMore = rows.Count > pageSize;
        if (rows.Count > pageSize)
        {
            rows.RemoveAt(rows.Count - 1);
        }
        var nextCursor = hasMore && rows.Count > 0
            ? WorkflowJobCursor.EncodeJob(rows[^1].UpdatedAt, rows[^1].Id)
            : null;
        return new PagedResult<WorkflowJobRecord>(
            rows.Select(row => new WorkflowJobRecord(
                row.Id,
                row.InstanceId,
                row.WorkflowDefinitionId,
                row.WorkflowKey,
                row.TokenId,
                row.MultiInstanceExecutionId,
                row.UserTaskId,
                row.TimerSubscriptionId,
                row.ActivationId,
                row.NodeId,
                row.NodeName,
                row.NodeType,
                row.Kind,
                row.QueueClass,
                row.Phase,
                row.Status,
                row.Priority,
                row.AttemptCount,
                row.MaxAttempts,
                row.FailureHandling,
                row.RetryDelays,
                row.DueAt,
                row.ScheduledOccurrenceAt,
                null,
                row.SnapshotId,
                row.WorkerId,
                row.LeaseToken,
                row.LeaseGeneration,
                row.LeaseExpiresAt,
                row.HeartbeatAt,
                null,
                null,
                row.LastFailureCode,
                row.LastFailureDescription,
                row.ResultReadyAt,
                row.IncidentId,
                row.CreatedAt,
                row.UpdatedAt,
                row.StartedAt,
                row.CompletedAt,
                row.AutomaticActivationCount,
                row.ConditionalBoundarySubscriptionId,
                row.ConditionalBoundaryOccurrence,
                row.CallInvocationId,
                row.AutomaticMultiInstanceItemId,
                row.MultiInstanceControlGeneration,
                row.PublicationFenceRefreshRequested)).ToArray(),
            page,
            pageSize,
            total)
        {
            NextCursor = nextCursor
        };
    }

    public async Task<PagedResult<WorkflowJobAttemptRecord>> ListAttemptsAsync(
        long jobId,
        string? cursor,
        int pageSize,
        CancellationToken cancellationToken)
    {
        pageSize = Math.Clamp(pageSize, 1, 200);
        var source = dbContext.WorkflowJobAttempts
            .AsNoTracking()
            .Where(attempt => attempt.JobId == jobId);
        var total = await source.LongCountAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            _ = WorkflowJobCursor.TryDecodeAttempt(
                cursor,
                out var cursorAttempt,
                out var cursorId);
            source = source.Where(attempt =>
                attempt.AttemptNumber < cursorAttempt
                || attempt.AttemptNumber == cursorAttempt && attempt.Id < cursorId);
        }
        var entities = await source
            .OrderByDescending(attempt => attempt.AttemptNumber)
            .ThenByDescending(attempt => attempt.Id)
            .Take(pageSize + 1)
            .ToListAsync(cancellationToken);
        var hasMore = entities.Count > pageSize;
        if (hasMore)
        {
            entities.RemoveAt(entities.Count - 1);
        }
        var nextCursor = hasMore && entities.Count > 0
            ? WorkflowJobCursor.EncodeAttempt(
                entities[^1].AttemptNumber,
                entities[^1].Id)
            : null;
        return new PagedResult<WorkflowJobAttemptRecord>(
            entities.Select(MapAttempt).ToArray(),
            1,
            pageSize,
            total)
        {
            NextCursor = nextCursor
        };
    }

    public async Task<PagedResult<WorkflowIncidentRecord>> SearchIncidentsAsync(
        WorkflowIncidentQuery query,
        CancellationToken cancellationToken)
    {
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 200);
        var source = dbContext.WorkflowIncidents.AsNoTracking();
        if (query.InstanceId is not null)
        {
            source = source.Where(incident => incident.InstanceId == query.InstanceId);
        }
        if (query.WorkflowDefinitionId is not null)
        {
            source = source.Where(incident =>
                incident.WorkflowDefinitionId == query.WorkflowDefinitionId);
        }
        if (!string.IsNullOrWhiteSpace(query.WorkflowKey))
        {
            source = source.Where(incident => incident.WorkflowKey == query.WorkflowKey);
        }
        if (query.Statuses.Count > 0)
        {
            source = source.Where(incident => query.Statuses.Contains(incident.Status));
        }
        if (query.Types.Count > 0)
        {
            source = source.Where(incident => query.Types.Contains(incident.Type));
        }

        var total = await source.LongCountAsync(cancellationToken);
        var cursorPaging = !string.IsNullOrWhiteSpace(query.Cursor);
        if (cursorPaging)
        {
            _ = WorkflowJobCursor.TryDecodeIncident(
                query.Cursor,
                out var cursorUpdatedAt,
                out var cursorId);
            source = source.Where(incident =>
                incident.UpdatedAt < cursorUpdatedAt
                || incident.UpdatedAt == cursorUpdatedAt && incident.Id < cursorId);
        }
        var rows = await source
            .OrderByDescending(incident => incident.UpdatedAt)
            .ThenByDescending(incident => incident.Id)
            .Take(pageSize + 1)
            .Select(incident => new
            {
                incident.Id,
                JobId = incident.OriginalJobId,
                incident.InstanceId,
                incident.WorkflowDefinitionId,
                incident.WorkflowKey,
                incident.NodeId,
                incident.NodeName,
                incident.Type,
                incident.Status,
                incident.Summary,
                incident.ResolvedBy,
                incident.CreatedAt,
                incident.UpdatedAt,
                incident.ResolvedAt,
                AutomaticMultiInstanceItemId = incident.Job == null ? null : incident.Job.AutomaticMultiInstanceItemId,
                CallTargetInstanceId = incident.Job!.Kind == WorkflowJobKinds.CallResume
                    ? (long?)incident.Job.CallInvocation!.ParentInstanceId
                    : incident.Job.Kind == WorkflowJobKinds.CallCancel
                        ? incident.Job.CallInvocation!.ChildInstanceId
                        : null
            })
            .ToListAsync(cancellationToken);
        var hasMore = rows.Count > pageSize;
        if (rows.Count > pageSize)
        {
            rows.RemoveAt(rows.Count - 1);
        }
        var nextCursor = hasMore && rows.Count > 0
            ? WorkflowJobCursor.EncodeIncident(rows[^1].UpdatedAt, rows[^1].Id)
            : null;
        return new PagedResult<WorkflowIncidentRecord>(
            rows.Select(incident => new WorkflowIncidentRecord(
                incident.Id,
                incident.JobId,
                incident.InstanceId,
                incident.WorkflowDefinitionId,
                incident.WorkflowKey,
                incident.NodeId,
                incident.NodeName,
                incident.Type,
                incident.Status,
                incident.Summary,
                Details: null,
                incident.ResolvedBy,
                incident.CreatedAt,
                incident.UpdatedAt,
                incident.ResolvedAt,
                incident.CallTargetInstanceId,
                incident.AutomaticMultiInstanceItemId)).ToArray(),
            page,
            pageSize,
            total)
        {
            NextCursor = nextCursor
        };
    }

    public async Task<WorkflowIncidentRecord?> GetIncidentAsync(
        long incidentId,
        CancellationToken cancellationToken)
    {
        var row = await dbContext.WorkflowIncidents
            .AsNoTracking()
            .Where(incident => incident.Id == incidentId)
            .Select(incident => new
            {
                Incident = incident,
                AutomaticMultiInstanceItemId = incident.Job == null ? null : incident.Job.AutomaticMultiInstanceItemId,
                CallTargetInstanceId = incident.Job!.Kind == WorkflowJobKinds.CallResume
                    ? (long?)incident.Job.CallInvocation!.ParentInstanceId
                    : incident.Job.Kind == WorkflowJobKinds.CallCancel
                        ? incident.Job.CallInvocation!.ChildInstanceId
                        : null
            })
            .SingleOrDefaultAsync(cancellationToken);
        return row is null
            ? null
            : MapIncident(row.Incident) with
            {
                CallTargetInstanceId = row.CallTargetInstanceId,
                AutomaticMultiInstanceItemId = row.AutomaticMultiInstanceItemId
            };
    }

    public async Task<WorkflowJobRecord?> RetryIncidentAsync(
        long incidentId,
        string resolvedBy,
        DateTimeOffset dueAt,
        CancellationToken cancellationToken)
    {
        var incidentLookup = await dbContext.WorkflowIncidents
            .AsNoTracking()
            .Where(incident => incident.Id == incidentId)
            .Select(incident => new
            {
                incident.Id,
                incident.JobId,
                incident.InstanceId,
                TokenId = incident.Job == null ? null : incident.Job.TokenId,
                MultiInstanceExecutionId = incident.Job == null ? null : incident.Job.MultiInstanceExecutionId,
                AutomaticMultiInstanceItemId = incident.Job == null ? null : incident.Job.AutomaticMultiInstanceItemId,
                JobKind = incident.Job == null ? null : incident.Job.Kind,
                ActivationId = incident.Job == null
                    ? (Guid?)null
                    : incident.Job.ActivationId
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (incidentLookup is null)
        {
            return null;
        }
        if (incidentLookup.JobId is null)
        {
            throw new WorkflowConflictException(
                "The incident is resolved and its retained job is no longer retryable.");
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        // Instance-owned retries follow the runtime lock order before touching
        // the job or a paused timer subscription. This prevents a retry from
        // racing host completion/cancellation and mutating timer state outside
        // the owning instance fence.
        WorkflowInstanceEntity? lockedInstance = null;
        if (incidentLookup.InstanceId is long instanceId)
        {
            lockedInstance = await dbContext.WorkflowInstances
                .FromSqlInterpolated(
                    $"""
                    SELECT *
                    FROM flowbit.workflow_instances
                    WHERE "Id" = {instanceId}
                    FOR UPDATE
                    """)
                .SingleOrDefaultAsync(cancellationToken)
                ?? throw new WorkflowConflictException(
                    "The incident's workflow instance no longer exists.");
        }
        ExecutionTokenEntity? lockedToken = null;
        if (incidentLookup.TokenId is long tokenId)
        {
            lockedToken = await dbContext.ExecutionTokens
                .FromSqlInterpolated(
                    $"""
                    SELECT *
                    FROM flowbit.execution_tokens
                    WHERE "Id" = {tokenId}
                    FOR UPDATE
                    """)
                .SingleOrDefaultAsync(cancellationToken)
                ?? throw new WorkflowConflictException(
                    "The incident's execution token no longer exists.");
        }
        MultiInstanceExecutionEntity? automaticBody = null;
        MultiInstanceActivityItemEntity? automaticItem = null;
        // Only the body's own item and control jobs need an open body. Its
        // async-after job also names the body, but runs after settlement, so
        // it is retried as an ordinary job.
        if (incidentLookup.MultiInstanceExecutionId is long bodyId
            && incidentLookup.JobKind is WorkflowJobKinds.MultiInstanceItem
                or WorkflowJobKinds.MultiInstanceDispatch or WorkflowJobKinds.MultiInstanceComplete)
        {
            automaticBody = await dbContext.MultiInstanceExecutions
                .FromSqlInterpolated($"SELECT * FROM flowbit.multi_instance_executions WHERE \"Id\" = {bodyId} AND \"ActivityKind\" <> 'userTask' FOR UPDATE")
                .SingleOrDefaultAsync(cancellationToken);
            if (automaticBody is not null && (automaticBody.Status != "active"
                || automaticBody.InstanceId != incidentLookup.InstanceId || automaticBody.TokenId != incidentLookup.TokenId
                || automaticBody.ActivationId != incidentLookup.ActivationId))
                throw new WorkflowConflictException("The automatic multi-instance body is no longer current.");
            if (incidentLookup.AutomaticMultiInstanceItemId is long itemId)
            {
                automaticItem = await dbContext.MultiInstanceActivityItems
                    .FromSqlInterpolated($"SELECT * FROM flowbit.multi_instance_activity_items WHERE \"Id\" = {itemId} AND \"MultiInstanceExecutionId\" = {bodyId} FOR UPDATE")
                    .SingleOrDefaultAsync(cancellationToken);
                if (automaticBody is null || automaticItem?.Status != "active")
                    throw new WorkflowConflictException("The automatic multi-instance item is no longer retryable.");
            }
        }
        var job = await dbContext.WorkflowJobs
            .FromSqlInterpolated(
                $"""
                SELECT *
                FROM flowbit.workflow_jobs
                WHERE "Id" = {incidentLookup.JobId.Value}
                FOR UPDATE
                """)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new WorkflowConflictException(
                "The incident's durable job no longer exists.");
        // A call message's owner may already be terminal: a child's callResume and an
        // abandoned parent's callCancel still have work to finish.
        var ownerMayBeTerminal = job.Kind is WorkflowJobKinds.CallResume or WorkflowJobKinds.CallCancel;
        if (lockedInstance is not null
            && ((lockedInstance.Status != WorkflowInstanceStatuses.Running && !ownerMayBeTerminal)
                || job.InstanceId != lockedInstance.Id)
            || lockedToken is not null
            && (lockedToken.InstanceId != job.InstanceId
                || (lockedToken.Status != ExecutionTokenStatuses.Active && !ownerMayBeTerminal)
                || lockedToken.ActivationId != job.ActivationId
                || incidentLookup.ActivationId != job.ActivationId))
        {
            throw new WorkflowConflictException(
                "The incident's workflow activation is no longer current.");
        }
        var incident = await dbContext.WorkflowIncidents
            .FromSqlInterpolated(
                $"""
                SELECT *
                FROM flowbit.workflow_incidents
                WHERE "Id" = {incidentLookup.Id}
                FOR UPDATE
                """)
            .SingleAsync(cancellationToken);
        if (incident.Status != WorkflowIncidentStatuses.Open
            || job.Status != WorkflowJobStatuses.Incident)
        {
            throw new WorkflowConflictException(
                "The incident was already resolved or its job is no longer awaiting retry.");
        }

        var restartsAutomaticAllowance = string.Equals(
            incident.Type,
            WorkflowIncidentTypes.AutomaticLoopLimit,
            StringComparison.Ordinal);
        if (restartsAutomaticAllowance
            && (lockedToken is null
                || lockedToken.WaitingJobId != job.Id
                || !string.Equals(lockedToken.WaitState, job.Phase, StringComparison.Ordinal)))
        {
            throw new WorkflowConflictException(
                "The automatic-loop incident no longer owns the token's exact durable wait.");
        }
        if (job.Kind == WorkflowJobKinds.ConditionalWake
            && (lockedToken is null
                || lockedToken.WaitingJobId != job.Id
                || !string.Equals(
                    lockedToken.WaitState,
                    ExecutionTokenWaitStates.ConditionalWake,
                    StringComparison.Ordinal)))
        {
            throw new WorkflowConflictException(
                "The conditional-wake incident no longer owns the token's exact durable wait.");
        }

        TimerSubscriptionEntity? pausedSubscription = null;
        if (job.TimerSubscriptionId is long subscriptionId)
        {
            pausedSubscription = await dbContext.TimerSubscriptions
                .FromSqlInterpolated(
                    $"""
                    SELECT *
                    FROM flowbit.timer_subscriptions
                    WHERE "Id" = {subscriptionId}
                    FOR UPDATE
                    """)
                .SingleOrDefaultAsync(cancellationToken);
            if (pausedSubscription is null)
            {
                throw new WorkflowConflictException(
                    "The incident's timer subscription no longer exists.");
            }
            if (pausedSubscription.Status == TimerSubscriptionStatuses.Paused)
            {
                pausedSubscription.Status = TimerSubscriptionStatuses.Active;
                pausedSubscription.UpdatedAt = dueAt;
            }
            else if (pausedSubscription.Status != TimerSubscriptionStatuses.Active)
            {
                throw new WorkflowConflictException(
                    "The incident's timer subscription is no longer active or resumable.");
            }
        }

        var now = DateTimeOffset.UtcNow;
        if (restartsAutomaticAllowance)
        {
            var restartedCount = WorkflowAutomaticActivationGuard.RestartBlockedActivation();
            lockedToken!.AutomaticActivationCount = restartedCount;
            lockedToken.UpdatedAt = now;
            job.AutomaticActivationCount = restartedCount;
        }
        incident.Status = WorkflowIncidentStatuses.Resolved;
        incident.ResolvedBy = Truncate(resolvedBy, 300) ?? "system";
        incident.ResolvedAt = now;
        incident.UpdatedAt = now;
        job.Status = WorkflowJobStatuses.Queued;
        job.MaxAttempts = Math.Max(job.MaxAttempts, checked(job.AttemptCount + 1));
        job.DueAt = dueAt;
        job.UpdatedAt = now;
        // A call item publishes its saved candidate from the child's callResume.
        // The parent's rows are only read here: this transaction must never lock
        // a second existing instance.
        var deliveredItemId = job.Kind == WorkflowJobKinds.CallResume && job.CallInvocationId is long deliveredInvocationId
            ? await dbContext.CallActivityExecutions.AsNoTracking()
                .Where(call => call.Id == deliveredInvocationId)
                .Select(call => call.AutomaticMultiInstanceItemId)
                .SingleOrDefaultAsync(cancellationToken)
            : null;
        var automaticCallPublication = deliveredItemId is long candidateItemId
            && await dbContext.MultiInstanceActivityItems.AsNoTracking()
                .AnyAsync(item => item.Id == candidateItemId && item.CandidateJson != null, cancellationToken);
        var publicationOnly = automaticCallPublication || automaticBody is not null
            && (automaticItem?.CandidateJson is not null || job.Kind == WorkflowJobKinds.MultiInstanceComplete);
        if (!publicationOnly)
        {
            job.ResultReadyAt = null;
            job.ResultJson = null;
        }
        job.ErrorJson = null;
        if (publicationOnly)
        {
            // Only an output-conflict retry authorizes replacement of a newer value.
            // Other incidents retain the candidate AND its original version fences.
            job.PublicationFenceRefreshRequested = incident.Type == "output_version_conflict";
        }
        else if (string.Equals(
                incident.Type,
                "output_version_conflict",
                StringComparison.Ordinal))
        {
            // The immutable snapshot contains the conflicting output row ids.
            // Manual retry explicitly requests a fresh stage/invocation under
            // the same stable job id; the orphaned snapshot is retained until
            // normal cleanup.
            job.SnapshotId = null;
        }
        if (automaticBody is not null)
        {
            if (automaticItem is not null)
            {
                automaticItem.ErrorCode = null;
                automaticItem.ErrorDescription = null;
                automaticItem.UpdatedAt = now;
            }
            var otherBlockedItem = await dbContext.WorkflowIncidents.AsNoTracking().AnyAsync(other =>
                other.Id != incident.Id && other.Status == WorkflowIncidentStatuses.Open
                && other.Job != null && other.Job.MultiInstanceExecutionId == automaticBody.Id,
                cancellationToken);
            if (!otherBlockedItem) automaticBody.AdmissionBlockedReason = null;
        }
        job.LastFailureCode = null;
        job.LastFailureDescription = null;
        ClearLease(job);
        await dbContext.SaveChangesAsync(cancellationToken);
        await dbContext.Database.ExecuteSqlRawAsync(
            "SELECT pg_notify('flowbit_jobs', '')",
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return MapJob(job);
    }

    public async Task<WorkflowJobCleanupResult> CleanupAsync(
        DateTimeOffset completedJobsBefore,
        DateTimeOffset resolvedIncidentsBefore,
        int batchSize,
        CancellationToken cancellationToken)
    {
        batchSize = Math.Clamp(batchSize, 1, 1000);
        var elapsed = Stopwatch.StartNew();
        var jobsDeleted = 0;
        var attemptsDeleted = 0;
        var snapshotsDeleted = 0;
        var incidentsDeleted = 0;
        for (var batch = 0;
             batch < CleanupMaxBatchesPerRun && elapsed.Elapsed < CleanupTimeBudget;
             batch++)
        {
            var result = await CleanupBatchAsync(
                completedJobsBefore,
                resolvedIncidentsBefore,
                batchSize,
                cancellationToken);
            jobsDeleted += result.JobsDeleted;
            attemptsDeleted += result.AttemptsDeleted;
            snapshotsDeleted += result.SnapshotsDeleted;
            incidentsDeleted += result.IncidentsDeleted;
            if (result.JobsDeleted == 0
                && result.AttemptsDeleted == 0
                && result.SnapshotsDeleted == 0
                && result.IncidentsDeleted == 0)
            {
                break;
            }
        }

        return new WorkflowJobCleanupResult(
            jobsDeleted,
            attemptsDeleted,
            snapshotsDeleted,
            incidentsDeleted);
    }

    private async Task<WorkflowJobCleanupResult> CleanupBatchAsync(
        DateTimeOffset completedJobsBefore,
        DateTimeOffset resolvedIncidentsBefore,
        int batchSize,
        CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var incidentIds = await dbContext.WorkflowIncidents
            .Where(incident =>
                incident.Status == WorkflowIncidentStatuses.Resolved
                && incident.ResolvedAt < resolvedIncidentsBefore)
            .OrderBy(incident => incident.ResolvedAt)
            .ThenBy(incident => incident.Id)
            .Select(incident => incident.Id)
            .Take(batchSize)
            .ToListAsync(cancellationToken);
        var incidentsDeleted = incidentIds.Count == 0
            ? 0
            : await dbContext.WorkflowIncidents
                .Where(incident => incidentIds.Contains(incident.Id))
                .ExecuteDeleteAsync(cancellationToken);

        var jobIds = await dbContext.WorkflowJobs
            .Where(job =>
                (job.Status == WorkflowJobStatuses.Completed
                 || job.Status == WorkflowJobStatuses.Cancelled
                 || job.Status == WorkflowJobStatuses.Skipped)
                && job.CompletedAt < completedJobsBefore
                && job.WorkerId == null
                && job.LeaseToken == null
                && job.LeaseExpiresAt == null
                && !dbContext.WorkflowIncidents.Any(incident =>
                    incident.JobId == job.Id
                    && incident.Status == WorkflowIncidentStatuses.Open))
            .OrderBy(job => job.CompletedAt)
            .ThenBy(job => job.Id)
            .Select(job => job.Id)
            .Take(batchSize)
            .ToListAsync(cancellationToken);
        var attemptsDeleted = jobIds.Count == 0
            ? 0
            : await dbContext.WorkflowJobAttempts
                .Where(attempt => jobIds.Contains(attempt.JobId))
                .CountAsync(cancellationToken);
        var jobsDeleted = jobIds.Count == 0
            ? 0
            : await dbContext.WorkflowJobs
                .Where(job => jobIds.Contains(job.Id))
                .ExecuteDeleteAsync(cancellationToken);

        var orphanSnapshotIds = await dbContext.WorkflowJobSnapshots
            .Where(snapshot => !dbContext.WorkflowJobs.Any(job => job.SnapshotId == snapshot.Id)
                && !dbContext.MultiInstanceExecutions.Any(body => body.InputSnapshotId == snapshot.Id))
            .OrderBy(snapshot => snapshot.Id)
            .Select(snapshot => snapshot.Id)
            .Take(batchSize)
            .ToListAsync(cancellationToken);
        var snapshotsDeleted = orphanSnapshotIds.Count == 0
            ? 0
            : await dbContext.WorkflowJobSnapshots
                .Where(snapshot => orphanSnapshotIds.Contains(snapshot.Id))
                .ExecuteDeleteAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return new WorkflowJobCleanupResult(
            jobsDeleted,
            attemptsDeleted,
            snapshotsDeleted,
            incidentsDeleted);
    }

    // A round's first batch. The exhausted leases it returns are locked, and
    // OpenExhaustedLeaseIncidentsAsync turns them into incidents.
    private const string ExhaustedLeasesSql =
        """
        SELECT "Id"
        FROM flowbit.workflow_jobs
        WHERE "Status" = 'running'
          AND "LeaseExpiresAt" <= clock_timestamp()
          AND "AttemptCount" >= "MaxAttempts"
        ORDER BY "LeaseExpiresAt", "Id"
        FOR UPDATE SKIP LOCKED
        LIMIT @limit
        """;

    // Available work and expired leases stay in separate statements so each can use its small
    // partial index. Result-ready recovery is first because it never repeats the external
    // invocation. Fairness is ranked before the candidate limit: limiting an ordered frontier
    // first lets a single busy instance hide every other runnable instance indefinitely.
    //
    // EVENT-04G: a Worker with no share slot left leaves the share jobs of split signal
    // broadcasts out before the ranking, so a family's other jobs are not held behind a share
    // job it would skip.
    private const string ResultReadyCandidatesSql =
        """
        WITH ranked AS MATERIALIZED
        (
            SELECT
                j."Id",
                j."InstanceId",
                j."WorkflowKey",
                j."LeaseExpiresAt",
                row_number() OVER
                (
                    PARTITION BY
                        (j."InstanceId" IS NULL),
                        COALESCE(j."InstanceId"::text, j."WorkflowKey")
                    ORDER BY j."LeaseExpiresAt", j."Id"
                ) AS fairness_rank
            FROM flowbit.workflow_jobs AS j
            WHERE j."QueueClass" = @queue_class
              AND j."Status" = 'resultReady'
              AND j."LeaseExpiresAt" <= clock_timestamp()
              AND (@signal_shares_allowed
                   OR j."Kind" <> 'signalBroadcastDeliver'
                   OR j."Phase" <> 'deliverShare')
              AND
              (
                  @enforce_instance_cap = FALSE
                  OR j."InstanceId" IS NULL
                  OR NOT EXISTS
                  (
                      SELECT 1
                      FROM flowbit.workflow_jobs AS active
                      WHERE active."InstanceId" = j."InstanceId"
                        AND active."QueueClass" = 'activity'
                        AND active."Status" IN ('running', 'resultReady')
                        AND active."LeaseExpiresAt" > clock_timestamp()
                      GROUP BY active."InstanceId"
                      HAVING count(*) >= @max_per_instance
                  )
              )
        ),
        fair AS MATERIALIZED
        (
            SELECT "Id", "LeaseExpiresAt"
            FROM ranked
            WHERE fairness_rank = 1
            ORDER BY "LeaseExpiresAt", "Id"
            LIMIT @candidate_limit
        )
        SELECT
            j."Id",
            j."InstanceId",
            j."WorkflowKey",
            j."Status",
            j."AttemptCount",
            j."MaxAttempts",
            (j."Kind" = 'signalBroadcastDeliver' AND j."Phase" = 'deliverShare') AS is_signal_share
        FROM fair AS f
        INNER JOIN flowbit.workflow_jobs AS j ON j."Id" = f."Id"
        ORDER BY f."LeaseExpiresAt", f."Id"
        FOR UPDATE OF j SKIP LOCKED
        """;

    private const string ExpiredLeaseCandidatesSql =
        """
        WITH ranked AS MATERIALIZED
        (
            SELECT
                j."Id",
                j."InstanceId",
                j."WorkflowKey",
                j."LeaseExpiresAt",
                row_number() OVER
                (
                    PARTITION BY
                        (j."InstanceId" IS NULL),
                        COALESCE(j."InstanceId"::text, j."WorkflowKey")
                    ORDER BY j."LeaseExpiresAt", j."Id"
                ) AS fairness_rank
            FROM flowbit.workflow_jobs AS j
            WHERE j."QueueClass" = @queue_class
              AND j."Status" = 'running'
              AND j."LeaseExpiresAt" <= clock_timestamp()
              AND j."AttemptCount" < j."MaxAttempts"
              AND (@signal_shares_allowed
                   OR j."Kind" <> 'signalBroadcastDeliver'
                   OR j."Phase" <> 'deliverShare')
              AND
              (
                  @enforce_instance_cap = FALSE
                  OR j."InstanceId" IS NULL
                  OR NOT EXISTS
                  (
                      SELECT 1
                      FROM flowbit.workflow_jobs AS active
                      WHERE active."InstanceId" = j."InstanceId"
                        AND active."QueueClass" = 'activity'
                        AND active."Status" IN ('running', 'resultReady')
                        AND active."LeaseExpiresAt" > clock_timestamp()
                      GROUP BY active."InstanceId"
                      HAVING count(*) >= @max_per_instance
                  )
              )
        ),
        fair AS MATERIALIZED
        (
            SELECT "Id", "LeaseExpiresAt"
            FROM ranked
            WHERE fairness_rank = 1
            ORDER BY "LeaseExpiresAt", "Id"
            LIMIT @candidate_limit
        )
        SELECT
            j."Id",
            j."InstanceId",
            j."WorkflowKey",
            j."Status",
            j."AttemptCount",
            j."MaxAttempts",
            (j."Kind" = 'signalBroadcastDeliver' AND j."Phase" = 'deliverShare') AS is_signal_share
        FROM fair AS f
        INNER JOIN flowbit.workflow_jobs AS j ON j."Id" = f."Id"
        ORDER BY f."LeaseExpiresAt", f."Id"
        FOR UPDATE OF j SKIP LOCKED
        """;

    // Queued jobs (PERF-01 phase 4). Ranking every due job of a class made a round slower as its
    // backlog grew: 27 ms at 10,000 due jobs, in every round. The statement now ranks a frontier,
    // the first @frontier_limit due jobs in queue order, and ranks every due job, as before and in
    // the same statement, only when the frontier is full and holds fewer fairness keys than the
    // round asked for. The answer is the same, because the first job in queue order is also the
    // first job of its own key: walking the queue in order and keeping the first job of each new
    // key gives the keys that ranking everything gives, in the same order.
    // LeaseRoundComparisonTests compares it with the statement it replaced.
    //
    // The frontier is read one priority at a time. One ordered scan over all priorities has no
    // bound on the due time, so with 150,000 queued jobs and none due it read every index entry of
    // the class in each round. A scan of one priority ends at the first job that is not due.
    // Flowbit creates every job with priority 0, so that is one probe.
    //
    // The clock is read once for the statement: PostgreSQL never bounds an index scan with
    // clock_timestamp() itself, so with many future jobs each poll read them all (PERF-01).
    //
    // The instances at MaxPerInstance are found once for the statement (busy). A check for each
    // candidate, as the other two statements make, chose an index scan of every running activity
    // job, dead index entries included, and ran about 70 times a round: with REST calls of one
    // second the statement averaged 5.7 and 31 ms, nearly all of it in that check. The lease
    // update counts the instance's jobs again under its advisory lock.
    internal const string QueuedCandidatesSql =
        """
        WITH RECURSIVE clock AS MATERIALIZED
        (
            SELECT clock_timestamp() AS read_at
        ),
        busy AS MATERIALIZED
        (
            SELECT active."InstanceId"
            FROM flowbit.workflow_jobs AS active
            WHERE @enforce_instance_cap
              AND active."QueueClass" = 'activity'
              AND active."Status" IN ('running', 'resultReady')
              AND active."LeaseExpiresAt" > (SELECT read_at FROM clock)
              AND active."InstanceId" IS NOT NULL
            GROUP BY active."InstanceId"
            HAVING count(*) >= @max_per_instance
        ),
        priorities AS
        (
            (
                SELECT j."Priority"
                FROM flowbit.workflow_jobs AS j
                WHERE j."QueueClass" = @queue_class
                  AND j."Status" IN ('queued', 'retry')
                ORDER BY j."Priority" DESC
                LIMIT 1
            )
            UNION ALL
            SELECT
            (
                SELECT j."Priority"
                FROM flowbit.workflow_jobs AS j
                WHERE j."QueueClass" = @queue_class
                  AND j."Status" IN ('queued', 'retry')
                  AND j."Priority" < p."Priority"
                ORDER BY j."Priority" DESC
                LIMIT 1
            )
            FROM priorities AS p
            WHERE p."Priority" IS NOT NULL
        ),
        frontier AS MATERIALIZED
        (
            SELECT f."Id", f."InstanceId", f."WorkflowKey", f."Priority", f."DueAt"
            FROM priorities AS p
            CROSS JOIN LATERAL
            (
                SELECT j."Id", j."InstanceId", j."WorkflowKey", j."Priority", j."DueAt"
                FROM flowbit.workflow_jobs AS j
                WHERE j."QueueClass" = @queue_class
                  AND j."Status" IN ('queued', 'retry')
                  AND j."Priority" = p."Priority"
                  AND j."DueAt" <= (SELECT read_at FROM clock)
                  AND j."AttemptCount" < j."MaxAttempts"
                  AND (@signal_shares_allowed
                       OR j."Kind" <> 'signalBroadcastDeliver'
                       OR j."Phase" <> 'deliverShare')
                  AND (j."InstanceId" IS NULL
                       OR j."InstanceId" NOT IN (SELECT b."InstanceId" FROM busy AS b))
                ORDER BY j."DueAt", j."Id"
                LIMIT @frontier_limit
            ) AS f
            WHERE p."Priority" IS NOT NULL
            ORDER BY f."Priority" DESC, f."DueAt", f."Id"
            LIMIT @frontier_limit
        ),
        ranked AS MATERIALIZED
        (
            SELECT
                f."Id",
                f."Priority",
                f."DueAt",
                row_number() OVER
                (
                    PARTITION BY
                        (f."InstanceId" IS NULL),
                        COALESCE(f."InstanceId"::text, f."WorkflowKey")
                    ORDER BY f."Priority" DESC, f."DueAt", f."Id"
                ) AS fairness_rank
            FROM frontier AS f
        ),
        verdict AS MATERIALIZED
        (
            SELECT count(*) >= @frontier_limit
                   AND count(*) FILTER (WHERE fairness_rank = 1) < @candidate_limit AS rank_all
            FROM ranked
        ),
        all_due AS MATERIALIZED
        (
            SELECT
                j."Id",
                j."Priority",
                j."DueAt",
                row_number() OVER
                (
                    PARTITION BY
                        (j."InstanceId" IS NULL),
                        COALESCE(j."InstanceId"::text, j."WorkflowKey")
                    ORDER BY j."Priority" DESC, j."DueAt", j."Id"
                ) AS fairness_rank
            FROM flowbit.workflow_jobs AS j
            WHERE (SELECT rank_all FROM verdict)
              AND j."QueueClass" = @queue_class
              AND j."Status" IN ('queued', 'retry')
              AND j."DueAt" <= (SELECT read_at FROM clock)
              AND j."AttemptCount" < j."MaxAttempts"
              AND (@signal_shares_allowed
                   OR j."Kind" <> 'signalBroadcastDeliver'
                   OR j."Phase" <> 'deliverShare')
              AND (j."InstanceId" IS NULL
                   OR j."InstanceId" NOT IN (SELECT b."InstanceId" FROM busy AS b))
        ),
        fair AS MATERIALIZED
        (
            SELECT u."Id", u."Priority", u."DueAt"
            FROM
            (
                SELECT "Id", "Priority", "DueAt", fairness_rank
                FROM ranked
                WHERE NOT (SELECT rank_all FROM verdict)
                UNION ALL
                SELECT "Id", "Priority", "DueAt", fairness_rank
                FROM all_due
            ) AS u
            WHERE u.fairness_rank = 1
            ORDER BY u."Priority" DESC, u."DueAt", u."Id"
            LIMIT @candidate_limit
        )
        SELECT
            j."Id",
            j."InstanceId",
            j."WorkflowKey",
            j."Status",
            j."AttemptCount",
            j."MaxAttempts",
            (j."Kind" = 'signalBroadcastDeliver' AND j."Phase" = 'deliverShare') AS is_signal_share
        FROM fair AS f
        INNER JOIN flowbit.workflow_jobs AS j ON j."Id" = f."Id"
        ORDER BY f."Priority" DESC, f."DueAt", f."Id"
        FOR UPDATE OF j SKIP LOCKED
        """;

    // The frontier holds at least this many due jobs, and eight for each candidate asked for.
    private const int MinimumFrontierSize = 64;

    // The statement for queued jobs is planned without sorts it could avoid, and the round's other
    // statements as before. Its partial indexes hold only queued jobs, but keep the pages that a
    // past backlog filled: on the load-test database 38 jobs over 2,147 pages. With statistics
    // from a nearly empty queue, PostgreSQL then preferred to read every queued job of both classes
    // through IX_workflow_jobs_status_updated_id and sort them, for the probe and the frontier
    // alike, and with 30,000 due jobs the statement took 28-40 ms. Without that sort the probe and
    // the frontier read an index in their own order, and stop at the jobs they need.
    private const string QueuedCandidatesPlanSql = "SET LOCAL enable_sort = off";

    private const string QueuedCandidatesPlanRestoreSql = "SET LOCAL enable_sort TO DEFAULT";

    private const string LeaseJobSql =
        """
        UPDATE flowbit.workflow_jobs
        SET "Status" = CASE WHEN "Status" = 'resultReady' THEN 'resultReady' ELSE 'running' END,
            "AttemptCount" = CASE
                WHEN "Status" = 'resultReady' THEN "AttemptCount"
                ELSE "AttemptCount" + 1
            END,
            "WorkerId" = @worker_id,
            "LeaseToken" = @lease_token,
            "LeaseGeneration" = "LeaseGeneration" + 1,
            "LeaseExpiresAt" = clock_timestamp() + @lease_duration,
            "HeartbeatAt" = clock_timestamp(),
            "StartedAt" = COALESCE("StartedAt", clock_timestamp()),
            "UpdatedAt" = clock_timestamp()
        WHERE "Id" = @job_id
          AND (
                ("Status" IN ('queued', 'retry') AND "AttemptCount" < "MaxAttempts")
             OR ("Status" = 'running' AND "LeaseExpiresAt" <= clock_timestamp()
                 AND "AttemptCount" < "MaxAttempts")
             OR ("Status" = 'resultReady' AND "LeaseExpiresAt" <= clock_timestamp())
          )
        """;

    // An activity job with an instance is leased only while its instance runs fewer activity jobs
    // than the Worker allows. The round holds the instance's advisory lock, so replicas count one
    // after another.
    private const string LeaseJobInstanceCapSql =
        """

          AND
          (
              SELECT count(*)
              FROM flowbit.workflow_jobs AS active
              WHERE active."InstanceId" = @instance_id
                AND active."QueueClass" = 'activity'
                AND active."Status" IN ('running', 'resultReady')
                AND active."LeaseExpiresAt" > clock_timestamp()
          ) < @max_per_instance
        """;

    private const string LeaseJobReturningSql =
        """

        RETURNING "Id", "LeaseGeneration", "AttemptCount"
        """;

    // The three attempt statements act only for a job this round's lease update took: they name
    // the round's new lease token.
    private const string ExpireLostAttemptSql =
        """
        UPDATE flowbit.workflow_job_attempts AS a
        SET "Status" = 'leaseLost',
            "FinishedAt" = clock_timestamp(),
            "FailureCode" = 'leaseExpired',
            "FailureDescription" = 'Worker lease expired before the attempt finalized.'
        FROM flowbit.workflow_jobs AS j
        WHERE j."Id" = @job_id
          AND j."LeaseToken" = @lease_token
          AND a."JobId" = j."Id"
          AND a."AttemptNumber" = @attempt_number
          AND a."Status" IN ('running', 'resultReady')
        """;

    private const string InsertAttemptSql =
        """
        INSERT INTO flowbit.workflow_job_attempts
            ("JobId", "AttemptNumber", "Status", "WorkerId", "LeaseGeneration", "StartedAt")
        SELECT j."Id",
               j."AttemptCount",
               CASE WHEN j."Status" = 'resultReady' THEN 'resultReady' ELSE 'running' END,
               j."WorkerId",
               j."LeaseGeneration",
               clock_timestamp()
        FROM flowbit.workflow_jobs AS j
        WHERE j."Id" = @job_id
          AND j."LeaseToken" = @lease_token
        """;

    private const string RecoverResultAttemptSql =
        """
        UPDATE flowbit.workflow_job_attempts AS a
        SET "Status" = 'resultReady',
            "WorkerId" = j."WorkerId",
            "LeaseGeneration" = j."LeaseGeneration"
        FROM flowbit.workflow_jobs AS j
        WHERE j."Id" = @job_id
          AND j."LeaseToken" = @lease_token
          AND a."JobId" = j."Id"
          AND a."AttemptNumber" = j."AttemptCount"
        """;

    /// <summary>
    /// A round's first batch: the exhausted leases, when asked for, and the candidates of each class
    /// that has a free slot, each list in the order recovered results, expired leases, queued jobs.
    /// Every statement locks what it returns.
    /// </summary>
    private static async Task<LeaseCandidates> ReadLeaseCandidatesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        WorkflowJobLeaseRequest request,
        int activityLimit,
        int activityFirst,
        bool includeExhaustedLeases,
        CancellationToken cancellationToken)
    {
        await using var batch = new NpgsqlBatch(connection, transaction);
        if (includeExhaustedLeases)
        {
            var exhausted = new NpgsqlBatchCommand(ExhaustedLeasesSql);
            exhausted.Parameters.AddWithValue("limit", Math.Max(1, request.MaxCount));
            batch.BatchCommands.Add(exhausted);
        }

        // A class is asked for the slots it may fill plus the keys the other class may take first.
        // Without activity jobs first this is what the round asked of control jobs before, and at
        // least what it asked of activity jobs, whose limit grew by the control jobs already leased.
        // Activity jobs also allow for the keys their first pass looked at and left out, which a
        // share allowance can do. A statement's first rows do not change with its limit, so asking
        // for more never changes which jobs are chosen, only how many rows are locked.
        AddCandidateCommands(batch, request, WorkflowJobClasses.Control, request.MaxCount + activityFirst);
        if (activityLimit > 0)
        {
            AddCandidateCommands(
                batch,
                request,
                WorkflowJobClasses.Activity,
                activityLimit + request.MaxCount + activityFirst);
        }

        var exhaustedLeaseIds = new List<long>();
        var control = new List<Candidate>();
        var activity = new List<Candidate>();
        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        if (includeExhaustedLeases)
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                exhaustedLeaseIds.Add(reader.GetInt64(0));
            }

            await reader.NextResultAsync(cancellationToken);
        }

        await ReadCandidatesAsync(reader, control, cancellationToken);
        if (activityLimit > 0)
        {
            await reader.NextResultAsync(cancellationToken);
            await ReadCandidatesAsync(reader, activity, cancellationToken);
        }

        return new LeaseCandidates(exhaustedLeaseIds, control, activity);
    }

    private static void AddCandidateCommands(
        NpgsqlBatch batch,
        WorkflowJobLeaseRequest request,
        string queueClass,
        int candidateLimit)
    {
        string[] statements = [ResultReadyCandidatesSql, ExpiredLeaseCandidatesSql, QueuedCandidatesSql];
        for (var statement = 0; statement < statements.Length; statement++)
        {
            if (statement == 2)
            {
                batch.BatchCommands.Add(new NpgsqlBatchCommand(QueuedCandidatesPlanSql));
            }

            var command = new NpgsqlBatchCommand(statements[statement]);
            command.Parameters.AddWithValue("queue_class", queueClass);
            command.Parameters.AddWithValue("candidate_limit", candidateLimit);
            command.Parameters.AddWithValue(
                "enforce_instance_cap",
                queueClass == WorkflowJobClasses.Activity);
            command.Parameters.AddWithValue("max_per_instance", request.MaxPerInstance);
            command.Parameters.AddWithValue("signal_shares_allowed", request.MaxSignalShareCount > 0);
            if (statement == 2)
            {
                command.Parameters.AddWithValue(
                    "frontier_limit",
                    (int)Math.Min(int.MaxValue, Math.Max(MinimumFrontierSize, 8L * candidateLimit)));
            }

            batch.BatchCommands.Add(command);
            if (statement == 2)
            {
                batch.BatchCommands.Add(new NpgsqlBatchCommand(QueuedCandidatesPlanRestoreSql));
            }
        }
    }

    /// <summary>
    /// Reads the three result sets of one class's candidate statements, in their order. The reader
    /// steps over the two settings around the statement for queued jobs, which return no rows.
    /// </summary>
    private static async Task ReadCandidatesAsync(
        NpgsqlDataReader reader,
        List<Candidate> candidates,
        CancellationToken cancellationToken)
    {
        for (var statement = 0; statement < 3; statement++)
        {
            if (statement > 0)
            {
                await reader.NextResultAsync(cancellationToken);
            }

            while (await reader.ReadAsync(cancellationToken))
            {
                candidates.Add(new Candidate(
                    reader.GetInt64(0),
                    reader.IsDBNull(1) ? null : reader.GetInt64(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetInt32(4),
                    reader.GetInt32(5),
                    reader.GetBoolean(6)));
            }
        }
    }

    /// <summary>
    /// Chooses the jobs a round leases, in lease order: while the Worker runs fewer activity jobs
    /// than it guarantees, up to <paramref name="activityFirst"/> activity jobs; then control jobs;
    /// then activity jobs for the slots that are left. One job for each fairness key over both
    /// classes, and share jobs inside their allowance. A candidate that the allowance leaves out is
    /// not replaced in this round; the next round fills its slot.
    /// </summary>
    private static List<ChosenCandidate> ChooseLeaseCandidates(
        WorkflowJobLeaseRequest request,
        LeaseCandidates candidates,
        int activityLimit,
        int activityFirst)
    {
        var chosen = new List<ChosenCandidate>(request.MaxCount);
        var chosenKeys = new HashSet<string>(StringComparer.Ordinal);
        var consideredFirst = new HashSet<string>(StringComparer.Ordinal);
        var signalShares = 0;
        var activityChosen = 0;

        void Choose(List<Candidate> list, string queueClass, int limit, bool first)
        {
            if (limit <= 0)
            {
                return;
            }

            // The activity jobs taken first were looked at once: one that the share allowance left
            // out is not looked at again in this round.
            var distinct = list
                .Where(candidate => !chosenKeys.Contains(candidate.FairnessKey)
                                    && (queueClass != WorkflowJobClasses.Activity
                                        || !consideredFirst.Contains(candidate.FairnessKey)))
                .GroupBy(candidate => candidate.FairnessKey, StringComparer.Ordinal)
                .Select(group => group.First())
                .Take(limit)
                .ToList();
            foreach (var candidate in distinct)
            {
                if (first)
                {
                    consideredFirst.Add(candidate.FairnessKey);
                }

                // The allowance counts only the share jobs of split broadcasts; every other job,
                // a small broadcast's delivery job included, is leased as before.
                if (candidate.IsSignalShare && signalShares >= request.MaxSignalShareCount)
                {
                    continue;
                }

                chosen.Add(new ChosenCandidate(candidate, queueClass, Guid.NewGuid()));
                chosenKeys.Add(candidate.FairnessKey);
                if (candidate.IsSignalShare)
                {
                    signalShares++;
                }

                if (queueClass == WorkflowJobClasses.Activity)
                {
                    activityChosen++;
                }
            }
        }

        Choose(candidates.Activity, WorkflowJobClasses.Activity, activityFirst, first: true);
        Choose(candidates.Control, WorkflowJobClasses.Control, request.MaxCount - chosen.Count, first: false);
        Choose(
            candidates.Activity,
            WorkflowJobClasses.Activity,
            Math.Min(request.MaxCount - chosen.Count, activityLimit - activityChosen),
            first: false);
        return chosen;
    }

    /// <summary>
    /// A round's second batch: the advisory locks of the chosen activity jobs' instances in
    /// ascending id, then each job's lease update and attempt row. Returns the jobs that the
    /// updates took, in lease order.
    /// </summary>
    private static async Task<List<LeasedIdentity>> LeaseChosenAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        WorkflowJobLeaseRequest request,
        List<ChosenCandidate> chosen,
        CancellationToken cancellationToken)
    {
        var selected = new List<LeasedIdentity>(chosen.Count);
        if (chosen.Count == 0)
        {
            return selected;
        }

        var instanceIds = chosen
            .Where(item => item.QueueClass == WorkflowJobClasses.Activity && item.Candidate.InstanceId is not null)
            .Select(item => item.Candidate.InstanceId!.Value)
            .Distinct()
            .Order()
            .ToArray();

        await using var batch = new NpgsqlBatch(connection, transaction);
        foreach (var instanceId in instanceIds)
        {
            var advisory = new NpgsqlBatchCommand("SELECT pg_advisory_xact_lock(@instance_id)");
            advisory.Parameters.AddWithValue("instance_id", instanceId);
            batch.BatchCommands.Add(advisory);
        }

        foreach (var item in chosen)
        {
            var candidate = item.Candidate;
            var capped = item.QueueClass == WorkflowJobClasses.Activity && candidate.InstanceId is not null;
            var lease = new NpgsqlBatchCommand(
                capped
                    ? LeaseJobSql + LeaseJobInstanceCapSql + LeaseJobReturningSql
                    : LeaseJobSql + LeaseJobReturningSql);
            lease.Parameters.AddWithValue("worker_id", request.WorkerId);
            lease.Parameters.AddWithValue("lease_token", item.LeaseToken);
            lease.Parameters.AddWithValue("lease_duration", request.LeaseDuration);
            lease.Parameters.AddWithValue("job_id", candidate.JobId);
            if (capped)
            {
                lease.Parameters.AddWithValue("instance_id", candidate.InstanceId!.Value);
                lease.Parameters.AddWithValue("max_per_instance", request.MaxPerInstance);
            }

            batch.BatchCommands.Add(lease);

            if (candidate.Status == WorkflowJobStatuses.Running)
            {
                var expire = new NpgsqlBatchCommand(ExpireLostAttemptSql);
                expire.Parameters.AddWithValue("job_id", candidate.JobId);
                expire.Parameters.AddWithValue("lease_token", item.LeaseToken);
                expire.Parameters.AddWithValue("attempt_number", candidate.AttemptCount);
                batch.BatchCommands.Add(expire);
            }

            var attempt = new NpgsqlBatchCommand(
                candidate.Status == WorkflowJobStatuses.ResultReady
                    ? RecoverResultAttemptSql
                    : InsertAttemptSql);
            attempt.Parameters.AddWithValue("job_id", candidate.JobId);
            attempt.Parameters.AddWithValue("lease_token", item.LeaseToken);
            batch.BatchCommands.Add(attempt);
        }

        // Only the lease updates return three columns: the job, its new generation, and its attempt
        // number. A lease update that did not take its job returns no row. The rows are matched by
        // job id, so the result does not depend on which statements the reader steps over.
        var taken = new Dictionary<long, (long Generation, int Attempt)>(chosen.Count);
        await using (var reader = await batch.ExecuteReaderAsync(cancellationToken))
        {
            do
            {
                if (reader.FieldCount != 3)
                {
                    continue;
                }

                while (await reader.ReadAsync(cancellationToken))
                {
                    taken[reader.GetInt64(0)] = (reader.GetInt64(1), reader.GetInt32(2));
                }
            }
            while (await reader.NextResultAsync(cancellationToken));
        }

        foreach (var item in chosen)
        {
            if (taken.TryGetValue(item.Candidate.JobId, out var lease))
            {
                selected.Add(new LeasedIdentity(
                    item.Candidate.JobId,
                    item.LeaseToken,
                    lease.Generation,
                    lease.Attempt));
            }
        }

        return selected;
    }

    private async Task<WorkflowJobEntity?> FindFencedTrackedAsync(
        WorkflowJobFence fence,
        string status,
        CancellationToken cancellationToken) =>
        await FindFencedTrackedAsync(fence, [status], cancellationToken);

    private async Task<WorkflowJobEntity?> FindFencedTrackedAsync(
        WorkflowJobFence fence,
        IReadOnlyCollection<string> statuses,
        CancellationToken cancellationToken)
    {
        var job = await dbContext.WorkflowJobs
            .FromSqlInterpolated(
                $"""
                SELECT *
                FROM flowbit.workflow_jobs
                WHERE "Id" = {fence.JobId}
                  AND "WorkerId" = {fence.WorkerId}
                  AND "LeaseToken" = {fence.LeaseToken}
                  AND "LeaseGeneration" = {fence.LeaseGeneration}
                  AND "LeaseExpiresAt" > clock_timestamp()
                FOR UPDATE
                """)
            .SingleOrDefaultAsync(cancellationToken);
        return job is not null && statuses.Contains(job.Status) ? job : null;
    }

    // Saves a change of a leased job's state in the transaction that locked the job's row
    // (FindFencedTrackedAsync), without EF's automatic savepoint. Inside a savepoint the update
    // runs under a subtransaction id, so the row version it replaces gets a multixact as its
    // xmax: the lock and the update belong to different transaction ids. PostgreSQL never marks
    // the index entry of such a version dead during a scan, so the round's statements for expired
    // leases, and its busy set, read the entry of every job that left 'running' again and again
    // until workflow_jobs is vacuumed (PERF-01 phase 4). Every caller lets a failed save end its
    // transaction, so the savepoint protected nothing here. A save that catches an error and goes
    // on in the same transaction, as the enqueue's does, needs its savepoint and keeps it.
    private async Task SaveInLockingTransactionAsync(CancellationToken cancellationToken)
    {
        var database = dbContext.Database;
        var savepoints = database.AutoSavepointsEnabled;
        database.AutoSavepointsEnabled = false;
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            database.AutoSavepointsEnabled = savepoints;
        }
    }

    private Task<WorkflowJobAttemptEntity?> GetCurrentAttemptAsync(
        WorkflowJobEntity job,
        CancellationToken cancellationToken) =>
        dbContext.WorkflowJobAttempts.SingleOrDefaultAsync(
            attempt =>
                attempt.JobId == job.Id
                && attempt.AttemptNumber == job.AttemptCount
                && attempt.LeaseGeneration == job.LeaseGeneration,
            cancellationToken);

    private async Task<int> CancelAsync(
        IQueryable<WorkflowJobEntity> source,
        string reason,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var boundedReason = Truncate(reason, FailureDescriptionLimit);
        var ownsTransaction = dbContext.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        // Fence the complete affected job set in one database update. Any
        // concurrent finalizer then fails its status/generation fence before it
        // can write workflow state; no job ids are enumerated in application
        // memory, so cancellation cost is bounded by set-based statements.
        var affected = await source
            .Where(job =>
                job.Status == WorkflowJobStatuses.Queued
                || job.Status == WorkflowJobStatuses.Retry
                || job.Status == WorkflowJobStatuses.Running
                || job.Status == WorkflowJobStatuses.ResultReady
                || job.Status == WorkflowJobStatuses.Incident)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(job => job.Status, WorkflowJobStatuses.Cancelled)
                .SetProperty(job => job.CompletedAt, now)
                .SetProperty(job => job.UpdatedAt, now)
                .SetProperty(job => job.LastFailureCode, "cancelled")
                .SetProperty(job => job.LastFailureDescription, boundedReason)
                .SetProperty(job => job.WorkerId, (string?)null)
                .SetProperty(job => job.LeaseToken, (Guid?)null)
                .SetProperty(job => job.LeaseExpiresAt, (DateTimeOffset?)null)
                .SetProperty(job => job.HeartbeatAt, (DateTimeOffset?)null),
                cancellationToken);
        if (affected == 0)
        {
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            return 0;
        }

        var scopedJobIds = source.Select(job => job.Id);
        await dbContext.WorkflowJobAttempts
            .Where(attempt =>
                scopedJobIds.Contains(attempt.JobId)
                && (attempt.Status == WorkflowJobAttemptStatuses.Running
                    || attempt.Status == WorkflowJobAttemptStatuses.ResultReady))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(attempt => attempt.Status, WorkflowJobAttemptStatuses.Cancelled)
                .SetProperty(attempt => attempt.FinishedAt, now)
                .SetProperty(attempt => attempt.FailureCode, "cancelled")
                .SetProperty(attempt => attempt.FailureDescription, boundedReason),
                cancellationToken);
        await dbContext.WorkflowIncidents
            .Where(incident =>
                incident.JobId != null
                && scopedJobIds.Contains(incident.JobId.Value)
                && incident.Status == WorkflowIncidentStatuses.Open)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(incident => incident.Status, WorkflowIncidentStatuses.Resolved)
                .SetProperty(incident => incident.ResolvedAt, now)
                .SetProperty(incident => incident.ResolvedBy, "system:cancellation")
                .SetProperty(incident => incident.UpdatedAt, now),
                cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
        return affected;
    }

    private static void ClearLease(WorkflowJobEntity job)
    {
        job.WorkerId = null;
        job.LeaseToken = null;
        job.LeaseExpiresAt = null;
        job.HeartbeatAt = null;
    }

    private static WorkflowJobEntity CreateEntity(
        WorkflowJobCreateRecord create,
        DateTimeOffset now) =>
        new()
        {
            InstanceId = create.InstanceId,
            WorkflowDefinitionId = create.WorkflowDefinitionId,
            WorkflowKey = create.WorkflowKey,
            TokenId = create.TokenId,
            MultiInstanceExecutionId = create.MultiInstanceExecutionId,
            AutomaticMultiInstanceItemId = create.AutomaticMultiInstanceItemId,
            MultiInstanceControlGeneration = create.MultiInstanceControlGeneration,
            UserTaskId = create.UserTaskId,
            TimerSubscriptionId = create.TimerSubscriptionId,
            ConditionalBoundarySubscriptionId = create.ConditionalBoundarySubscriptionId,
            ConditionalBoundaryOccurrence = create.ConditionalBoundaryOccurrence,
            CallInvocationId = create.CallInvocationId,
            ActivationId = create.ActivationId,
            AutomaticActivationCount = create.AutomaticActivationCount,
            NodeId = create.NodeId,
            NodeName = create.NodeName,
            NodeType = create.NodeType,
            Kind = create.Kind,
            QueueClass = create.QueueClass,
            Phase = create.Phase,
            Status = WorkflowJobStatuses.Queued,
            Priority = create.Priority,
            MaxAttempts = create.MaxAttempts,
            FailureHandling = create.FailureHandling,
            RetryDelays = create.RetryDelays.ToArray(),
            DueAt = create.DueAt,
            ScheduledOccurrenceAt = create.ScheduledOccurrenceAt,
            PayloadJson = CloneDocument(create.Payload),
            SnapshotId = create.SnapshotId,
            CreatedAt = now,
            UpdatedAt = now
        };

    private static WorkflowJobRecord MapJob(WorkflowJobEntity entity) =>
        new(
            entity.Id,
            entity.InstanceId,
            entity.WorkflowDefinitionId,
            entity.WorkflowKey,
            entity.TokenId,
            entity.MultiInstanceExecutionId,
            entity.UserTaskId,
            entity.TimerSubscriptionId,
            entity.ActivationId,
            entity.NodeId,
            entity.NodeName,
            entity.NodeType,
            entity.Kind,
            entity.QueueClass,
            entity.Phase,
            entity.Status,
            entity.Priority,
            entity.AttemptCount,
            entity.MaxAttempts,
            entity.FailureHandling,
            entity.RetryDelays,
            entity.DueAt,
            entity.ScheduledOccurrenceAt,
            CloneElement(entity.PayloadJson),
            entity.SnapshotId,
            entity.WorkerId,
            entity.LeaseToken,
            entity.LeaseGeneration,
            entity.LeaseExpiresAt,
            entity.HeartbeatAt,
            CloneElement(entity.ResultJson),
            CloneElement(entity.ErrorJson),
            entity.LastFailureCode,
            entity.LastFailureDescription,
            entity.ResultReadyAt,
            entity.Incidents.SingleOrDefault(incident =>
                incident.Status == WorkflowIncidentStatuses.Open)?.Id,
            entity.CreatedAt,
            entity.UpdatedAt,
            entity.StartedAt,
            entity.CompletedAt,
            entity.AutomaticActivationCount,
            entity.ConditionalBoundarySubscriptionId,
            entity.ConditionalBoundaryOccurrence,
            entity.CallInvocationId,
            entity.AutomaticMultiInstanceItemId,
            entity.MultiInstanceControlGeneration,
            entity.PublicationFenceRefreshRequested);

    private static WorkflowJobSnapshotRecord MapSnapshot(WorkflowJobSnapshotEntity entity) =>
        new(
            entity.Id,
            entity.Kind,
            CloneElement(entity.InvocationJson),
            ToDictionary(entity.VariablesJson),
            ToLongDictionary(entity.OutputVariableVersionsJson),
            CloneElement(entity.FlowInfoJson),
            entity.EvaluationTime,
            entity.SizeBytes,
            entity.CreatedAt,
            entity.SharedVariableRevisionsJson is null
                ? null
                : ToLongDictionary(entity.SharedVariableRevisionsJson),
            entity.SharedOutputValueVersionsJson is null
                ? null
                : ToLongDictionary(entity.SharedOutputValueVersionsJson));

    private static WorkflowJobAttemptRecord MapAttempt(WorkflowJobAttemptEntity entity) =>
        new(
            entity.Id,
            entity.JobId,
            entity.AttemptNumber,
            entity.Status,
            entity.WorkerId,
            entity.LeaseGeneration,
            entity.StartedAt,
            entity.FinishedAt,
            entity.FailureCode,
            entity.FailureDescription);

    private static WorkflowIncidentRecord MapIncident(WorkflowIncidentEntity entity) =>
        new(
            entity.Id,
            entity.OriginalJobId,
            entity.InstanceId,
            entity.WorkflowDefinitionId,
            entity.WorkflowKey,
            entity.NodeId,
            entity.NodeName,
            entity.Type,
            entity.Status,
            entity.Summary,
            entity.Details,
            entity.ResolvedBy,
            entity.CreatedAt,
            entity.UpdatedAt,
            entity.ResolvedAt);

    private static JsonDocument? CloneDocument(JsonElement? element) =>
        element is null ? null : JsonDocument.Parse(element.Value.GetRawText());

    private static JsonDocument? CloneDocument(JsonDocument? document) =>
        document is null ? null : JsonDocument.Parse(document.RootElement.GetRawText());

    private static JsonElement? CloneElement(JsonDocument? document) =>
        document?.RootElement.Clone();

    private static JsonDocument ToDocument<T>(T value) =>
        JsonDocument.Parse(JsonSerializer.Serialize(value));

    private static IReadOnlyDictionary<string, JsonElement> ToDictionary(JsonDocument document) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            document.RootElement.GetRawText())?
            .ToDictionary(pair => pair.Key, pair => pair.Value.Clone(), StringComparer.OrdinalIgnoreCase)
        ?? new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyDictionary<string, long> ToLongDictionary(JsonDocument document) =>
        JsonSerializer.Deserialize<Dictionary<string, long>>(
            document.RootElement.GetRawText())?
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase)
        ?? new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

    private static int Utf8Size(JsonDocument? document) =>
        document is null ? 0 : Encoding.UTF8.GetByteCount(document.RootElement.GetRawText());

    private static string? Truncate(string? value, int maxLength) =>
        string.IsNullOrEmpty(value)
            ? value
            : UnicodeText.Limit(value, maxLength);

    private sealed record Candidate(
        long JobId,
        long? InstanceId,
        string WorkflowKey,
        string Status,
        int AttemptCount,
        int MaxAttempts,
        bool IsSignalShare)
    {
        public string FairnessKey => InstanceId is long instanceId
            ? $"instance:{instanceId}"
            : $"workflow:{WorkflowKey}";
    }

    private sealed record LeasedIdentity(
        long JobId,
        Guid LeaseToken,
        long LeaseGeneration,
        int AttemptNumber);

    /// <summary>What a round's first batch read; each class's list is in the order a round leases from.</summary>
    private sealed record LeaseCandidates(
        List<long> ExhaustedLeaseIds,
        List<Candidate> Control,
        List<Candidate> Activity);

    /// <summary>A candidate a round chose, with the lease token the round gives it.</summary>
    private sealed record ChosenCandidate(Candidate Candidate, string QueueClass, Guid LeaseToken);
}

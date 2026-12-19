using Flowbit.Service.Models;
using Npgsql;

namespace Flowbit.Tests;

/// <summary>
/// The Worker's lease round as it was before PERF-01 phase 4: its statements and its choice,
/// copied from <c>WorkflowJobRepository</c> at commit 44cdcab. <see cref="LeaseRoundComparisonTests"/>
/// runs it beside the round that replaced it and expects the same jobs in the same order. It is a
/// reference, not product code: retire it with the next change of a lease rule, do not maintain it.
/// </summary>
internal static class ReferenceLeaseRound
{
    /// <summary>
    /// One round inside the caller's transaction, which the caller rolls back. Returns the leased
    /// job ids in lease order. The check for exhausted leases is left out: it leases nothing.
    /// </summary>
    public static async Task<IReadOnlyList<long>> LeaseAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        WorkflowJobLeaseRequest request,
        CancellationToken cancellationToken)
    {
        if (request.MaxCount <= 0)
        {
            return [];
        }

        var selected = new List<LeasedIdentity>(request.MaxCount);
        var selectedFairnessKeys = new HashSet<string>(StringComparer.Ordinal);
        await SelectAndLeaseClassAsync(
            connection,
            transaction,
            request,
            WorkflowJobClasses.Control,
            request.MaxCount,
            selected,
            selectedFairnessKeys,
            cancellationToken);

        var remaining = request.MaxCount - selected.Count;
        if (remaining > 0 && request.MaxActivityCount > 0)
        {
            await SelectAndLeaseClassAsync(
                connection,
                transaction,
                request,
                WorkflowJobClasses.Activity,
                Math.Min(remaining, request.MaxActivityCount),
                selected,
                selectedFairnessKeys,
                cancellationToken);
        }

        return selected.Select(item => item.JobId).ToArray();
    }

    private static async Task SelectAndLeaseClassAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        WorkflowJobLeaseRequest request,
        string queueClass,
        int limit,
        List<LeasedIdentity> selected,
        HashSet<string> selectedFairnessKeys,
        CancellationToken cancellationToken)
    {
        if (limit <= 0)
        {
            return;
        }

        // Keep available work and expired leases in separate statements so each
        // query can use its small partial index. Result-ready recovery is first
        // because it never repeats the external invocation. Fairness is ranked
        // before the candidate limit: limiting an ordered frontier first lets a
        // single busy instance hide every other runnable instance indefinitely.
        var candidates = new List<Candidate>(limit * 3);
        string[] acquisitionQueries =
        [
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
            """,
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
            """,
            """
            WITH ranked AS MATERIALIZED
            (
                SELECT
                    j."Id",
                    j."InstanceId",
                    j."WorkflowKey",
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
                WHERE j."QueueClass" = @queue_class
                  AND j."Status" IN ('queued', 'retry')
                  -- The clock is read once for the statement: PostgreSQL never bounds an index
                  -- scan with clock_timestamp() itself, so with many future jobs each poll read
                  -- them all (PERF-01).
                  AND j."DueAt" <= (SELECT clock_timestamp())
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
                SELECT "Id", "Priority", "DueAt"
                FROM ranked
                WHERE fairness_rank = 1
                ORDER BY "Priority" DESC, "DueAt", "Id"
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
            """
        ];
        foreach (var sql in acquisitionQueries)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("queue_class", queueClass);
            // Each query may surface one row for a fairness key already selected
            // by an earlier status class. Oversample only by that bounded set.
            command.Parameters.AddWithValue(
                "candidate_limit",
                limit + selectedFairnessKeys.Count);
            command.Parameters.AddWithValue(
                "enforce_instance_cap",
                queueClass == WorkflowJobClasses.Activity);
            command.Parameters.AddWithValue("max_per_instance", request.MaxPerInstance);
            // EVENT-04G: a Worker with no share slot left leaves the share jobs of split
            // signal broadcasts out before the ranking, so a family's other jobs are not
            // held behind a share job it would skip.
            command.Parameters.AddWithValue("signal_shares_allowed", request.MaxSignalShareCount > 0);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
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

        var distinctCandidates = candidates
            .Where(candidate => !selectedFairnessKeys.Contains(candidate.FairnessKey))
            .GroupBy(candidate => candidate.FairnessKey, StringComparer.Ordinal)
            .Select(group => group.First())
            .Take(limit)
            .ToList();
        var instanceIds = queueClass == WorkflowJobClasses.Activity
            ? distinctCandidates
            .Where(candidate => candidate.InstanceId is not null)
            .Select(candidate => candidate.InstanceId!.Value)
            .Distinct()
            .Order()
            .ToArray()
            : [];

        foreach (var instanceId in instanceIds)
        {
            await using var advisory = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(@instance_id)",
                connection,
                transaction);
            advisory.Parameters.AddWithValue("instance_id", instanceId);
            await advisory.ExecuteNonQueryAsync(cancellationToken);
        }

        var signalShares = 0;
        foreach (var candidate in distinctCandidates)
        {
            // The allowance counts only the share jobs of split broadcasts; every other job,
            // a small broadcast's delivery job included, is leased as before.
            if (candidate.IsSignalShare && signalShares >= request.MaxSignalShareCount)
            {
                continue;
            }

            if (queueClass == WorkflowJobClasses.Activity
                && candidate.InstanceId is not null)
            {
                await using var countCommand = new NpgsqlCommand(
                    """
                    SELECT count(*)
                    FROM flowbit.workflow_jobs
                    WHERE "InstanceId" = @instance_id
                      AND "QueueClass" = 'activity'
                      AND "Status" IN ('running', 'resultReady')
                      AND "LeaseExpiresAt" > clock_timestamp()
                    """,
                    connection,
                    transaction);
                countCommand.Parameters.AddWithValue("instance_id", candidate.InstanceId.Value);
                var active = Convert.ToInt32(
                    await countCommand.ExecuteScalarAsync(cancellationToken),
                    System.Globalization.CultureInfo.InvariantCulture);
                if (active >= request.MaxPerInstance)
                {
                    continue;
                }
            }

            if (candidate.Status == WorkflowJobStatuses.Running)
            {
                await using var expire = new NpgsqlCommand(
                    """
                    UPDATE flowbit.workflow_job_attempts
                    SET "Status" = 'leaseLost',
                        "FinishedAt" = clock_timestamp(),
                        "FailureCode" = 'leaseExpired',
                        "FailureDescription" = 'Worker lease expired before the attempt finalized.'
                    WHERE "JobId" = @job_id
                      AND "AttemptNumber" = @attempt_number
                      AND "Status" IN ('running', 'resultReady')
                    """,
                    connection,
                    transaction);
                expire.Parameters.AddWithValue("job_id", candidate.JobId);
                expire.Parameters.AddWithValue("attempt_number", candidate.AttemptCount);
                await expire.ExecuteNonQueryAsync(cancellationToken);
            }

            var leaseToken = Guid.NewGuid();
            var lease = await LeaseOneAsync(
                connection,
                transaction,
                candidate,
                request,
                leaseToken,
                cancellationToken);
            if (lease is null)
            {
                continue;
            }

            selected.Add(new LeasedIdentity(
                candidate.JobId,
                leaseToken,
                lease.LeaseGeneration,
                lease.AttemptNumber));
            selectedFairnessKeys.Add(candidate.FairnessKey);
            if (candidate.IsSignalShare)
            {
                signalShares++;
            }
            if (selected.Count >= request.MaxCount)
            {
                break;
            }
        }
    }

    private static async Task<LeaseOutcome?> LeaseOneAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Candidate candidate,
        WorkflowJobLeaseRequest request,
        Guid leaseToken,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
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
            RETURNING "LeaseGeneration", "Status", "AttemptCount"
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("worker_id", request.WorkerId);
        command.Parameters.AddWithValue("lease_token", leaseToken);
        command.Parameters.AddWithValue("lease_duration", request.LeaseDuration);
        command.Parameters.AddWithValue("job_id", candidate.JobId);

        long generation;
        string status;
        int attemptNumber;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }
            generation = reader.GetInt64(0);
            status = reader.GetString(1);
            attemptNumber = reader.GetInt32(2);
        }

        var isResultRecovery = candidate.Status == WorkflowJobStatuses.ResultReady;
        await using var attempt = new NpgsqlCommand(
            isResultRecovery
                ? """
                  UPDATE flowbit.workflow_job_attempts
                  SET "Status" = 'resultReady',
                      "WorkerId" = @worker_id,
                      "LeaseGeneration" = @lease_generation
                  WHERE "JobId" = @job_id
                    AND "AttemptNumber" = @attempt_number
                  """
                : """
                  INSERT INTO flowbit.workflow_job_attempts
                      ("JobId", "AttemptNumber", "Status", "WorkerId", "LeaseGeneration", "StartedAt")
                  VALUES
                      (@job_id, @attempt_number, @status, @worker_id, @lease_generation, clock_timestamp())
                  """,
            connection,
            transaction);
        attempt.Parameters.AddWithValue("job_id", candidate.JobId);
        attempt.Parameters.AddWithValue("attempt_number", attemptNumber);
        attempt.Parameters.AddWithValue(
            "status",
            status == WorkflowJobStatuses.ResultReady
                ? WorkflowJobAttemptStatuses.ResultReady
                : WorkflowJobAttemptStatuses.Running);
        attempt.Parameters.AddWithValue("worker_id", request.WorkerId);
        attempt.Parameters.AddWithValue("lease_generation", generation);
        await attempt.ExecuteNonQueryAsync(cancellationToken);
        return new LeaseOutcome(generation, attemptNumber);
    }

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

    private sealed record LeaseOutcome(long LeaseGeneration, int AttemptNumber);
}

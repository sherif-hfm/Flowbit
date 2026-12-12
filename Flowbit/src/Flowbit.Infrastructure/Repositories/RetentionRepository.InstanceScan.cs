using Flowbit.Shared.Dtos;
using Npgsql;
using NpgsqlTypes;

namespace Flowbit.Infrastructure.Repositories;

/// <summary>
/// The scan of the six instance history tables (PERF-01 phase 3). Each table keeps a position: the
/// finish time and id of the last finished instance it has dealt with. A batch reads the next
/// finished instances in finish order through <c>IX_workflow_instances_FinishedAt_Id</c>, up to
/// <see cref="ScanInstancesPerBatchRow"/> times the batch size of them, then up to the batch size
/// of their rows, locks only the instances that own a row to delete, deletes, sets the pruned
/// markers, and moves the position, all in one transaction.
/// </summary>
/// <remarks>
/// No instance is missed: a finish time is the time of the terminal transition and a cutoff is at
/// least a day old, so an instance that finishes now lies after every cutoff, and a position never
/// lies after a cutoff. A reactivated instance gets a later finish time when it finishes again.
/// Two kinds of instance lie behind a position and still need a visit; both go to the revisit queue
/// (<c>retention_revisits</c>), which each run's first batches of a table take first:
/// <list type="bullet">
/// <item>an instance that was locked when the scan reached it;</item>
/// <item>an instance whose row was released by a deletion in another category: a variable row or a
/// shared revision that pinned a node visit, or a variable row that pinned an update audit.</item>
/// </list>
/// A new protection that can end later must queue a revisit in the same way.
/// </remarks>
public sealed partial class RetentionRepository
{
    /// <summary>How many instances a batch may pass for each row it may read.</summary>
    private const int ScanInstancesPerBatchRow = 20;

    private const string TerminalStatuses = "'completed','cancelled','faulted'";

    private async Task<BatchResult> ProcessInstanceTableAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, TableSpec spec, CategoryDocument category, Coordinator state, int batchSize,
        DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = category.Cutoff!.Value;
        if (!category.Revisits.TryGetValue(spec.Name, out var revisit))
            category.Revisits[spec.Name] = revisit = new RevisitCursor();

        // The queue first: instances behind the position that still need a visit.
        if (!revisit.Done)
        {
            var queued = await ReadRevisitCandidatesAsync(connection, transaction, spec, revisit, cutoff, batchSize, ct);
            if (queued.Count > 0)
            {
                var outcome = await ProcessCandidatesAsync(connection, transaction, spec, state, queued, batchSize,
                    cutoff, now, ct);
                var leave = new List<long>();
                var finished = true;
                foreach (var candidate in queued)
                {
                    var result = outcome.Of(candidate.InstanceId);
                    if (result.Read is ReadState.Unread) { finished = false; break; }
                    if (result.Read is ReadState.Partial && !result.LockSkipped)
                    {
                        revisit.NextInstanceId = candidate.InstanceId;
                        revisit.PartialInstanceId = candidate.InstanceId;
                        revisit.PartialRowId = result.LastRowId;
                        finished = false;
                        break;
                    }
                    // Read to its end, or skipped because it is locked: the pass moves on. A skipped
                    // instance stays queued for the next run; a read one leaves the queue.
                    revisit.NextInstanceId = candidate.InstanceId + 1;
                    revisit.PartialInstanceId = null;
                    revisit.PartialRowId = 0;
                    if (!result.LockSkipped && result.Read is ReadState.Complete) leave.Add(candidate.InstanceId);
                }
                await LeaveQueueAsync(connection, transaction, spec.Name, leave, ct);
                if (finished && queued.Count < batchSize) revisit.Done = true;
                return new(outcome.Deleted, outcome.Protected, false, outcome.Counts);
            }
            revisit.Done = true;
        }

        var position = state.Positions.TryGetValue(spec.Name, out var saved) ? saved : new TablePosition();
        var limit = batchSize * ScanInstancesPerBatchRow;
        var candidates = await ReadScanCandidatesAsync(connection, transaction, spec, position, cutoff, limit, ct);
        if (candidates.Count == 0) return new(0, 0, true);
        var scan = await ProcessCandidatesAsync(connection, transaction, spec, state, candidates, batchSize, cutoff,
            now, ct);
        var next = new TablePosition
        {
            FinishedAt = position.FinishedAt, InstanceId = position.InstanceId,
            PartialInstanceId = position.PartialInstanceId, PartialRowId = position.PartialRowId
        };
        var toQueue = new List<long>();
        var all = true;
        foreach (var candidate in candidates)
        {
            var result = scan.Of(candidate.InstanceId);
            if (result.Read is ReadState.Unread) { all = false; break; }
            if (result.Read is ReadState.Partial && !result.LockSkipped)
            {
                // The position waits before an instance with more rows than this batch read.
                next.PartialInstanceId = candidate.InstanceId;
                next.PartialRowId = result.LastRowId;
                all = false;
                break;
            }
            // Read to its end, or skipped because it is locked, which queues it: the position passes it.
            if (result.LockSkipped) toQueue.Add(candidate.InstanceId);
            next.FinishedAt = candidate.FinishedAt;
            next.InstanceId = candidate.InstanceId;
            next.PartialInstanceId = null;
            next.PartialRowId = 0;
            if (result.Read is ReadState.Partial) { all = false; break; }
        }
        await QueueAsync(connection, transaction, spec.Name, toQueue, ct);
        if (next.FinishedAt is not null || next.PartialInstanceId is not null) state.Positions[spec.Name] = next;
        return new(scan.Deleted, scan.Protected, all && candidates.Count < limit, scan.Counts);
    }

    /// <summary>
    /// The queued instances of this run's pass that are finished and older than the cutoff, lowest
    /// id first. An entry whose instance no longer exists is read as an instance without rows, so it
    /// leaves the queue.
    /// </summary>
    private static async Task<List<Candidate>> ReadRevisitCandidatesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, TableSpec spec, RevisitCursor revisit, DateTimeOffset cutoff, int limit,
        CancellationToken ct)
    {
        await using var command = Command(connection, transaction, $"""
            SELECT r."InstanceId", i."FinishedAt",
                   i."Id" IS NOT NULL AND EXISTS (SELECT 1 FROM flowbit.{spec.Name} t WHERE t."InstanceId"=r."InstanceId")
            FROM flowbit.retention_revisits r
            LEFT JOIN flowbit.workflow_instances i ON i."Id"=r."InstanceId"
            WHERE r."TableName"=@table AND r."InstanceId">=@from
              AND (i."Id" IS NULL OR (i."Status" IN ({TerminalStatuses}) AND i."FinishedAt"<@cutoff))
            ORDER BY r."InstanceId" LIMIT @limit
            """);
        Add(command, "table", spec.Name); Add(command, "from", revisit.NextInstanceId);
        Add(command, "cutoff", cutoff); Add(command, "limit", limit);
        var result = new List<Candidate>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetInt64(0);
            result.Add(new(id, reader.IsDBNull(1) ? DateTimeOffset.MinValue : reader.GetFieldValue<DateTimeOffset>(1),
                reader.GetBoolean(2), id == revisit.PartialInstanceId ? revisit.PartialRowId : 0));
        }
        return result;
    }

    /// <summary>The next finished instances after the position and before the cutoff, in finish order.</summary>
    private static async Task<List<Candidate>> ReadScanCandidatesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, TableSpec spec, TablePosition position, DateTimeOffset cutoff, int limit,
        CancellationToken ct)
    {
        await using var command = Command(connection, transaction, $"""
            SELECT i."Id", i."FinishedAt",
                   EXISTS (SELECT 1 FROM flowbit.{spec.Name} t WHERE t."InstanceId"=i."Id")
            FROM flowbit.workflow_instances i
            WHERE i."FinishedAt" IS NOT NULL AND i."FinishedAt"<@cutoff
              {(position.FinishedAt is null ? "" : "AND (i.\"FinishedAt\", i.\"Id\") > (@at, @id)")}
              AND i."Status" IN ({TerminalStatuses})
            ORDER BY i."FinishedAt", i."Id" LIMIT @limit
            """);
        Add(command, "cutoff", cutoff); Add(command, "limit", limit);
        if (position.FinishedAt is { } at) { Add(command, "at", at); Add(command, "id", position.InstanceId); }
        var result = new List<Candidate>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetInt64(0);
            result.Add(new(id, reader.GetFieldValue<DateTimeOffset>(1), reader.GetBoolean(2),
                id == position.PartialInstanceId ? position.PartialRowId : 0));
        }
        return result;
    }

    /// <summary>
    /// Reads up to <paramref name="batchSize"/> rows of the candidates that have rows, in candidate
    /// order, locks the instances that own a row to delete (skipping locked ones), deletes those rows
    /// with the protection test repeated, sets the markers, and queues instances whose rows a deleted
    /// variable row released. Reports for each candidate whether all its rows were read.
    /// </summary>
    private static async Task<CandidateOutcomes> ProcessCandidatesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, TableSpec spec, Coordinator state, IReadOnlyList<Candidate> candidates,
        int batchSize, DateTimeOffset cutoff, DateTimeOffset now, CancellationToken ct)
    {
        var outcomes = new CandidateOutcomes();
        var wanted = candidates.Where(candidate => candidate.HasRows).Take(batchSize).ToArray();
        foreach (var candidate in candidates)
            outcomes.Set(candidate.InstanceId, candidate.HasRows ? ReadState.Unread : ReadState.Complete);
        if (wanted.Length == 0) return outcomes;

        // One more row than the batch takes shows whether the last instance read has more.
        var rows = new List<(int Ord, long InstanceId, long Id, bool Protected)>();
        await using (var read = Command(connection, transaction, $"""
            WITH picked AS (
                SELECT w.ord, r."Id"
                FROM unnest(@ids::bigint[], @after::bigint[]) WITH ORDINALITY AS w(instance_id, after_row, ord)
                CROSS JOIN LATERAL (
                    SELECT t."Id" FROM flowbit.{spec.Name} t
                    WHERE t."InstanceId"=w.instance_id AND t."Id">w.after_row
                    ORDER BY t."Id" LIMIT @limit) r
                ORDER BY w.ord, r."Id" LIMIT @limit)
            SELECT p.ord::int, t."InstanceId", t."Id", ({spec.Protection}) AS "Protected"
            FROM picked p JOIN flowbit.{spec.Name} t ON t."Id"=p."Id"
            ORDER BY p.ord, p."Id"
            """))
        {
            Add(read, "ids", wanted.Select(candidate => candidate.InstanceId).ToArray());
            Add(read, "after", wanted.Select(candidate => candidate.AfterRowId).ToArray());
            Add(read, "limit", batchSize + 1);
            await using var reader = await read.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                rows.Add((reader.GetInt32(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetBoolean(3)));
        }
        var peekOrd = int.MaxValue;
        if (rows.Count > batchSize)
        {
            peekOrd = rows[batchSize].Ord;
            rows.RemoveRange(batchSize, rows.Count - batchSize);
        }
        for (var ord = 1; ord <= wanted.Length; ord++)
        {
            var instanceId = wanted[ord - 1].InstanceId;
            var read = rows.Where(row => row.Ord == ord).ToArray();
            outcomes.Set(instanceId,
                ord < peekOrd ? ReadState.Complete : ord == peekOrd && read.Length > 0 ? ReadState.Partial : ReadState.Unread,
                read.Length > 0 ? read[^1].Id : 0);
        }
        outcomes.Protected = rows.LongCount(row => row.Protected);

        var owners = rows.Where(row => !row.Protected).Select(row => row.InstanceId).Distinct().Order().ToArray();
        if (owners.Length == 0) return outcomes;
        // Instances by id, each checked again under its lock. A locked one is skipped, never waited
        // for; the runtime locks at most one existing instance in a transaction, so these locks form
        // no cycle with it.
        var locked = new HashSet<long>();
        await using (var lockInstances = Command(connection, transaction, $"""
            SELECT "Id" FROM flowbit.workflow_instances
            WHERE "Id"=ANY(@ids) AND "Status" IN ({TerminalStatuses}) AND "FinishedAt"<@cutoff
            ORDER BY "Id" FOR UPDATE SKIP LOCKED
            """))
        {
            Add(lockInstances, "ids", owners); Add(lockInstances, "cutoff", cutoff);
            await using var reader = await lockInstances.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) locked.Add(reader.GetInt64(0));
        }
        foreach (var owner in owners.Where(owner => !locked.Contains(owner))) outcomes.SkipLock(owner);
        var deletable = rows.Where(row => !row.Protected && locked.Contains(row.InstanceId)).Select(row => row.Id).ToArray();
        if (deletable.Length == 0) return outcomes;

        var releasesRows = spec.Name == "instance_variables";
        var pruned = new HashSet<long>();
        var releasedVisits = new List<long>();
        var releasedAudits = new List<long>();
        long deleted = 0;
        await using (var delete = Command(connection, transaction, $"""
            DELETE FROM flowbit.{spec.Name} t WHERE t."Id"=ANY(@ids) AND NOT ({spec.Protection})
            RETURNING t."InstanceId", {(releasesRows ? "t.\"NodeExecutionId\", t.\"InstanceVariableUpdateAuditId\"" : "NULL::bigint, NULL::bigint")}
            """))
        {
            Add(delete, "ids", deletable);
            await using var reader = await delete.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                deleted++;
                pruned.Add(reader.GetInt64(0));
                if (!reader.IsDBNull(1)) releasedVisits.Add(reader.GetInt64(1));
                if (!reader.IsDBNull(2)) releasedAudits.Add(reader.GetInt64(2));
            }
        }
        if (deleted == 0) return outcomes;
        outcomes.Deleted = deleted;
        outcomes.Counts[spec.Name] = deleted;
        var prunedIds = pruned.Order().ToArray();
        await MarkInstancesAsync(connection, transaction, prunedIds, spec.Name == NodeExecutionsTable, now, ct);
        if (spec.Name == "instance_history")
        {
            await ClearSettledCallSnapshotsAsync(connection, transaction, prunedIds, now, ct);
            await ClearSettledAutomaticBodyPayloadsAsync(connection, transaction, prunedIds, ct);
        }
        await QueueReleasedAsync(connection, transaction, state, NodeExecutionsTable, releasedVisits, ct);
        await QueueReleasedAsync(connection, transaction, state, VariableUpdatesTable, releasedAudits, ct);
        return outcomes;
    }

    /// <summary>
    /// Queues, for <paramref name="table"/>, the instances of the given rows of that table when its
    /// position has already passed them or is reading them now: a deletion just released those rows,
    /// and the scan would not come back. A run's pass over the queue that is reading such an instance
    /// starts it again from its first row.
    /// </summary>
    private static async Task QueueReleasedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Coordinator state, string table, IReadOnlyCollection<long> releasedRowIds, CancellationToken ct)
    {
        if (releasedRowIds.Count == 0) return;
        if (!state.Positions.TryGetValue(table, out var position)
            || (position.FinishedAt is null && position.PartialInstanceId is null)) return;
        var queued = new List<long>();
        await using (var command = Command(connection, transaction, $"""
            INSERT INTO flowbit.retention_revisits ("TableName","InstanceId")
            SELECT DISTINCT @table, i."Id"
            FROM flowbit.{table} x JOIN flowbit.workflow_instances i ON i."Id"=x."InstanceId"
            WHERE x."Id"=ANY(@ids) AND i."FinishedAt" IS NOT NULL
              AND ({(position.FinishedAt is null ? "FALSE" : "(i.\"FinishedAt\", i.\"Id\") <= (@at, @id)")}
                   OR i."Id"=@partial)
            ON CONFLICT DO NOTHING
            RETURNING "InstanceId"
            """))
        {
            Add(command, "table", table); Add(command, "ids", releasedRowIds.Distinct().ToArray());
            Add(command, "partial", position.PartialInstanceId ?? -1L);
            if (position.FinishedAt is { } at) { Add(command, "at", at); Add(command, "id", position.InstanceId); }
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) queued.Add(reader.GetInt64(0));
        }
        if (queued.Count == 0) return;
        foreach (var revisit in state.Current?.Categories.Select(category => category.Revisits.GetValueOrDefault(table))
                     .OfType<RevisitCursor>() ?? [])
        {
            if (revisit.PartialInstanceId is { } partial && queued.Contains(partial)) revisit.PartialRowId = 0;
            // A pass that already went by these instances in this run goes back to them.
            if (queued.Min() < revisit.NextInstanceId) revisit.NextInstanceId = queued.Min();
            revisit.Done = false;
        }
    }

    private static async Task QueueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string table,
        IReadOnlyCollection<long> instanceIds, CancellationToken ct)
    {
        if (instanceIds.Count == 0) return;
        await using var command = Command(connection, transaction, """
            INSERT INTO flowbit.retention_revisits ("TableName","InstanceId")
            SELECT @table, id FROM unnest(@ids::bigint[]) AS id
            ON CONFLICT DO NOTHING
            """);
        Add(command, "table", table); Add(command, "ids", instanceIds.ToArray());
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task LeaveQueueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string table, IReadOnlyCollection<long> instanceIds, CancellationToken ct)
    {
        if (instanceIds.Count == 0) return;
        await using var command = Command(connection, transaction,
            "DELETE FROM flowbit.retention_revisits WHERE \"TableName\"=@table AND \"InstanceId\"=ANY(@ids)");
        Add(command, "table", table); Add(command, "ids", instanceIds.ToArray());
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// For an instance history category, the earliest finish time among its tables' positions: the
    /// scan has dealt with every instance finished before it. Null before every table has a position,
    /// and for the other categories.
    /// </summary>
    private static DateTimeOffset? ProcessedThrough(string category, IReadOnlyDictionary<string, TablePosition> positions)
    {
        if (!IsInstanceCategory(category)) return null;
        DateTimeOffset? earliest = null;
        foreach (var spec in Tables(category))
        {
            if (!positions.TryGetValue(spec.Name, out var position) || position.FinishedAt is not { } at) return null;
            if (earliest is null || at < earliest) earliest = at;
        }
        return earliest;
    }

    private sealed record Candidate(long InstanceId, DateTimeOffset FinishedAt, bool HasRows, long AfterRowId);

    private enum ReadState { Unread, Partial, Complete }

    private sealed record CandidateOutcome(ReadState Read, long LastRowId, bool LockSkipped);

    private sealed class CandidateOutcomes
    {
        private readonly Dictionary<long, CandidateOutcome> outcomes = [];
        public long Deleted { get; set; }
        public long Protected { get; set; }
        public Dictionary<string, long> Counts { get; } = [];

        public void Set(long instanceId, ReadState read, long lastRowId = 0) =>
            outcomes[instanceId] = new(read, lastRowId, outcomes.TryGetValue(instanceId, out var old) && old.LockSkipped);

        public void SkipLock(long instanceId) => outcomes[instanceId] = outcomes[instanceId] with { LockSkipped = true };

        public CandidateOutcome Of(long instanceId) => outcomes[instanceId];
    }
}

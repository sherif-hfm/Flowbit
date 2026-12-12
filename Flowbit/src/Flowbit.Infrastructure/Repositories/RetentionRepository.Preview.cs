using Flowbit.Shared.Dtos;
using Npgsql;

namespace Flowbit.Infrastructure.Repositories;

/// <summary>
/// The retention preview: what the next runs would meet under a proposed period, counted from a
/// sample of at most <see cref="PreviewLimit"/> rows a table, without saving or deleting anything.
/// </summary>
/// <remarks>
/// It answers within <see cref="PreviewMilliseconds"/>, measured with the repository's
/// <see cref="TimeProvider"/>: every statement gets what is left of that time as its limit, below
/// the retention pool's 5-second client timeout, and a statement that PostgreSQL cancels, or that
/// waits too long for a lock, ends the preview with <c>isLowerBound</c> and the counts so far,
/// including the rows already counted in the table it was reading. Instance tables are read in
/// finish order from their scan position, so rows behind the position, which earlier runs left
/// because they are protected, are not counted.
/// </remarks>
public sealed partial class RetentionRepository
{
    private const int PreviewLimit = 10_000;
    private const int PreviewInstanceChunk = 500;
    private const int PreviewMilliseconds = 3_000;

    public async Task<RetentionPreviewDto> PreviewAsync(PreviewRetentionRequest request, CancellationToken cancellationToken)
    {
        Validate(request.Category, request.RetentionDays);
        var now = timeProvider.GetUtcNow();
        if (request.RetentionDays is null) return new(request.Category, null, [], false, now);
        var cutoff = now.AddDays(-request.RetentionDays.Value);
        var started = timeProvider.GetTimestamp();
        var specs = Tables(request.Category);
        // The tables in the order the preview lists them: a job's attempts after the jobs, and a
        // webhook delivery's attempts before the deliveries, as they are deleted.
        var order = specs.Select(spec => spec.Name).ToList();
        if (request.Category == RetentionCategories.CompletedJobs) order.Insert(1, "workflow_job_attempts");
        if (request.Category == RetentionCategories.WebhookDeliveries) order.Insert(0, "webhook_delivery_attempts");
        // Each table's counts grow as its rows are read, so a preview that stops in the middle of a
        // table still reports what it counted there.
        var tallies = new Dictionary<string, PreviewTally>();
        var limited = false;
        await using var connection = await source.DataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var preview = new PreviewBudget(connection, transaction, () => timeProvider.GetElapsedTime(started));
        try
        {
            var positions = (await ReadStateAsync(connection, transaction, false, cancellationToken))?.Positions ?? [];
            foreach (var spec in specs)
            {
                var tally = tallies[spec.Name] = new();
                limited |= spec.Kind == TableKind.Instance
                    ? await PreviewInstanceTableAsync(preview, spec, positions.GetValueOrDefault(spec.Name), cutoff,
                        tally, cancellationToken)
                    : await CountProtectionAsync(preview, PreviewSampleStatement(spec),
                        command => Add(command, "cutoff", cutoff), tally, cancellationToken);
            }
            if (request.Category == RetentionCategories.CompletedJobs)
            {
                // Attempts of the jobs that the sample read, in the same age order.
                var jobs = specs[0];
                limited |= await CountProtectionAsync(preview, $"""
                    WITH sampled_jobs AS (
                        SELECT t."Id",({jobs.Protection}) AS protected FROM flowbit.workflow_jobs t
                        WHERE {AgePredicate(jobs)} ORDER BY {SampleOrder(jobs)} LIMIT {PreviewLimit}
                    )
                    SELECT j.protected FROM flowbit.workflow_job_attempts a
                    JOIN sampled_jobs j ON j."Id"=a."JobId"
                    LIMIT {PreviewLimit + 1}
                    """, command => Add(command, "cutoff", cutoff),
                    tallies["workflow_job_attempts"] = new(), cancellationToken);
            }
            if (request.Category == RetentionCategories.WebhookDeliveries)
            {
                var deliveries = specs[0];
                limited |= await CountProtectionAsync(preview, $"""
                    WITH sampled AS (
                        SELECT t."Id",({deliveries.Protection}) AS protected FROM flowbit.webhook_deliveries t
                        WHERE {AgePredicate(deliveries)} ORDER BY t."Id" LIMIT {PreviewLimit}
                    )
                    SELECT s.protected FROM flowbit.webhook_delivery_attempts a
                    JOIN sampled s ON s."Id"=a."DeliveryId"
                    ORDER BY a."Id" LIMIT {PreviewLimit + 1}
                    """, command => Add(command, "cutoff", cutoff),
                    tallies["webhook_delivery_attempts"] = new(), cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState is "57014" or "55P03" or "40P01"
            && !cancellationToken.IsCancellationRequested)
        {
            // PostgreSQL ended the statement at the preview's time, or a lock held it too long: the
            // counts so far are a lower bound, and the read-only transaction rolls back on disposal.
            limited = true;
        }
        catch (PreviewTimeExhaustedException)
        {
            limited = true;
        }
        // Tables the preview did not reach are listed with no counts, under the lower bound.
        return new(request.Category, cutoff, order.Select(name => tallies.TryGetValue(name, out var tally)
            ? new RetentionTablePreviewDto(name, tally.Eligible, tally.Protected)
            : new RetentionTablePreviewDto(name, 0, 0)).ToArray(), limited, now);
    }

    /// <summary>
    /// Counts an instance table's rows that the next runs would meet: those of the oldest finished
    /// instances after the table's position and before the cutoff, in finish order, read
    /// <see cref="PreviewInstanceChunk"/> instances at a time until the row limit or the last instance.
    /// Returns whether it stopped at the row limit.
    /// </summary>
    /// <remarks>
    /// An empty table answers at once: walking a million finished instances to find no row took the
    /// whole time and answered only "at least 0".
    /// </remarks>
    private static async Task<bool> PreviewInstanceTableAsync(PreviewBudget preview, TableSpec spec,
        TablePosition? position, DateTimeOffset cutoff, PreviewTally tally, CancellationToken ct)
    {
        await using (var probe = await preview.CommandAsync($"SELECT EXISTS (SELECT 1 FROM flowbit.{spec.Name})", ct))
        {
            if (await probe.ExecuteScalarAsync(ct) is not true) return false;
        }
        var after = position?.FinishedAt is { } at ? (At: at, Id: position.InstanceId) : ((DateTimeOffset At, long Id)?)null;
        while (true)
        {
            var instances = new List<(long Id, DateTimeOffset FinishedAt)>();
            await using (var command = await preview.CommandAsync($"""
                SELECT i."Id", i."FinishedAt" FROM flowbit.workflow_instances i
                WHERE i."FinishedAt" IS NOT NULL AND i."FinishedAt"<@cutoff
                  {(after is null ? "" : "AND (i.\"FinishedAt\", i.\"Id\") > (@at, @id)")}
                  AND i."Status" IN ({TerminalStatuses})
                ORDER BY i."FinishedAt", i."Id" LIMIT {PreviewInstanceChunk}
                """, ct))
            {
                Add(command, "cutoff", cutoff);
                if (after is { } from) { Add(command, "at", from.At); Add(command, "id", from.Id); }
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) instances.Add((reader.GetInt64(0), reader.GetFieldValue<DateTimeOffset>(1)));
            }
            if (instances.Count == 0) return false;
            var full = await CountProtectionAsync(preview, $"""
                SELECT ({spec.Protection}) FROM flowbit.{spec.Name} t
                WHERE t."InstanceId"=ANY(@ids) AND (t."InstanceId"<>@partial OR t."Id">@partial_row)
                LIMIT {PreviewLimit - tally.Total + 1}
                """, command =>
                {
                    Add(command, "ids", instances.Select(instance => instance.Id).ToArray());
                    Add(command, "partial", position?.PartialInstanceId ?? -1L);
                    Add(command, "partial_row", position?.PartialRowId ?? 0L);
                }, tally, ct);
            if (full) return true;
            if (instances.Count < PreviewInstanceChunk) return false;
            after = (instances[^1].FinishedAt, instances[^1].Id);
        }
    }

    /// <summary>The sample statement of a table that is not read in finish order, for a test to explain.</summary>
    internal static string PreviewSampleStatement(string category, string table) =>
        PreviewSampleStatement(Tables(category).Single(spec => spec.Name == table));

    /// <summary>The other tables: their age predicate, in age order where an index serves it.</summary>
    private static string PreviewSampleStatement(TableSpec spec)
    {
        var from = spec.Kind is TableKind.Shared
            ? $"flowbit.{spec.Name} t LEFT JOIN flowbit.workflow_instances i ON i.\"Id\"=t.\"InstanceId\""
            : $"flowbit.{spec.Name} t";
        return $"""
            SELECT ({spec.Protection}) AS "Protected" FROM {from}
            WHERE {AgePredicate(spec)} ORDER BY {SampleOrder(spec)} LIMIT {PreviewLimit + 1}
            """;
    }

    // Completed jobs and resolved incidents are sampled oldest first through their age indexes
    // (IX_workflow_jobs_CompletedAt_Id, IX_workflow_incidents_ResolvedAt_Id), so a sample never walks
    // the rows that are too new.
    private static string SampleOrder(TableSpec spec) => spec.Kind switch
    {
        TableKind.Jobs => "t.\"CompletedAt\", t.\"Id\"",
        TableKind.Incidents => "t.\"ResolvedAt\", t.\"Id\"",
        _ => "t.\"Id\""
    };

    /// <summary>
    /// Runs a statement whose single column says whether each row is protected, and adds each row
    /// to <paramref name="tally"/> as it is read, up to <see cref="PreviewLimit"/> rows in the
    /// table; reading one more than the limit sets the lower bound, which it returns.
    /// </summary>
    private static async Task<bool> CountProtectionAsync(PreviewBudget preview, string sql,
        Action<NpgsqlCommand> parameters, PreviewTally tally, CancellationToken ct)
    {
        await using var command = await preview.CommandAsync(sql, ct);
        parameters(command);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (tally.Total == PreviewLimit) return true;
            if (reader.GetBoolean(0)) tally.Protected++; else tally.Eligible++;
        }
        return false;
    }

    /// <summary>A table's counts so far.</summary>
    private sealed class PreviewTally
    {
        public long Eligible;
        public long Protected;
        public long Total => Eligible + Protected;
    }

    /// <summary>
    /// Gives each preview statement what is left of <see cref="PreviewMilliseconds"/> as its
    /// statement limit, with retention's 500 ms lock limit.
    /// </summary>
    private sealed class PreviewBudget(NpgsqlConnection connection, NpgsqlTransaction transaction, Func<TimeSpan> elapsed)
    {
        // Less than this is not enough for a statement to answer; the preview stops instead.
        private const int MinimumStatementMilliseconds = 50;

        public async Task<NpgsqlCommand> CommandAsync(string sql, CancellationToken ct)
        {
            var left = PreviewMilliseconds - (long)elapsed().TotalMilliseconds;
            if (left < MinimumStatementMilliseconds) throw new PreviewTimeExhaustedException();
            await ConfigureTimeoutsInMillisecondsAsync(connection, transaction, left, 500, ct);
            return Command(connection, transaction, sql);
        }
    }

    private sealed class PreviewTimeExhaustedException : Exception;
}

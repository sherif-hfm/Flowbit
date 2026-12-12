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
/// PERF-01 phase 3: what retention leaves equals what the rules allow. Over generated data whose
/// instances finish in an order unlike their ids, one SQL statement for each table, written here
/// from the rules and not from the repository, deletes the rows the rules allow to go, repeated
/// until nothing changes, because a deleted row can release another. That result is rolled back,
/// then retention runs to its end, and the remaining rows and the pruned markers must match.
/// </summary>
/// <remarks>
/// Two phases. The first enables workflow history, node activity, and administrative audits; then
/// an instance that the scan passed is "reactivated" (it finishes again, later, with new rows), the
/// clock moves twenty days, and the second phase enables every history category. Variable and
/// shared-variable history then release node visits and audits of instances that the positions have
/// already passed, so the revisit queue must find them. Each batch size runs in a database of its own.
/// </remarks>
[Collection(PostgresApiCollection.Name)]
public sealed class RetentionRulesComparisonTests(PostgresApiFixture fixture)
{
    private const int Days = 30;
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan PhaseGap = TimeSpan.FromDays(20);

    private static readonly string[] Tables = ["instance_history", "sequence_flow_occurrences", "instance_variables",
        "node_executions", "instance_variable_updates", "workflow_instance_version_changes", "shared_variable_revisions"];

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(250)]
    public async Task RetentionLeavesExactlyWhatTheRulesKeep(int batchSize)
    {
        await using var database = await ComparisonDatabase.CreateAsync(fixture.ConnectionString, "retention_rules");
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            { Database = database.DatabaseName }.ConnectionString;
        var data = await GenerateAsync(database, 20261211 + batchSize);
        var expected = await ExpectedAsync(database, data, Start + PhaseGap - TimeSpan.FromDays(Days));

        var clock = new Clock(Start);
        await using var source = new RetentionDataSource(connectionString);
        var repository = new RetentionRepository(source, clock);
        foreach (var category in new[] { RetentionCategories.WorkflowHistory, RetentionCategories.NodeActivity,
            RetentionCategories.AdministrativeAudits })
            await PolicyAsync(repository, category, Days);
        await RunToEndAsync(repository, batchSize);

        await ReactivateAsync(database.DataSource, data);
        clock.Advance(PhaseGap);
        foreach (var category in new[] { RetentionCategories.VariableHistory, RetentionCategories.SharedVariableHistory })
            await PolicyAsync(repository, category, Days);
        await RunToEndAsync(repository, batchSize);

        var actual = await SnapshotAsync(database.DataSource);
        foreach (var table in Tables) Assert.Equal(expected.Rows[table], actual.Rows[table]);
        Assert.Equal(expected.HistoryPruned, actual.HistoryPruned);
        Assert.Equal(expected.NodeActivityPruned, actual.NodeActivityPruned);
        await using var queue = database.CreateDbContext();
        Assert.False(await queue.RetentionRevisits.AnyAsync());

        // The generated data reaches the cases: rows of every table go and stay, and so do the
        // released node visits and audits, the reactivated instance's new rows, and the large instance.
        foreach (var table in Tables)
        {
            Assert.True(expected.Deleted[table] > 0, $"No {table} row goes.");
            Assert.True(expected.Rows[table].Length > 0, $"No {table} row stays.");
        }
        Assert.Contains(data.Reactivated, expected.HistoryPruned);
        Assert.Contains(data.Large, expected.HistoryPruned);
        Assert.True(data.ReleasedVisits.Count(id => !expected.Rows["node_executions"].Contains(id)) > 0);
        Assert.True(data.ReleasedAudits.Count(id => !expected.Rows["instance_variable_updates"].Contains(id)) > 0);
        Assert.True(data.SharedPinnedVisits.Count(id => !expected.Rows["node_executions"].Contains(id)) > 0);
    }

    private sealed record Generated(long DefinitionId, long Reactivated, long Large, long[] ReleasedVisits,
        long[] ReleasedAudits, long[] SharedPinnedVisits);

    private sealed record Snapshot(Dictionary<string, long[]> Rows, long[] HistoryPruned, long[] NodeActivityPruned)
    {
        public Dictionary<string, long> Deleted { get; init; } = [];
    }

    private static async Task<Generated> GenerateAsync(ComparisonDatabase database, int seed)
    {
        var random = new Random(seed);
        await using var db = database.CreateDbContext();
        var definition = new WorkflowDefinitionEntity { Name = "rules", WorkflowKey = "rules", Version = 1,
            Definition = new WorkflowModel { Id = "rules", Name = "rules" }, IsPublished = true };
        db.WorkflowDefinitions.Add(definition);
        await db.SaveChangesAsync();

        // Ninety instances: the first thirty finish in the reverse order of their ids, every fifth of the
        // rest at one shared time, the others at random ages before and after both cutoffs; every tenth runs.
        var instances = Enumerable.Range(0, 90).Select(index =>
        {
            var status = index % 10 == 9 ? "running" : (index % 7) switch { 0 => "cancelled", 1 => "faulted", _ => "completed" };
            DateTimeOffset? finished = status == "running" ? null
                : index < 30 ? Start.AddDays(-80).AddHours(-index)
                : index % 5 == 0 ? Start.AddDays(-45)
                : Start.AddDays(-random.Next(1, 100)).AddMinutes(-random.Next(0, 1440));
            return Instance(definition.Id, status, finished);
        }).ToList();
        // Finished long ago with only a protected history row; it finishes again in phase two.
        var reactivated = Instance(definition.Id, "completed", Start.AddDays(-70));
        instances.Add(reactivated);
        db.WorkflowInstances.AddRange(instances);
        await db.SaveChangesAsync();
        var large = instances[3];

        var tokens = instances.ToDictionary(instance => instance.Id, instance => new ExecutionTokenEntity
        {
            InstanceId = instance.Id, NodeId = 1, NodeName = "Visit", NodeType = "task",
            Status = instance.Status == "running" ? "active" : "completed"
        });
        db.ExecutionTokens.AddRange(tokens.Values);
        await db.SaveChangesAsync();

        // History with and without receipts (one instance with more rows than a batch reads), and flow occurrences.
        var history = new List<InstanceHistoryEntity>();
        var occurrences = new List<SequenceFlowOccurrenceEntity>();
        var visits = new Dictionary<long, List<NodeExecutionEntity>>();
        var audits = new Dictionary<long, List<InstanceVariableUpdateAuditEntity>>();
        foreach (var instance in instances)
        {
            var at = (instance.FinishedAt ?? Start).AddHours(-1);
            var historyCount = instance == large ? 300 : instance == reactivated ? 1 : random.Next(0, 6);
            history.AddRange(Enumerable.Range(0, historyCount).Select(_ => new InstanceHistoryEntity
            {
                InstanceId = instance.Id, WorkflowDefinitionId = definition.Id, FromStepId = 1, ToStepId = 2, PerformedAt = at
            }));
            occurrences.AddRange(Enumerable.Range(0, instance == reactivated ? 0 : random.Next(0, 4)).Select(_ => new SequenceFlowOccurrenceEntity
            {
                InstanceId = instance.Id, WorkflowDefinitionId = definition.Id, SequenceFlowId = 1, SourceNodeId = 1,
                TargetNodeId = 2, Kind = "automatic", IsTraversal = true, OccurredAt = at
            }));
            visits[instance.Id] = Enumerable.Range(0, instance == reactivated ? 0 : random.Next(0, 6)).Select(_ =>
                Visit(definition.Id, instance.Id, tokens[instance.Id].Id, at, open: random.Next(0, 8) == 0)).ToList();
            audits[instance.Id] = Enumerable.Range(0, instance == reactivated ? 0 : random.Next(0, 4)).Select(_ =>
                new InstanceVariableUpdateAuditEntity
                {
                    InstanceId = instance.Id, WorkflowDefinitionId = definition.Id, PerformedBy = "rules", PerformedAt = at,
                    IdempotencyKey = random.Next(0, 5) == 0 ? $"key-{Guid.NewGuid():N}" : null
                }).ToList();
        }
        db.InstanceHistory.AddRange(history);
        db.SequenceFlowOccurrences.AddRange(occurrences);
        db.NodeExecutions.AddRange(visits.Values.SelectMany(list => list));
        db.InstanceVariableUpdates.AddRange(audits.Values.SelectMany(list => list));
        await db.SaveChangesAsync();
        db.MessageDeliveryReceipts.AddRange(history.Where(row => row.InstanceId == reactivated.Id || random.Next(0, 4) == 0)
            .Select(row => new MessageDeliveryReceiptEntity { InstanceId = row.InstanceId, IdempotencyKey = $"r{row.Id}",
                WaitHistoryId = row.Id, CorrelationHeaderName = "Idempotency-Key" }));
        // A token's current visit stays protected.
        foreach (var instance in instances.Where(instance => visits[instance.Id].Count > 0 && random.Next(0, 6) == 0))
            tokens[instance.Id].CurrentNodeExecutionId = visits[instance.Id][^1].Id;
        await db.SaveChangesAsync();

        // Variables: per name one to three rows, the last being the current value. A row may name a
        // visit and an audit. A superseded row's visit and audit are released when variable history removes it.
        var releasedVisits = new List<long>();
        var releasedAudits = new List<long>();
        foreach (var instance in instances.Where(instance => instance != reactivated))
        {
            for (var name = 0; name < random.Next(0, 4); name++)
            {
                var rows = random.Next(1, 4);
                for (var row = 0; row < rows; row++)
                {
                    var visit = Pick(random, visits[instance.Id].Where(v => v.Status != "active").ToList());
                    var audit = Pick(random, audits[instance.Id]);
                    var superseded = row < rows - 1;
                    if (superseded && visit is not null) releasedVisits.Add(visit.Id);
                    if (superseded && audit is not null && audit.IdempotencyKey is null) releasedAudits.Add(audit.Id);
                    db.InstanceVariables.Add(new InstanceVariableEntity
                    {
                        InstanceId = instance.Id, VariableName = $"v{name}", ValueJson = JsonDocument.Parse(row.ToString()),
                        NodeExecutionId = visit?.Id, InstanceVariableUpdateAuditId = audit?.Id
                    });
                    // Insert one at a time: the projection trigger makes the latest row of a name current.
                    await db.SaveChangesAsync();
                }
            }
        }

        // Shared revisions written by a visit; the newest of each variable stays current.
        var shared = new SharedVariableEntity { Key = "rules.shared", DataType = "string", Status = "active",
            CurrentRevision = 1, ValueRevision = 0, CreatedByKind = "user", CreatedById = "rules",
            UpdatedByKind = "user", UpdatedById = "rules" };
        db.SharedVariables.Add(shared);
        await db.SaveChangesAsync();
        var revisions = new List<SharedVariableRevisionEntity>();
        var sharedPinned = new List<long>();
        var revision = 1_000L;
        foreach (var instance in instances.Where(instance => instance.FinishedAt is not null && random.Next(0, 3) == 0))
        {
            var visit = Pick(random, visits[instance.Id].Where(v => v.Status != "active").ToList());
            if (visit is not null) sharedPinned.Add(visit.Id);
            revisions.Add(new SharedVariableRevisionEntity
            {
                SharedVariableId = shared.Id, Revision = ++revision, Operation = "set", HasValue = true, ValueChanged = true,
                ValueJson = JsonDocument.Parse("\"v\""), CallerKind = "user", CallerId = "rules", Source = "test",
                CreatedAt = instance.FinishedAt!.Value.AddHours(-1), InstanceId = instance.Id,
                WorkflowDefinitionId = definition.Id, NodeExecutionId = visit?.Id
            });
        }
        db.SharedVariableRevisions.AddRange(revisions);
        await db.SaveChangesAsync();
        shared.CurrentRevision = revisions[^1].Revision;
        shared.ValueRevision = revisions[^1].Revision;
        db.SharedVariableCurrentValues.Add(new() { SharedVariableId = shared.Id, SourceRevisionId = revisions[^1].Id,
            Revision = revisions[^1].Revision, ValueJson = JsonDocument.Parse("\"v\"") });
        await db.SaveChangesAsync();

        // Batch audits and batch version changes stay forever. Their batch rows are not needed for
        // retention, so they are written without foreign-key checks.
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
            foreach (var instance in instances.Where(instance => instance != reactivated))
            {
                if (random.Next(0, 4) == 0)
                    db.InstanceVariableUpdates.Add(new InstanceVariableUpdateAuditEntity { InstanceId = instance.Id,
                        WorkflowDefinitionId = definition.Id, PerformedBy = "rules", PerformedAt = Start.AddDays(-90),
                        BatchId = 1, BatchItemId = instance.Id });
                for (var change = 0; change < random.Next(0, 3); change++)
                {
                    var batched = random.Next(0, 3) == 0;
                    db.WorkflowInstanceVersionChanges.Add(new WorkflowInstanceVersionChangeEntity
                    {
                        InstanceId = instance.Id, SourceWorkflowDefinitionId = definition.Id,
                        TargetWorkflowDefinitionId = definition.Id, Reason = "rules", ChangedBy = "rules",
                        ChangedAt = Start.AddDays(-90), BatchId = batched ? 1 : null, BatchItemId = batched ? instance.Id * 10 + change : null
                    });
                }
            }
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        await db.Database.ExecuteSqlRawAsync("ANALYZE");
        return new(definition.Id, reactivated.Id, large.Id, releasedVisits.Distinct().ToArray(),
            releasedAudits.Distinct().ToArray(), sharedPinned.ToArray());
    }

    /// <summary>
    /// The reactivated instance finishes again after the position passed its first finish time, but
    /// before the second phase's cutoff, with new rows that may go.
    /// </summary>
    private static async Task ReactivateAsync(NpgsqlDataSource dataSource, Generated data, NpgsqlTransaction? transaction = null,
        NpgsqlConnection? connection = null)
    {
        var sql = $"""
            UPDATE flowbit.workflow_instances SET "FinishedAt"=@finished, "UpdatedAt"=@finished WHERE "Id"={data.Reactivated};
            INSERT INTO flowbit.instance_history ("InstanceId","WorkflowDefinitionId","FromStepId","ToStepId","PerformedAt")
            SELECT {data.Reactivated}, {data.DefinitionId}, 2, 3, @finished FROM generate_series(1, 3);
            INSERT INTO flowbit.sequence_flow_occurrences ("InstanceId","WorkflowDefinitionId","SequenceFlowId","SourceNodeId",
                "TargetNodeId","Kind","IsAction","IsTraversal","OccurredAt")
            SELECT {data.Reactivated}, {data.DefinitionId}, 2, 2, 3, 'automatic', FALSE, TRUE, @finished
            FROM generate_series(1, 2);
            """;
        await using var command = connection is null ? dataSource.CreateCommand(sql) : new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("finished", Start + PhaseGap - TimeSpan.FromDays(Days) - TimeSpan.FromDays(10));
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The rules, applied until nothing changes, to the data both phases see; rolled back.</summary>
    private static async Task<Snapshot> ExpectedAsync(ComparisonDatabase database, Generated data, DateTimeOffset cutoff)
    {
        await using var connection = await database.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ReactivateAsync(database.DataSource, data, transaction, connection);
        await ExecuteAsync(connection, transaction, """
            CREATE TEMP TABLE rules_old ON COMMIT DROP AS
                SELECT "Id" AS id FROM flowbit.workflow_instances
                WHERE "Status" IN ('completed','cancelled','faulted') AND "FinishedAt" < @cutoff;
            CREATE TEMP TABLE rules_gone (table_name text, instance_id bigint) ON COMMIT DROP;
            """, cutoff);
        var rules = new Dictionary<string, string>
        {
            ["instance_history"] = """NOT EXISTS (SELECT 1 FROM flowbit.message_delivery_receipts r WHERE r."WaitHistoryId"=t."Id")""",
            ["sequence_flow_occurrences"] = "TRUE",
            ["instance_variables"] = """NOT EXISTS (SELECT 1 FROM flowbit.instance_variable_current_values c WHERE c."InstanceId"=t."InstanceId" AND c."SourceVariableId"=t."Id")""",
            ["node_executions"] = """
                t."Status" IN ('completed','cancelled','faulted','merged')
                AND NOT EXISTS (SELECT 1 FROM flowbit.execution_tokens e WHERE e."CurrentNodeExecutionId"=t."Id")
                AND NOT EXISTS (SELECT 1 FROM flowbit.instance_variables v WHERE v."NodeExecutionId"=t."Id")
                AND NOT EXISTS (SELECT 1 FROM flowbit.shared_variable_revisions r WHERE r."NodeExecutionId"=t."Id")
                """,
            ["instance_variable_updates"] = """
                t."IdempotencyKey" IS NULL AND t."BatchId" IS NULL
                AND NOT EXISTS (SELECT 1 FROM flowbit.instance_variables v WHERE v."InstanceVariableUpdateAuditId"=t."Id")
                """,
            ["workflow_instance_version_changes"] = """t."BatchId" IS NULL""",
            ["shared_variable_revisions"] = """
                NOT EXISTS (SELECT 1 FROM flowbit.shared_variables s WHERE s."Id"=t."SharedVariableId"
                    AND (s."CurrentRevision"=t."Revision" OR s."ValueRevision"=t."Revision"))
                AND NOT EXISTS (SELECT 1 FROM flowbit.shared_variable_current_values c WHERE c."SourceRevisionId"=t."Id")
                AND NOT EXISTS (SELECT 1 FROM flowbit.shared_variable_requests q WHERE q."SharedVariableId"=t."SharedVariableId"
                    AND q."ResultRevision"=t."Revision")
                """
        };
        var deleted = Tables.ToDictionary(table => table, _ => 0L);
        for (var pass = 0; pass < 20; pass++)
        {
            long total = 0;
            foreach (var table in Tables)
            {
                var count = await ExecuteAsync(connection, transaction, $"""
                    WITH gone AS (
                        DELETE FROM flowbit.{table} t USING rules_old o
                        WHERE t."InstanceId"=o.id AND {rules[table]}
                        RETURNING t."InstanceId")
                    INSERT INTO rules_gone SELECT '{table}', "InstanceId" FROM gone
                    """, cutoff);
                deleted[table] += count;
                total += count;
            }
            if (total == 0) break;
            Assert.True(pass < 19, "The rules did not reach a fixed point.");
        }
        var snapshot = await SnapshotAsync(connection, transaction, """
            SELECT DISTINCT instance_id FROM rules_gone ORDER BY 1
            """, """
            SELECT DISTINCT instance_id FROM rules_gone WHERE table_name='node_executions' ORDER BY 1
            """);
        await transaction.RollbackAsync();
        return snapshot with { Deleted = deleted };
    }

    private static async Task<Snapshot> SnapshotAsync(NpgsqlDataSource dataSource)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        return await SnapshotAsync(connection, null,
            """SELECT "Id" FROM flowbit.workflow_instances WHERE "HistoryPrunedAt" IS NOT NULL ORDER BY 1""",
            """SELECT "Id" FROM flowbit.workflow_instances WHERE "NodeActivityPrunedAt" IS NOT NULL ORDER BY 1""");
    }

    private static async Task<Snapshot> SnapshotAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string historyPruned, string nodeActivityPruned)
    {
        var rows = new Dictionary<string, long[]>();
        foreach (var table in Tables)
            rows[table] = await IdsAsync(connection, transaction, $"SELECT \"Id\" FROM flowbit.{table} ORDER BY 1");
        return new(rows, await IdsAsync(connection, transaction, historyPruned),
            await IdsAsync(connection, transaction, nodeActivityPruned));
    }

    private static async Task<long[]> IdsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        var ids = new List<long>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) ids.Add(reader.GetInt64(0));
        return ids.ToArray();
    }

    private static async Task<int> ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql,
        DateTimeOffset cutoff)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("cutoff", cutoff);
        return await command.ExecuteNonQueryAsync();
    }

    /// <summary>Runs until a whole run removes nothing.</summary>
    private static async Task RunToEndAsync(RetentionRepository repository, int batchSize)
    {
        var options = new RetentionExecutionOptions
        {
            WorkerId = "rules", BatchSize = batchSize, MaxRunnableJobs = int.MaxValue, MaxQueueLagSeconds = int.MaxValue
        };
        for (var run = 0; run < 10; run++)
        {
            await repository.RequestRunAsync("rules", default);
            long deleted = 0;
            for (var tick = 0; ; tick++)
            {
                Assert.True(tick < 20_000, "A retention run did not finish.");
                var result = await repository.ProcessBatchAsync(options, default);
                deleted += result.DeletedRows;
                if (!result.HasActiveRun) break;
            }
            if (deleted == 0) return;
        }
        Assert.Fail("Retention kept finding rows after ten runs.");
    }

    private static async Task PolicyAsync(RetentionRepository repository, string category, int days)
    {
        var policy = (await repository.GetAsync(default)).Policies.Single(item => item.Category == category);
        await repository.UpdatePolicyAsync(category, new(days, policy.Revision), "rules", default);
    }

    private static WorkflowInstanceEntity Instance(long definitionId, string status, DateTimeOffset? finished) => new()
    {
        WorkflowDefinitionId = definitionId, WorkflowKey = "rules", Status = status,
        CreatedAt = (finished ?? Start).AddDays(-2), UpdatedAt = finished ?? Start, FinishedAt = finished
    };

    private static NodeExecutionEntity Visit(long definitionId, long instanceId, long tokenId, DateTimeOffset at, bool open) => new()
    {
        InstanceId = instanceId, WorkflowDefinitionId = definitionId, ExecutionTokenId = tokenId, NodeId = 1,
        NodeName = "Visit", NodeType = "task", Status = open ? "active" : "completed", CompletionReason = open ? null : "normal",
        CreatedAt = at, StartedAt = at, UpdatedAt = at, CompletedAt = open ? null : at
    };

    private static T? Pick<T>(Random random, IReadOnlyList<T> items) where T : class =>
        items.Count == 0 || random.Next(0, 2) == 0 ? null : items[random.Next(items.Count)];

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan by) => current += by;
    }
}

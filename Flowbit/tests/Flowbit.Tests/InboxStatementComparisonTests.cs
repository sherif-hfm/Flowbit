using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Flowbit.Infrastructure.Data;
using Flowbit.Infrastructure.Entities;
using Flowbit.Infrastructure.Repositories;
using Flowbit.Service.Models;
using Flowbit.Service.Services;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;
using Xunit;
using Xunit.Abstractions;

namespace Flowbit.Tests;

/// <summary>
/// The inbox statement of PERF-01 phase 2 against the statements it replaced
/// (<see cref="ReferenceTaskStatements"/>): for every generated actor, filter, sort, and page,
/// both must return the same total and the same task ids in the same order, each with the same
/// delegation and represented owner.
/// </summary>
/// <remarks>
/// Rows are inserted directly, in a database of their own, so the data also holds combinations the
/// engine never produces; that is intended, because the test compares two statements. The seed
/// covers the cases the plan lists, and the test checks that it does before comparing.
/// </remarks>
[Collection(PostgresApiCollection.Name)]
public sealed class InboxStatementComparisonTests(PostgresApiFixture fixture, ITestOutputHelper output)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    // Names and roles in mixed case on purpose: ownership and roles compare without case.
    private static readonly (string User, string[] Roles)[] Actors =
    [
        ("alice", ["Finance"]),
        ("ALICE", ["finance", "Manager"]),
        ("bob", []),
        ("carol", ["Finance", "Manager", "Board", "Clerk", "Auditor", "Ops"]),
        ("dave", ["Auditor"]),
        ("erin", ["Board"]),
        ("zed", ["Clerk"])
    ];

    [Fact]
    public async Task TheNewInboxStatementReturnsWhatTheReplacedStatementsReturned()
    {
        await using var database = await ComparisonDatabase.CreateAsync(fixture.ConnectionString, "inbox");
        var seed = await InboxComparisonSeed.CreateAsync(database);
        await AssertSeedCoversEveryCaseAsync(database);

        var comparisons = 0;
        var mismatches = new List<string>();
        foreach (var (user, roles) in Actors)
        {
            var context = new InboxVisibilityEvaluationContext(
                user, roles, Now, new Dictionary<string, JsonElement>());

            foreach (var (name, filter) in Filters(seed))
            {
                comparisons++;
                await CompareAsync(database, context, filter, [], 1, 50, $"{user} {name}", mismatches);
            }

            foreach (var (name, sort) in Sorts())
            {
                foreach (var (page, pageSize) in new[] { (1, 7), (3, 7), (1, 1), (4, 1), (1, 200), (2, 200), (99, 7) })
                {
                    comparisons++;
                    await CompareAsync(database, context, InboxFilter.None, sort, page, pageSize,
                        $"{user} sort {name} page {page}x{pageSize}", mismatches);
                }
            }

            // The last page, which is partial unless the total divides evenly.
            var total = (await ReferenceAsync(database, context, InboxFilter.None, [], 1, 1)).Total;
            if (total > 0)
            {
                comparisons++;
                await CompareAsync(database, context, InboxFilter.None, [], (int)((total + 6) / 7), 7,
                    $"{user} last page", mismatches);
            }
        }

        output.WriteLine($"{comparisons} comparisons over {seed.TaskCount} tasks.");
        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches.Take(20)));
        await AssertResultsReachEveryRuleAsync(database);
    }

    // Equal results prove little if every inbox is empty or no rule decided anything, so the whole
    // inboxes the reference returns must hold a task that each rule let through, and each actor's
    // must differ from the pool of active tasks of running instances that its roles alone would give.
    private static async Task AssertResultsReachEveryRuleAsync(ComparisonDatabase database)
    {
        var visible = new Dictionary<string, IReadOnlyList<ReferenceTaskStatements.Row>>(StringComparer.Ordinal);
        foreach (var (user, roles) in Actors)
        {
            var context = new InboxVisibilityEvaluationContext(user, roles, Now, new Dictionary<string, JsonElement>());
            visible[user] = (await ReferenceAsync(database, context, InboxFilter.None, [], 1, 200)).Rows;
            Assert.True(visible[user].Count < 200, "An inbox filled a whole page; raise the page size.");
        }

        Assert.All(new[] { "alice", "ALICE", "carol", "erin" }, user => Assert.NotEmpty(visible[user]));
        Assert.Contains(visible["erin"], row => row.DelegationId is not null);
        // alice's only grant comes from 'ZED', and grants match their owner exactly.
        Assert.DoesNotContain(visible["alice"], row => row.DelegationId is not null);

        await using var connection = await database.DataSource.OpenConnectionAsync();
        async Task<long> CountAsync(string user, string condition)
        {
            await using var command = new NpgsqlCommand(
                $"SELECT count(*) FROM flowbit.user_tasks t WHERE t.\"Id\" = ANY(@ids) AND ({condition})",
                connection);
            command.Parameters.AddWithValue("ids", visible[user].Select(row => row.UserTaskId).ToArray());
            return (long)(await command.ExecuteScalarAsync())!;
        }

        // A task claimed by another user that only its node's bypass flow lets through, and none
        // that a default-only, engine-only, or absent bypass would.
        Assert.True(await CountAsync("carol",
            "t.\"RequiresClaim\" AND t.\"Assignee\" IS NULL AND t.\"ClaimedBy\" = 'Yan' AND t.\"NodeId\" = 10") > 0,
            "No inbox shows a task through a claim-bypass flow.");
        Assert.Equal(0, await CountAsync("carol",
            "t.\"RequiresClaim\" AND t.\"Assignee\" IS NULL AND t.\"ClaimedBy\" = 'Yan' AND t.\"NodeId\" IN (11, 12, 13)"));
        // A task with a visibility condition that held.
        Assert.True(await CountAsync("carol", "t.\"InboxVisibilityConditionId\" IS NOT NULL") > 0,
            "No inbox shows a task whose visibility condition held.");
        // A task assigned to the actor in another letter case.
        Assert.True(await CountAsync("alice", "t.\"Assignee\" = 'Alice'") > 0,
            "No inbox shows a task assigned in another letter case.");
        // An execution with one item per actor shows one of its several open items.
        Assert.True(await CountAsync("carol",
            """
            EXISTS (SELECT 1 FROM flowbit.multi_instance_executions m
                    WHERE m."Id" = t."MultiInstanceExecutionId" AND m."OnePerActor")
            """) > 0,
            "No inbox shows an item of an execution with one item per actor.");

        // Rules hid tasks: each inbox is smaller than the active pool tasks of running instances its
        // roles alone match, or that hold no role.
        foreach (var (user, roles) in Actors)
        {
            await using var command = new NpgsqlCommand(
                """
                SELECT count(*)
                FROM flowbit.user_tasks t
                JOIN flowbit.workflow_instances w ON w."Id" = t."InstanceId"
                WHERE t."Status" = 'active' AND w."Status" = 'running' AND t."Assignee" IS NULL
                  AND (cardinality(t."Roles") = 0 OR flowbit.lower_text_array(t."Roles") && @roles)
                """,
                connection);
            command.Parameters.AddWithValue("roles", roles.Select(role => role.ToLowerInvariant()).ToArray());
            var poolByRoles = (long)(await command.ExecuteScalarAsync())!;
            Assert.True(poolByRoles > 0, $"{user}: no pool task matches the roles.");
            var visiblePool = await CountAsync(user, "t.\"Assignee\" IS NULL");
            Assert.True(visiblePool < poolByRoles,
                $"{user}: the inbox shows all {poolByRoles} pool tasks its roles match; no claim, condition, or other rule hid one.");
        }
    }

    private static async Task CompareAsync(
        ComparisonDatabase database,
        InboxVisibilityEvaluationContext context,
        InboxFilter filter,
        IReadOnlyList<InboxSortCriterion> sort,
        int page,
        int pageSize,
        string label,
        List<string> mismatches)
    {
        var expected = await ReferenceAsync(database, context, filter, sort, page, pageSize);

        await using var db = database.CreateDbContext();
        var repository = new WorkflowRuntimeRepository(db);
        var actual = await repository.ListInboxAsync(
            context,
            filter.InstanceId,
            filter.WorkflowId,
            filter.WorkflowKey,
            filter.BusinessKey,
            filter.NodeId,
            filter.NodeExternalId,
            filter.VariableFilter,
            sort,
            page,
            pageSize,
            CancellationToken.None,
            filter.DueAndPriority);

        var expectedRows = expected.Rows.Select(row => (row.UserTaskId, row.DelegationId, row.ActingFor)).ToList();
        var actualRows = actual.Items.Select(item => (item.UserTaskId, item.DelegationId, item.ActingFor)).ToList();
        if (expected.Total != actual.TotalCount || !expectedRows.SequenceEqual(actualRows))
        {
            mismatches.Add(
                $"{label}: expected {expected.Total} [{string.Join(", ", expectedRows)}], " +
                $"got {actual.TotalCount} [{string.Join(", ", actualRows)}]");
        }
    }

    private static Task<(long Total, IReadOnlyList<ReferenceTaskStatements.Row> Rows)> ReferenceAsync(
        ComparisonDatabase database,
        InboxVisibilityEvaluationContext context,
        InboxFilter filter,
        IReadOnlyList<InboxSortCriterion> sort,
        int page,
        int pageSize) =>
        ReferenceTaskStatements.ListInboxAsync(
            database.DataSource,
            context,
            filter.InstanceId,
            filter.WorkflowId,
            filter.WorkflowKey,
            filter.BusinessKey,
            filter.NodeId,
            filter.NodeExternalId,
            filter.VariableFilter,
            sort,
            page,
            pageSize,
            filter.DueAndPriority);

    private static IEnumerable<(string Name, InboxFilter Filter)> Filters(InboxComparisonSeed seed)
    {
        yield return ("no filter", InboxFilter.None);
        yield return ("instance", InboxFilter.None with { InstanceId = seed.InstanceWithManyTasks });
        yield return ("workflow version", InboxFilter.None with { WorkflowId = seed.SecondVersionId });
        yield return ("workflow key", InboxFilter.None with { WorkflowKey = InboxComparisonSeed.OtherKey });
        yield return ("business key", InboxFilter.None with { BusinessKey = "BK-3" });
        yield return ("node", InboxFilter.None with { NodeId = 10 });
        yield return ("node external id", InboxFilter.None with { NodeExternalId = "node-11" });
        foreach (var status in new[]
                 {
                     UserTaskDueStatuses.Overdue, UserTaskDueStatuses.DueSoon,
                     UserTaskDueStatuses.Upcoming, UserTaskDueStatuses.None
                 })
        {
            yield return ($"due {status}", InboxFilter.None with { DueAndPriority = Due([status]) });
        }

        yield return ("due overdue or none", InboxFilter.None with
        {
            DueAndPriority = Due([UserTaskDueStatuses.Overdue, UserTaskDueStatuses.None])
        });
        yield return ("due soon or upcoming", InboxFilter.None with
        {
            DueAndPriority = Due([UserTaskDueStatuses.DueSoon, UserTaskDueStatuses.Upcoming])
        });
        yield return ("due range", InboxFilter.None with
        {
            DueAndPriority = Due([], dueFrom: Now.AddHours(-30), dueTo: Now.AddDays(3))
        });
        yield return ("priority range", InboxFilter.None with { DueAndPriority = Due([], minPriority: 20, maxPriority: 60) });
        yield return ("priority from", InboxFilter.None with { DueAndPriority = Due([], minPriority: 50) });
        yield return ("priority to", InboxFilter.None with { DueAndPriority = Due([], maxPriority: 50) });
        yield return ("variable $eq", InboxFilter.None with { VariableFilter = Variables("""{ "region": { "$eq": "north" } }""") });
        yield return ("variable $gte", InboxFilter.None with { VariableFilter = Variables("""{ "amount": { "$gte": 500 } }""") });
        yield return ("variable $or", InboxFilter.None with
        {
            VariableFilter = Variables("""{ "$or": [ { "region": { "$eq": "south" } }, { "amount": { "$gte": 900 } } ] }""")
        });
        yield return ("variable $not", InboxFilter.None with { VariableFilter = Variables("""{ "$not": { "region": { "$eq": "north" } } }""") });
        yield return ("key, node, and priority", InboxFilter.None with
        {
            WorkflowKey = InboxComparisonSeed.Key,
            NodeId = 10,
            DueAndPriority = Due([], minPriority: 10)
        });
        yield return ("variable and due status", InboxFilter.None with
        {
            VariableFilter = Variables("""{ "amount": { "$gte": 100 } }"""),
            DueAndPriority = Due([UserTaskDueStatuses.Overdue, UserTaskDueStatuses.Upcoming])
        });
        yield return ("version and business key", InboxFilter.None with
        {
            WorkflowId = seed.FirstVersionId,
            BusinessKey = "BK-1"
        });
    }

    private static IEnumerable<(string Name, IReadOnlyList<InboxSortCriterion> Sort)> Sorts()
    {
        foreach (var field in Enum.GetValues<InboxSortField>())
        {
            foreach (var direction in Enum.GetValues<SortDirection>())
            {
                yield return ($"{field} {direction}", [new InboxSortCriterion(field, direction)]);
            }
        }

        yield return ("due then priority",
        [
            new InboxSortCriterion(InboxSortField.DueAt, SortDirection.Ascending),
            new InboxSortCriterion(InboxSortField.Priority, SortDirection.Descending)
        ]);
        yield return ("priority then task created",
        [
            new InboxSortCriterion(InboxSortField.Priority, SortDirection.Descending),
            new InboxSortCriterion(InboxSortField.TaskCreatedAt, SortDirection.Ascending)
        ]);
        yield return ("instance, due, task updated",
        [
            new InboxSortCriterion(InboxSortField.InstanceId, SortDirection.Ascending),
            new InboxSortCriterion(InboxSortField.DueAt, SortDirection.Descending),
            new InboxSortCriterion(InboxSortField.TaskUpdatedAt, SortDirection.Ascending)
        ]);
        yield return ("instance updated, task id, priority",
        [
            new InboxSortCriterion(InboxSortField.InstanceUpdatedAt, SortDirection.Descending),
            new InboxSortCriterion(InboxSortField.UserTaskId, SortDirection.Ascending),
            new InboxSortCriterion(InboxSortField.Priority, SortDirection.Ascending)
        ]);
    }

    private static InboxDueAndPriorityCriteria Due(
        string[] statuses,
        DateTimeOffset? dueFrom = null,
        DateTimeOffset? dueTo = null,
        int? minPriority = null,
        int? maxPriority = null) =>
        new(
            statuses.ToHashSet(StringComparer.Ordinal),
            dueFrom,
            dueTo,
            minPriority,
            maxPriority,
            Now,
            statuses.Any(status => status is UserTaskDueStatuses.DueSoon or UserTaskDueStatuses.Upcoming)
                ? Now.AddDays(1)
                : null);

    private static VariableFilterExpression? Variables(string json)
    {
        using var document = JsonDocument.Parse(json);
        return VariableFilterParser.Parse(document.RootElement.Clone());
    }

    // The seed must hold every case the plan lists, or equal results prove less than they seem to.
    private static async Task AssertSeedCoversEveryCaseAsync(ComparisonDatabase database)
    {
        await using var connection = await database.DataSource.OpenConnectionAsync();
        var checks = new (string Case, string Sql)[]
        {
            ("a task without roles", "SELECT count(*) FROM flowbit.user_tasks WHERE \"Status\" = 'active' AND cardinality(\"Roles\") = 0"),
            ("a task with several roles", "SELECT count(*) FROM flowbit.user_tasks WHERE \"Status\" = 'active' AND cardinality(\"Roles\") > 1"),
            ("a role in another case", "SELECT count(*) FROM flowbit.user_tasks WHERE 'FINANCE' = ANY(\"Roles\")"),
            ("assigned in another case", "SELECT count(*) FROM flowbit.user_tasks WHERE \"Assignee\" = 'Alice'"),
            ("requires assignment, unassigned", "SELECT count(*) FROM flowbit.user_tasks WHERE \"RequiresAssignment\" AND \"Assignee\" IS NULL AND \"Status\" = 'active'"),
            ("requires assignment, assigned", "SELECT count(*) FROM flowbit.user_tasks WHERE \"RequiresAssignment\" AND \"Assignee\" IS NOT NULL AND \"Status\" = 'active'"),
            ("claimed by another, requires claim, bypass node", "SELECT count(*) FROM flowbit.user_tasks WHERE \"RequiresClaim\" AND \"ClaimedBy\" = 'zed' AND \"Assignee\" IS NULL AND \"NodeId\" = 10 AND \"Status\" = 'active'"),
            ("claimed by another, requires claim, default-only bypass", "SELECT count(*) FROM flowbit.user_tasks WHERE \"RequiresClaim\" AND \"ClaimedBy\" = 'zed' AND \"Assignee\" IS NULL AND \"NodeId\" = 11 AND \"Status\" = 'active'"),
            ("claimed by another, requires claim, engine-only bypass", "SELECT count(*) FROM flowbit.user_tasks WHERE \"RequiresClaim\" AND \"ClaimedBy\" = 'zed' AND \"Assignee\" IS NULL AND \"NodeId\" = 12 AND \"Status\" = 'active'"),
            ("claimed by another without requires claim", "SELECT count(*) FROM flowbit.user_tasks WHERE NOT \"RequiresClaim\" AND \"ClaimedBy\" = 'zed' AND \"Assignee\" IS NULL AND \"Status\" = 'active'"),
            ("a grant awaiting acceptance", "SELECT count(*) FROM flowbit.user_delegations WHERE \"AcceptanceState\" = 'pending'"),
            ("a rejected grant", "SELECT count(*) FROM flowbit.user_delegations WHERE \"AcceptanceState\" = 'rejected'"),
            ("a revoked grant", "SELECT count(*) FROM flowbit.user_delegations WHERE \"RevokedAt\" IS NOT NULL"),
            ("two grants from one delegator", "SELECT count(*) FROM (SELECT 1 FROM flowbit.user_delegations GROUP BY \"Delegator\", \"Delegate\", \"WorkflowKey\" HAVING count(*) > 1) g"),
            ("a delegator in another case", "SELECT count(*) FROM flowbit.user_delegations WHERE \"Delegator\" = 'ZED'"),
            ("one item per actor, several open", "SELECT count(*) FROM (SELECT 1 FROM flowbit.user_tasks t JOIN flowbit.multi_instance_executions m ON m.\"Id\" = t.\"MultiInstanceExecutionId\" WHERE m.\"OnePerActor\" AND t.\"Status\" = 'active' GROUP BY m.\"Id\" HAVING count(*) > 2) g"),
            ("one item per actor, completed by an actor", "SELECT count(*) FROM flowbit.user_tasks t JOIN flowbit.multi_instance_executions m ON m.\"Id\" = t.\"MultiInstanceExecutionId\" WHERE m.\"OnePerActor\" AND t.\"Status\" = 'completed' AND t.\"CompletedActingFor\" IS NULL"),
            ("one item per actor, completed for a represented owner", "SELECT count(*) FROM flowbit.user_tasks t WHERE t.\"Status\" = 'completed' AND t.\"CompletedActingFor\" IS NOT NULL"),
            ("an execution without one item per actor", "SELECT count(*) FROM flowbit.multi_instance_executions WHERE NOT \"OnePerActor\""),
            ("a visibility condition on a shared alias", "SELECT count(*) FROM flowbit.user_tasks t JOIN flowbit.workflow_definition_user_task_conditions c ON c.\"Id\" = t.\"InboxVisibilityConditionId\" WHERE 'limit' = ANY(c.\"VariableNames\")"),
            ("a visibility condition on sys.actingFor", "SELECT count(*) FROM flowbit.user_tasks t JOIN flowbit.workflow_definition_user_task_conditions c ON c.\"Id\" = t.\"InboxVisibilityConditionId\" WHERE c.\"ExternalReferences\"::text ILIKE '%actingfor%'"),
            ("an active task of a completed instance", "SELECT count(*) FROM flowbit.user_tasks t JOIN flowbit.workflow_instances w ON w.\"Id\" = t.\"InstanceId\" WHERE t.\"Status\" = 'active' AND w.\"Status\" = 'completed'"),
            ("an active task of a cancelled instance", "SELECT count(*) FROM flowbit.user_tasks t JOIN flowbit.workflow_instances w ON w.\"Id\" = t.\"InstanceId\" WHERE t.\"Status\" = 'active' AND w.\"Status\" = 'cancelled'"),
            ("a pending task", "SELECT count(*) FROM flowbit.user_tasks WHERE \"Status\" = 'pending'"),
            ("a cancelled task", "SELECT count(*) FROM flowbit.user_tasks WHERE \"Status\" = 'cancelled'"),
            ("tasks with equal update times", "SELECT count(*) FROM (SELECT 1 FROM flowbit.user_tasks GROUP BY \"UpdatedAt\" HAVING count(*) > 1) g"),
            ("a task without a due time or priority", "SELECT count(*) FROM flowbit.user_tasks WHERE \"DueAt\" IS NULL AND \"Priority\" IS NULL AND \"Status\" = 'active'")
        };
        foreach (var (name, sql) in checks)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            var count = (long)(await command.ExecuteScalarAsync())!;
            Assert.True(count > 0, $"The seed has no {name}.");
        }
    }

    private sealed record InboxFilter(
        long? InstanceId,
        long? WorkflowId,
        string? WorkflowKey,
        string? BusinessKey,
        int? NodeId,
        string? NodeExternalId,
        VariableFilterExpression? VariableFilter,
        InboxDueAndPriorityCriteria? DueAndPriority)
    {
        public static InboxFilter None { get; } = new(null, null, null, null, null, null, null, null);
    }

    /// <summary>Rows for the comparison, inserted directly; see the class remarks.</summary>
    internal sealed class InboxComparisonSeed
    {
        public const string Key = "cmp-a";
        public const string OtherKey = "cmp-b";

        public long FirstVersionId { get; private init; }
        public long SecondVersionId { get; private init; }
        public long InstanceWithManyTasks { get; private init; }
        public int TaskCount { get; private init; }

        public static async Task<InboxComparisonSeed> CreateAsync(ComparisonDatabase database)
        {
            var random = new Random(20261209);
            await using var db = database.CreateDbContext();

            // A shared value that a visibility condition reads through its alias.
            await using (var sharedTransaction = await db.Database.BeginTransactionAsync())
            {
                await new SharedVariableRepository(db).CreateAsync(
                    new SharedVariableCreateCommand(
                        "cmp.limit", "number", IsArray: false, Nullable: false, Validation: null, Description: null,
                        HasValue: true, JsonSerializer.SerializeToElement(150),
                        new SharedVariableCallerRecord(SharedVariableCallerKinds.System, "inbox-comparison", [], null),
                        SharedVariableSources.System, RequestId: null, RequestFingerprint: null, Reason: null),
                    CancellationToken.None);
                await sharedTransaction.CommitAsync();
            }

            var sharedVariableId = await db.SharedVariables.Where(variable => variable.Key == "cmp.limit")
                .Select(variable => variable.Id).SingleAsync();

            var definitions = new[]
            {
                await AddDefinitionAsync(db, Key, 1, sharedVariableId),
                await AddDefinitionAsync(db, Key, 2, sharedVariableId),
                await AddDefinitionAsync(db, OtherKey, 1, sharedVariableId)
            };

            // An instance's business key references its family's claim.
            foreach (var key in new[] { Key, OtherKey })
            {
                for (var index = 0; index < 7; index++)
                {
                    db.WorkflowBusinessKeyClaims.Add(new WorkflowBusinessKeyClaimEntity
                    {
                        WorkflowKey = key,
                        BusinessKey = $"BK-{index}"
                    });
                }
            }

            await db.SaveChangesAsync();

            var owners = new string?[] { null, "alice", "Alice", "zed", "bob", "erin", "Yan", "carol" };
            var claimants = new string?[] { null, "alice", "zed", "Yan", "carol", "ALICE" };
            var roleSets = new[]
            {
                Array.Empty<string>(), ["Finance"], ["FINANCE", "Clerk"], ["Manager", "Board"], ["Ops"], ["Board"]
            };
            var instanceStatuses = new[] { "running", "running", "running", "running", "completed", "cancelled" };
            var taskStatuses = new[] { "active", "active", "active", "active", "active", "pending", "completed", "cancelled" };
            var baseTime = Now.AddDays(-20);
            var taskCount = 0;
            long instanceWithManyTasks = 0;
            var manyTasks = 0;
            var conditionAssignments = new List<(UserTaskEntity Task, long ConditionId)>();

            for (var instanceIndex = 0; instanceIndex < 60; instanceIndex++)
            {
                var definition = definitions[instanceIndex % definitions.Length];
                var instance = new WorkflowInstanceEntity
                {
                    WorkflowDefinitionId = definition.Entity.Id,
                    WorkflowKey = definition.Entity.WorkflowKey,
                    BusinessKey = $"BK-{instanceIndex % 7}",
                    Status = instanceStatuses[instanceIndex % instanceStatuses.Length],
                    StartedBy = "seed",
                    CreatedAt = baseTime.AddMinutes(instanceIndex * 7 % 23),
                    UpdatedAt = baseTime.AddMinutes(instanceIndex * 11 % 29)
                };
                db.WorkflowInstances.Add(instance);
                await db.SaveChangesAsync();
                var token = new ExecutionTokenEntity
                {
                    InstanceId = instance.Id,
                    NodeId = 10,
                    NodeName = "Node 10",
                    NodeType = "userTask",
                    Status = ExecutionTokenStatuses.Active
                };
                db.ExecutionTokens.Add(token);
                await db.SaveChangesAsync();

                // Variables, written to the history; the trigger projects the current values.
                if (instanceIndex % 4 != 3)
                {
                    db.InstanceVariables.Add(Variable(instance.Id, "amount", instanceIndex * 97 % 1000));
                }

                if (instanceIndex % 3 != 2)
                {
                    db.InstanceVariables.Add(Variable(instance.Id, "region", instanceIndex % 2 == 0 ? "north" : "south"));
                }

                db.InstanceVariables.Add(Variable(instance.Id, "approver", Actors[instanceIndex % Actors.Length].User));
                await db.SaveChangesAsync();

                MultiInstanceExecutionEntity? execution = null;
                if (instanceIndex % 4 is 0 or 1)
                {
                    execution = new MultiInstanceExecutionEntity
                    {
                        InstanceId = instance.Id,
                        TokenId = token.Id,
                        NodeId = 10,
                        Mode = "parallel",
                        Source = "cardinality",
                        OnePerActor = instanceIndex % 4 == 0,
                        ResultVariable = "results",
                        TotalCount = 6
                    };
                    db.MultiInstanceExecutions.Add(execution);
                    await db.SaveChangesAsync();
                }

                var tasksHere = 4 + instanceIndex % 6;
                for (var taskIndex = 0; taskIndex < tasksHere; taskIndex++)
                {
                    var nodeId = 10 + random.Next(4);
                    var status = taskStatuses[random.Next(taskStatuses.Length)];
                    var assignee = owners[random.Next(owners.Length)];
                    var claimedBy = assignee is null ? claimants[random.Next(claimants.Length)] : null;
                    var condition = random.Next(10) switch
                    {
                        < 4 => (long?)null,
                        var kind => definition.ConditionIds[(kind - 4) % definition.ConditionIds.Count]
                    };
                    // A few update times repeat, so ties fall to the task id.
                    var updatedAt = baseTime.AddMinutes(random.Next(400) / 3 * 3);
                    var task = new UserTaskEntity
                    {
                        InstanceId = instance.Id,
                        TokenId = token.Id,
                        NodeId = nodeId,
                        NodeName = $"Node {nodeId}",
                        NodeExternalId = $"NODE-{nodeId}",
                        Roles = [.. roleSets[random.Next(roleSets.Length)]],
                        RequiresClaim = random.Next(2) == 0,
                        RequiresAssignment = random.Next(5) == 0,
                        Status = status,
                        Assignee = assignee,
                        ClaimedBy = claimedBy,
                        CreatedAt = updatedAt.AddMinutes(-random.Next(60)),
                        UpdatedAt = updatedAt,
                        DueAt = random.Next(5) switch
                        {
                            0 => null,
                            1 => Now.AddDays(-2),
                            2 => Now.AddHours(6),
                            3 => Now.AddDays(4),
                            _ => Now.AddHours(-1)
                        },
                        Priority = random.Next(5) switch { 0 => null, 1 => 10, 2 => 50, 3 => 90, _ => 50 },
                        MultiInstanceExecutionId = execution?.Id,
                        ItemIndex = execution is null ? null : taskIndex
                    };
                    if (status == "completed")
                    {
                        // An actor completed it, or a delegate completed it for the represented owner.
                        task.CompletedBy = Actors[random.Next(Actors.Length)].User;
                        task.CompletedActingFor = random.Next(3) == 0 ? "zed" : null;
                        task.CompletedAt = updatedAt;
                    }

                    db.UserTasks.Add(task);
                    if (condition is long conditionId)
                    {
                        conditionAssignments.Add((task, conditionId));
                    }
                    taskCount++;
                }

                await db.SaveChangesAsync();
                if (tasksHere > manyTasks && instance.Status == "running")
                {
                    manyTasks = tasksHere;
                    instanceWithManyTasks = instance.Id;
                }
            }

            // Fixed cases on one running instance without visibility conditions, so each claim rule
            // decides at least one task whatever the generator drew: the bypass of node 10 shows a
            // task claimed by another user, while the default-only, engine-only, and absent bypasses
            // of nodes 11 to 13 hide theirs.
            var caseInstance = new WorkflowInstanceEntity
            {
                WorkflowDefinitionId = definitions[0].Entity.Id,
                WorkflowKey = Key,
                BusinessKey = "BK-0",
                Status = "running",
                CreatedAt = baseTime,
                UpdatedAt = baseTime
            };
            db.WorkflowInstances.Add(caseInstance);
            await db.SaveChangesAsync();
            var caseToken = new ExecutionTokenEntity
            {
                InstanceId = caseInstance.Id, NodeId = 10, NodeName = "Node 10", NodeType = "userTask",
                Status = ExecutionTokenStatuses.Active
            };
            db.ExecutionTokens.Add(caseToken);
            await db.SaveChangesAsync();
            for (var nodeId = 10; nodeId <= 13; nodeId++)
            {
                foreach (var requiresClaim in new[] { true, false })
                {
                    db.UserTasks.Add(new UserTaskEntity
                    {
                        InstanceId = caseInstance.Id,
                        TokenId = caseToken.Id,
                        NodeId = nodeId,
                        NodeName = $"Node {nodeId}",
                        NodeExternalId = $"NODE-{nodeId}",
                        Roles = ["Board"],
                        RequiresClaim = requiresClaim,
                        Status = "active",
                        ClaimedBy = "Yan",
                        CreatedAt = baseTime.AddMinutes(nodeId),
                        UpdatedAt = baseTime.AddMinutes(nodeId)
                    });
                    taskCount++;
                }
            }

            db.UserTasks.Add(new UserTaskEntity
            {
                InstanceId = caseInstance.Id,
                TokenId = caseToken.Id,
                NodeId = 13,
                NodeName = "Node 13",
                Roles = ["Finance"],
                Status = "active",
                Assignee = "Alice",
                CreatedAt = baseTime,
                UpdatedAt = baseTime
            });
            taskCount++;
            await db.SaveChangesAsync();

            // An insert trigger copies the condition of the task's node, so each task gets its
            // condition afterwards; any task may then hold any of its version's conditions.
            await db.Database.ExecuteSqlRawAsync(
                """
                UPDATE flowbit.user_tasks AS task
                   SET "InboxVisibilityConditionId" = assigned.condition_id
                  FROM unnest({0}::bigint[], {1}::bigint[]) AS assigned(task_id, condition_id)
                 WHERE task."Id" = assigned.task_id
                """,
                conditionAssignments.Select(item => item.Task.Id).ToArray(),
                conditionAssignments.Select(item => item.ConditionId).ToArray());

            AddDelegations(db);
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("ANALYZE");
            return new InboxComparisonSeed
            {
                FirstVersionId = definitions[0].Entity.Id,
                SecondVersionId = definitions[1].Entity.Id,
                InstanceWithManyTasks = instanceWithManyTasks,
                TaskCount = taskCount
            };
        }

        private static void AddDelegations(AppDbContext db)
        {
            // Grants to erin and others: valid, newer, for another family, revoked, not yet
            // valid, expired, awaiting acceptance, rejected, and from a delegator in another case.
            var grants = new (string Delegator, string Delegate, string Key, int FromDays, int UntilDays, string State, bool Revoked)[]
            {
                ("zed", "erin", Key, -10, 10, UserDelegationAcceptanceStates.NotRequired, false),
                ("zed", "erin", Key, -5, 10, UserDelegationAcceptanceStates.Accepted, false),
                ("Yan", "erin", OtherKey, -3, 3, UserDelegationAcceptanceStates.Accepted, false),
                ("Yan", "erin", Key, -3, 3, UserDelegationAcceptanceStates.NotRequired, true),
                ("bob", "erin", Key, 1, 5, UserDelegationAcceptanceStates.NotRequired, false),
                ("bob", "erin", OtherKey, -9, -1, UserDelegationAcceptanceStates.NotRequired, false),
                ("carol", "erin", Key, -2, 2, UserDelegationAcceptanceStates.Pending, false),
                ("alice", "erin", Key, -2, 2, UserDelegationAcceptanceStates.Rejected, false),
                ("ZED", "alice", Key, -2, 2, UserDelegationAcceptanceStates.NotRequired, false),
                ("zed", "bob", OtherKey, -2, 2, UserDelegationAcceptanceStates.Accepted, false),
                ("Alice", "dave", Key, -2, 2, UserDelegationAcceptanceStates.NotRequired, false),
                ("alice", "dave", OtherKey, -2, 2, UserDelegationAcceptanceStates.NotRequired, false),
                ("carol", "zed", Key, -2, 2, UserDelegationAcceptanceStates.Accepted, false)
            };
            foreach (var grant in grants)
            {
                db.UserDelegations.Add(new UserDelegationEntity
                {
                    Delegator = grant.Delegator,
                    Delegate = grant.Delegate,
                    WorkflowKey = grant.Key,
                    ValidFrom = Now.AddDays(grant.FromDays),
                    ValidUntil = Now.AddDays(grant.UntilDays),
                    RequiresAcceptance = grant.State != UserDelegationAcceptanceStates.NotRequired,
                    AcceptanceState = grant.State,
                    CreatedBy = grant.Delegator,
                    CreatedAt = Now.AddDays(grant.FromDays),
                    DecisionAt = grant.State is UserDelegationAcceptanceStates.Accepted or UserDelegationAcceptanceStates.Rejected
                        ? Now.AddDays(grant.FromDays)
                        : null,
                    DecisionBy = grant.State is UserDelegationAcceptanceStates.Accepted or UserDelegationAcceptanceStates.Rejected
                        ? grant.Delegate
                        : null,
                    RevokedAt = grant.Revoked ? Now.AddDays(-1) : null,
                    RevokedBy = grant.Revoked ? grant.Delegator : null,
                    UpdatedAt = Now.AddDays(grant.FromDays)
                });
            }
        }

        private static InstanceVariableEntity Variable(long instanceId, string name, object value) => new()
        {
            InstanceId = instanceId,
            VariableName = name,
            ValueJson = JsonSerializer.SerializeToDocument(value),
            SetBy = "seed",
            SetAt = Now.AddDays(-20)
        };

        private static async Task<(WorkflowDefinitionEntity Entity, IReadOnlyList<long> ConditionIds)> AddDefinitionAsync(
            AppDbContext db,
            string key,
            int version,
            long sharedVariableId)
        {
            var model = new WorkflowModel
            {
                Id = key,
                Name = $"Comparison {key} v{version}",
                Variables =
                [
                    new VariableModel { Id = 1, Name = "amount", DataType = "number", Nullable = true },
                    new VariableModel { Id = 2, Name = "region", DataType = "string", Nullable = true },
                    new VariableModel { Id = 3, Name = "approver", DataType = "string", Nullable = true },
                    new VariableModel
                    {
                        Id = 4, Name = "limit", DataType = "number", Scope = "shared", SharedKey = "cmp.limit", Access = "read"
                    }
                ],
                FlowNodes =
                [
                    new FlowNodeModel { Id = 10, Name = "Node 10", Type = "userTask" },
                    new FlowNodeModel { Id = 11, Name = "Node 11", Type = "userTask" },
                    new FlowNodeModel { Id = 12, Name = "Node 12", Type = "userTask" },
                    new FlowNodeModel { Id = 13, Name = "Node 13", Type = "userTask" },
                    new FlowNodeModel { Id = 20, Name = "End", Type = "endEvent" }
                ],
                SequenceFlows =
                [
                    // Node 10: a selectable, non-default flow that may be taken without the claim.
                    new SequenceFlowModel { Id = 1001, Name = "Bypass", SourceRef = 10, TargetRef = 20, CanActWithoutClaim = true },
                    new SequenceFlowModel { Id = 1002, Name = "Plain", SourceRef = 10, TargetRef = 20 },
                    // Node 11: only its default flow may be taken without the claim.
                    new SequenceFlowModel { Id = 1101, Name = "Default", SourceRef = 11, TargetRef = 20, IsDefault = true, CanActWithoutClaim = true },
                    // Node 12: only an engine-only flow may.
                    new SequenceFlowModel { Id = 1201, Name = "Engine", SourceRef = 12, TargetRef = 20, IsSelectable = false, CanActWithoutClaim = true },
                    // Node 13: none.
                    new SequenceFlowModel { Id = 1301, Name = "Done", SourceRef = 13, TargetRef = 20 }
                ]
            };
            var entity = new WorkflowDefinitionEntity
            {
                Name = model.Name,
                WorkflowKey = key,
                Version = version,
                Definition = model,
                IsPublished = true,
                IsDefault = false
            };
            db.WorkflowDefinitions.Add(entity);
            await db.SaveChangesAsync();
            db.Add(new WorkflowDefinitionSharedVariableBindingEntity
            {
                WorkflowDefinitionId = entity.Id,
                SharedVariableId = sharedVariableId,
                Alias = "limit",
                SharedKey = "cmp.limit",
                Access = "read"
            });

            // True, false, a missing variable, sys.user, sys.actingFor, and a shared alias.
            var conditions = new[]
            {
                "[amount] >= 0",
                "[amount] < 0",
                "[region] == 'north'",
                "[sys.user] == [approver]",
                "[sys.actingFor] == 'zed' or [approver] == 'carol'",
                "[limit] > 100 and [amount] > 300"
            };
            var ids = new List<long>();
            foreach (var condition in conditions)
            {
                var compiled = InboxVisibilityConditionCompiler.Compile(condition, model)!;
                // A version holds one condition for each node; tasks of any node may point at any
                // of them here, because the statements read the condition by its id.
                var row = new WorkflowDefinitionUserTaskConditionEntity
                {
                    WorkflowDefinitionId = entity.Id,
                    NodeId = 30 + ids.Count,
                    NodeName = $"Node {30 + ids.Count}",
                    ProgramVersion = compiled.ProgramVersion,
                    ProgramJson = JsonDocument.Parse(compiled.Program.GetRawText()),
                    VariableNames = [.. compiled.VariableNames],
                    ExternalReferences = [.. compiled.ExternalReferences],
                    SemanticFingerprint = compiled.SemanticFingerprint
                };
                db.Add(row);
                await db.SaveChangesAsync();
                ids.Add(row.Id);
            }

            return (entity, ids);
        }
    }
}

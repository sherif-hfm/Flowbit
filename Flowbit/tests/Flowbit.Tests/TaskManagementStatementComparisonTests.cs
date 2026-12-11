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
/// Task management's statements of PERF-01 phase 2, which decide the manager-role check once for
/// each definition version, against the statements they replaced
/// (<see cref="ReferenceTaskStatements.ListManageableAsync"/>): the same total and the same task
/// ids in the same order for every generated caller, filter, status, and page. Task distribution,
/// whose multi-instance condition changed with them, is compared with
/// <see cref="ReferenceTaskStatements.ListDistributableAsync"/> on the same data.
/// </summary>
[Collection(PostgresApiCollection.Name)]
public sealed class TaskManagementStatementComparisonTests(PostgresApiFixture fixture, ITestOutputHelper output)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private static readonly string[][] Callers =
    [
        ["Manager"],
        ["manager", "Ops"],
        ["Ops"],
        ["Auditor"],
        []
    ];

    [Fact]
    public async Task TheNewTaskManagementStatementsReturnWhatTheReplacedStatementsReturned()
    {
        await using var database = await ComparisonDatabase.CreateAsync(fixture.ConnectionString, "manage");
        var seed = await SeedAsync(database);
        await AssertSeedCoversEveryCaseAsync(database);

        var comparisons = 0;
        var mismatches = new List<string>();
        foreach (var roles in Callers)
        {
            foreach (var status in new string?[] { null, "active", "pending", "open" })
            {
                foreach (var (name, filter) in Filters(seed))
                {
                    foreach (var (page, pageSize) in new[] { (1, 50), (2, 5), (1, 200), (40, 5) })
                    {
                        comparisons++;
                        var expected = await ReferenceTaskStatements.ListManageableAsync(
                            database.DataSource, roles, filter.TaskId, filter.InstanceId, filter.WorkflowId,
                            filter.WorkflowKey, filter.BusinessKey, filter.NodeId, filter.NodeExternalId,
                            filter.Owner, filter.Ownership, filter.VariableFilter, page, pageSize, status);
                        await using var db = database.CreateDbContext();
                        var actual = await new WorkflowRuntimeRepository(db).ListManageableUserTasksAsync(
                            roles, filter.TaskId, filter.InstanceId, filter.WorkflowId, filter.WorkflowKey,
                            filter.BusinessKey, filter.NodeId, filter.NodeExternalId, filter.Owner, filter.Ownership,
                            filter.VariableFilter, page, pageSize, CancellationToken.None, status);
                        var actualIds = actual.Items.Select(item => item.UserTaskId).ToList();
                        if (expected.Total != actual.TotalCount || !expected.TaskIds.SequenceEqual(actualIds))
                        {
                            mismatches.Add(
                                $"[{string.Join(",", roles)}] {status ?? "default"} {name} page {page}x{pageSize}: " +
                                $"expected {expected.Total} [{string.Join(", ", expected.TaskIds)}], " +
                                $"got {actual.TotalCount} [{string.Join(", ", actualIds)}]");
                        }
                    }
                }
            }
        }

        // Task distribution shares the multi-instance condition; its family takes the place of roles.
        foreach (var workflowKey in new[] { "tm-a", "tm-b", "tm-missing" })
        {
            foreach (var (name, filter) in Filters(seed).Where(item => item.Filter.WorkflowKey is null))
            {
                foreach (var (page, pageSize) in new[] { (1, 50), (2, 5), (1, 200), (40, 5) })
                {
                    comparisons++;
                    var expected = await ReferenceTaskStatements.ListDistributableAsync(
                        database.DataSource, workflowKey, filter.TaskId, filter.InstanceId, filter.WorkflowId,
                        filter.BusinessKey, filter.NodeId, filter.NodeExternalId, filter.Owner, filter.Ownership,
                        filter.VariableFilter, includeVariables: false, page, pageSize);
                    await using var db = database.CreateDbContext();
                    var actual = await new WorkflowRuntimeRepository(db).ListDistributableUserTasksAsync(
                        workflowKey, filter.TaskId, filter.InstanceId, filter.WorkflowId, filter.BusinessKey,
                        filter.NodeId, filter.NodeExternalId, filter.Owner, filter.Ownership, filter.VariableFilter,
                        includeVariables: false, page, pageSize, CancellationToken.None);
                    var actualIds = actual.Items.Select(item => item.UserTaskId).ToList();
                    if (expected.Total != actual.TotalCount || !expected.TaskIds.SequenceEqual(actualIds))
                    {
                        mismatches.Add(
                            $"distribution {workflowKey} {name} page {page}x{pageSize}: " +
                            $"expected {expected.Total} [{string.Join(", ", expected.TaskIds)}], " +
                            $"got {actual.TotalCount} [{string.Join(", ", actualIds)}]");
                    }
                }
            }
        }

        output.WriteLine($"{comparisons} comparisons over {seed.TaskCount} tasks.");
        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches.Take(20)));
        Assert.True((await ReferenceTaskStatements.ListDistributableAsync(database.DataSource, "tm-a", null, null, null,
            null, null, null, null, null, null, false, 1, 1)).Total > 0);

        // The roles decided something: the assignment and the role-management lists each admit
        // tasks, a role in neither admits none, and open work holds more than active work.
        async Task<long> TotalAsync(string[] roles, string? status) =>
            (await ReferenceTaskStatements.ListManageableAsync(database.DataSource, roles, null, null, null, null,
                null, null, null, null, null, null, 1, 1, status)).Total;
        var assignActive = await TotalAsync(["Manager"], "active");
        var manageRolesPending = await TotalAsync(["Ops"], "pending");
        Assert.True(assignActive > 0 && manageRolesPending > 0, $"{assignActive} {manageRolesPending}");
        Assert.Equal(0, await TotalAsync(["Auditor"], "open"));
        Assert.True(await TotalAsync(["manager", "Ops"], "open") > await TotalAsync(["manager", "Ops"], "active"));
    }

    private static IEnumerable<(string Name, ManageFilter Filter)> Filters(Seed seed)
    {
        yield return ("no filter", ManageFilter.None);
        yield return ("task", ManageFilter.None with { TaskId = seed.SomeTaskId });
        yield return ("instance", ManageFilter.None with { InstanceId = seed.SomeInstanceId });
        yield return ("workflow version", ManageFilter.None with { WorkflowId = seed.SomeDefinitionId });
        yield return ("workflow key", ManageFilter.None with { WorkflowKey = "tm-b" });
        yield return ("business key", ManageFilter.None with { BusinessKey = "TM-2" });
        yield return ("node", ManageFilter.None with { NodeId = 21 });
        yield return ("node external id", ManageFilter.None with { NodeExternalId = "task-22" });
        yield return ("owner", ManageFilter.None with { Owner = "ZED" });
        yield return ("assigned", ManageFilter.None with { Ownership = UserTaskOwnershipKinds.Assigned });
        yield return ("claimed", ManageFilter.None with { Ownership = UserTaskOwnershipKinds.Claimed });
        yield return ("unassigned", ManageFilter.None with { Ownership = UserTaskOwnershipKinds.Unassigned });
        yield return ("variable", ManageFilter.None with { VariableFilter = Variables("""{ "amount": { "$gte": 400 } }""") });
        yield return ("owner and variable", ManageFilter.None with
        {
            Owner = "alice",
            VariableFilter = Variables("""{ "$or": [ { "region": { "$eq": "north" } }, { "amount": { "$lt": 200 } } ] }""")
        });
        yield return ("key and claimed", ManageFilter.None with
        {
            WorkflowKey = "tm-a",
            Ownership = UserTaskOwnershipKinds.Claimed
        });
    }

    private static VariableFilterExpression? Variables(string json)
    {
        using var document = JsonDocument.Parse(json);
        return VariableFilterParser.Parse(document.RootElement.Clone());
    }

    private static async Task AssertSeedCoversEveryCaseAsync(ComparisonDatabase database)
    {
        await using var connection = await database.DataSource.OpenConnectionAsync();
        var checks = new (string Case, string Sql)[]
        {
            ("a version with assignment roles only", "SELECT count(*) FROM flowbit.workflow_definitions WHERE (CASE WHEN jsonb_typeof(\"Definition\"->'taskAssignmentRoles') = 'array' THEN jsonb_array_length(\"Definition\"->'taskAssignmentRoles') ELSE -1 END) > 0 AND (CASE WHEN jsonb_typeof(\"Definition\"->'taskRoleManagementRoles') = 'array' THEN jsonb_array_length(\"Definition\"->'taskRoleManagementRoles') ELSE -1 END) = 0"),
            ("a version with role-management roles only", "SELECT count(*) FROM flowbit.workflow_definitions WHERE (CASE WHEN jsonb_typeof(\"Definition\"->'taskAssignmentRoles') = 'array' THEN jsonb_array_length(\"Definition\"->'taskAssignmentRoles') ELSE -1 END) = 0 AND (CASE WHEN jsonb_typeof(\"Definition\"->'taskRoleManagementRoles') = 'array' THEN jsonb_array_length(\"Definition\"->'taskRoleManagementRoles') ELSE -1 END) > 0"),
            ("a version with both", "SELECT count(*) FROM flowbit.workflow_definitions WHERE (CASE WHEN jsonb_typeof(\"Definition\"->'taskAssignmentRoles') = 'array' THEN jsonb_array_length(\"Definition\"->'taskAssignmentRoles') ELSE -1 END) > 0 AND (CASE WHEN jsonb_typeof(\"Definition\"->'taskRoleManagementRoles') = 'array' THEN jsonb_array_length(\"Definition\"->'taskRoleManagementRoles') ELSE -1 END) > 0"),
            ("a version without either list", "SELECT count(*) FROM flowbit.workflow_definitions WHERE NOT \"Definition\" ? 'taskAssignmentRoles' AND NOT \"Definition\" ? 'taskRoleManagementRoles'"),
            ("a version with lists that are not arrays", "SELECT count(*) FROM flowbit.workflow_definitions WHERE jsonb_typeof(\"Definition\"->'taskAssignmentRoles') = 'string' AND jsonb_typeof(\"Definition\"->'taskRoleManagementRoles') = 'string'"),
            ("a pending task", "SELECT count(*) FROM flowbit.user_tasks WHERE \"Status\" = 'pending'"),
            ("an active task on an inactive token", "SELECT count(*) FROM flowbit.user_tasks t JOIN flowbit.execution_tokens k ON k.\"Id\" = t.\"TokenId\" WHERE t.\"Status\" = 'active' AND k.\"Status\" <> 'active'"),
            ("an active task of a finished execution", "SELECT count(*) FROM flowbit.user_tasks t JOIN flowbit.multi_instance_executions m ON m.\"Id\" = t.\"MultiInstanceExecutionId\" WHERE t.\"Status\" = 'active' AND m.\"Status\" <> 'active'"),
            ("an active task of a completed instance", "SELECT count(*) FROM flowbit.user_tasks t JOIN flowbit.workflow_instances w ON w.\"Id\" = t.\"InstanceId\" WHERE t.\"Status\" = 'active' AND w.\"Status\" <> 'running'"),
            ("a claimed task", "SELECT count(*) FROM flowbit.user_tasks WHERE \"Assignee\" IS NULL AND \"ClaimedBy\" IS NOT NULL"),
            ("tasks with equal update times", "SELECT count(*) FROM (SELECT 1 FROM flowbit.user_tasks GROUP BY \"UpdatedAt\" HAVING count(*) > 1) g")
        };
        foreach (var (name, sql) in checks)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            Assert.True((long)(await command.ExecuteScalarAsync())! > 0, $"The seed has no {name}.");
        }
    }

    private static async Task<Seed> SeedAsync(ComparisonDatabase database)
    {
        var random = new Random(20261210);
        await using var db = database.CreateDbContext();
        var lists = new (string Key, string[] Assign, string[] ManageRoles)[]
        {
            ("tm-a", ["Manager"], []),
            ("tm-a", [], ["MANAGER"]),
            ("tm-b", ["manager"], ["Ops"]),
            ("tm-b", ["Clerk"], ["Clerk"]),
            ("tm-a", ["Manager"], ["Manager"]),
            ("tm-b", ["Manager"], ["Ops"])
        };
        var definitions = new List<WorkflowDefinitionEntity>();
        for (var index = 0; index < lists.Length; index++)
        {
            var (key, assign, manageRoles) = lists[index];
            var model = new WorkflowModel
            {
                Id = key,
                Name = $"Task management {key} {index}",
                TaskAssignmentRoles = [.. assign],
                TaskRoleManagementRoles = [.. manageRoles],
                Variables =
                [
                    new VariableModel { Id = 1, Name = "amount", DataType = "number", Nullable = true },
                    new VariableModel { Id = 2, Name = "region", DataType = "string", Nullable = true }
                ],
                FlowNodes =
                [
                    new FlowNodeModel { Id = 21, Name = "Task 21", Type = "userTask" },
                    new FlowNodeModel { Id = 22, Name = "Task 22", Type = "userTask" }
                ]
            };
            var definition = new WorkflowDefinitionEntity
            {
                Name = model.Name, WorkflowKey = key, Version = index + 1, Definition = model, IsPublished = true
            };
            db.WorkflowDefinitions.Add(definition);
            definitions.Add(definition);
        }

        // An instance's business key references its family's claim.
        foreach (var key in new[] { "tm-a", "tm-b" })
        {
            for (var index = 0; index < 5; index++)
            {
                db.WorkflowBusinessKeyClaims.Add(new WorkflowBusinessKeyClaimEntity { WorkflowKey = key, BusinessKey = $"TM-{index}" });
            }
        }

        await db.SaveChangesAsync();
        // A version without either list, and one whose lists are not arrays: both count as no role.
        await db.Database.ExecuteSqlRawAsync(
            """
            UPDATE flowbit.workflow_definitions
               SET "Definition" = "Definition" - 'taskAssignmentRoles' - 'taskRoleManagementRoles'
             WHERE "Id" = {0}
            """,
            definitions[4].Id);
        await db.Database.ExecuteSqlRawAsync(
            """
            UPDATE flowbit.workflow_definitions
               SET "Definition" = jsonb_set(jsonb_set("Definition", '{{taskAssignmentRoles}}', '"Manager"'),
                                            '{{taskRoleManagementRoles}}', '"Ops"')
             WHERE "Id" = {0}
            """,
            definitions[5].Id);

        var owners = new[] { "alice", "Alice", "zed", "bob" };
        var taskStatuses = new[] { "active", "active", "active", "pending", "pending", "completed", "cancelled" };
        var instanceStatuses = new[] { "running", "running", "running", "completed", "cancelled" };
        var baseTime = Now.AddDays(-10);
        var taskCount = 0;
        long someTaskId = 0, someInstanceId = 0;
        for (var instanceIndex = 0; instanceIndex < 48; instanceIndex++)
        {
            var definition = definitions[instanceIndex % definitions.Count];
            var instance = new WorkflowInstanceEntity
            {
                WorkflowDefinitionId = definition.Id,
                WorkflowKey = definition.WorkflowKey,
                BusinessKey = $"TM-{instanceIndex % 5}",
                Status = instanceStatuses[instanceIndex % instanceStatuses.Length],
                CreatedAt = baseTime,
                UpdatedAt = baseTime
            };
            db.WorkflowInstances.Add(instance);
            await db.SaveChangesAsync();
            var tokens = new[]
            {
                new ExecutionTokenEntity
                {
                    InstanceId = instance.Id, NodeId = 21, NodeName = "Task 21", NodeType = "userTask",
                    Status = ExecutionTokenStatuses.Active
                },
                new ExecutionTokenEntity
                {
                    InstanceId = instance.Id, NodeId = 22, NodeName = "Task 22", NodeType = "userTask",
                    Status = ExecutionTokenStatuses.Completed
                }
            };
            db.ExecutionTokens.AddRange(tokens);
            await db.SaveChangesAsync();
            db.InstanceVariables.Add(Variable(instance.Id, "amount", instanceIndex * 53 % 700));
            if (instanceIndex % 3 != 0)
            {
                db.InstanceVariables.Add(Variable(instance.Id, "region", instanceIndex % 2 == 0 ? "north" : "south"));
            }

            var execution = instanceIndex % 4 == 0
                ? new MultiInstanceExecutionEntity
                {
                    InstanceId = instance.Id, TokenId = tokens[0].Id, NodeId = 21, Mode = "parallel",
                    Source = "cardinality", ResultVariable = "results", TotalCount = 4,
                    Status = instanceIndex % 8 == 0
                        ? MultiInstanceExecutionStatuses.Active
                        : MultiInstanceExecutionStatuses.Completed
                }
                : null;
            if (execution is not null)
            {
                db.MultiInstanceExecutions.Add(execution);
            }

            await db.SaveChangesAsync();
            for (var taskIndex = 0; taskIndex < 5; taskIndex++)
            {
                var assignee = random.Next(3) == 0 ? owners[random.Next(owners.Length)] : null;
                var updatedAt = baseTime.AddMinutes(random.Next(90) / 2 * 2);
                var task = new UserTaskEntity
                {
                    InstanceId = instance.Id,
                    TokenId = tokens[random.Next(5) == 0 ? 1 : 0].Id,
                    NodeId = 21 + taskIndex % 2,
                    NodeName = $"Task {21 + taskIndex % 2}",
                    NodeExternalId = $"TASK-{21 + taskIndex % 2}",
                    Roles = ["Clerk"],
                    Status = taskStatuses[random.Next(taskStatuses.Length)],
                    Assignee = assignee,
                    ClaimedBy = assignee is null && random.Next(2) == 0 ? owners[random.Next(owners.Length)] : null,
                    CreatedAt = updatedAt,
                    UpdatedAt = updatedAt,
                    MultiInstanceExecutionId = execution?.Id,
                    ItemIndex = execution is null ? null : taskIndex
                };
                db.UserTasks.Add(task);
                taskCount++;
                await db.SaveChangesAsync();
                if (someTaskId == 0 && task.Status == "active" && instance.Status == "running")
                {
                    someTaskId = task.Id;
                    someInstanceId = instance.Id;
                }
            }
        }

        await db.Database.ExecuteSqlRawAsync("ANALYZE");
        return new Seed(definitions[2].Id, someInstanceId, someTaskId, taskCount);
    }

    private static InstanceVariableEntity Variable(long instanceId, string name, object value) => new()
    {
        InstanceId = instanceId,
        VariableName = name,
        ValueJson = JsonSerializer.SerializeToDocument(value),
        SetBy = "seed",
        SetAt = Now.AddDays(-10)
    };

    private sealed record Seed(long SomeDefinitionId, long SomeInstanceId, long SomeTaskId, int TaskCount);

    private sealed record ManageFilter(
        long? TaskId,
        long? InstanceId,
        long? WorkflowId,
        string? WorkflowKey,
        string? BusinessKey,
        int? NodeId,
        string? NodeExternalId,
        string? Owner,
        string? Ownership,
        VariableFilterExpression? VariableFilter)
    {
        public static ManageFilter None { get; } = new(null, null, null, null, null, null, null, null, null, null);
    }
}

using System.Text;
using Npgsql;
using Flowbit.Infrastructure.Entities;
using Flowbit.Infrastructure.Repositories;
using Flowbit.Service.Models;
using Flowbit.Service.Services;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;

namespace Flowbit.Tests;

/// <summary>
/// Task management's count and page statements as they were before PERF-01 phase 2 decided the
/// manager-role check once for each definition version, copied from WorkflowRuntimeRepository at
/// commit ac79d87 and run as they ran: two statements, no transaction.
/// <see cref="TaskManagementStatementComparisonTests"/> compares the new ones with them.
/// </summary>
internal static partial class ReferenceTaskStatements
{
    public static async Task<(long Total, IReadOnlyList<long> TaskIds)> ListManageableAsync(
        NpgsqlDataSource dataSource,
        IReadOnlyCollection<string> managerRoles,
        long? taskId,
        long? instanceId,
        long? workflowId,
        string? workflowKey,
        string? businessKey,
        int? nodeId,
        string? nodeExternalId,
        string? owner,
        string? ownership,
        VariableFilterExpression? variableFilter,
        int page,
        int pageSize,
        string? status)
    {
        // ---- copied: ListManageableUserTasksAsync, up to the statements ----
        var lowerRoles = managerRoles
            .Where(role => !string.IsNullOrWhiteSpace(role))
            .Select(role => role.Trim().ToLowerInvariant())
            .Distinct()
            .ToArray();
        var where = new StringBuilder("""
            WHERE w."Status" = @runningInstance
              AND ut."Status" = ANY(@taskStatuses)
              AND token."Status" = @activeToken
              AND (mie."Id" IS NULL OR mie."Status" = @activeExecution)
              AND ((ut."Status" = 'active' AND EXISTS (
                    SELECT 1
                    FROM jsonb_array_elements_text(
                        CASE
                            WHEN jsonb_typeof(d."Definition" -> 'taskAssignmentRoles') = 'array'
                            THEN d."Definition" -> 'taskAssignmentRoles'
                            ELSE '[]'::jsonb
                        END) AS manager_role
                    WHERE lower(manager_role) = ANY(@lowerManagerRoles)
                  )) OR EXISTS (
                    SELECT 1
                    FROM jsonb_array_elements_text(CASE
                            WHEN jsonb_typeof(d."Definition" -> 'taskRoleManagementRoles') = 'array'
                            THEN d."Definition" -> 'taskRoleManagementRoles'
                            ELSE '[]'::jsonb
                        END) AS manager_role
                    WHERE lower(manager_role) = ANY(@lowerManagerRoles)
                  ))
            """);
        var args = new List<(string Name, object Value)>
        {
            ("runningInstance", WorkflowInstanceStatuses.Running),
            ("taskStatuses", status switch
            {
                null or "active" => new[] { UserTaskStatuses.Active },
                "pending" => new[] { UserTaskStatuses.Pending },
                "open" => new[] { UserTaskStatuses.Active, UserTaskStatuses.Pending },
                _ => throw new WorkflowDomainException("Task status must be active, pending, or open.")
            }),
            ("activeToken", ExecutionTokenStatuses.Active),
            ("activeExecution", MultiInstanceExecutionStatuses.Active),
            ("lowerManagerRoles", lowerRoles)
        };

        if (taskId is not null)
        {
            args.Add(("taskId", taskId.Value));
            where.Append(" AND ut.\"Id\" = @taskId");
        }
        AppendInstanceIdFilter(where, args, instanceId);
        AppendWorkflowIdFilter(where, args, workflowId);
        AppendWorkflowKeyFilter(where, args, workflowKey);
        AppendBusinessKeyFilter(where, args, businessKey);
        AppendNodeIdFilter(where, args, nodeId, useUserTaskProjection: true);
        AppendNodeExternalIdFilter(where, args, nodeExternalId, useUserTaskProjection: true);
        VariableFilterSqlCompiler.Append(where, args, variableFilter, "w.\"Id\"");

        AppendTaskOwnershipFilter(where, args, owner, ownership);

        const string from = """
            FROM flowbit.user_tasks ut
            JOIN flowbit.workflow_instances w ON w."Id" = ut."InstanceId"
            JOIN flowbit.workflow_definitions d ON d."Id" = w."WorkflowDefinitionId"
            JOIN flowbit.execution_tokens token ON token."Id" = ut."TokenId"
            LEFT JOIN flowbit.multi_instance_executions mie ON mie."Id" = ut."MultiInstanceExecutionId"
            """;
        // ---- end of copy ----
        await using var connection = await dataSource.OpenConnectionAsync();
        long totalCount;
        await using (var count = new NpgsqlCommand($"SELECT COUNT(*) AS \"Value\" {from} {where}", connection))
        {
            count.Parameters.AddRange(BuildParameters(args));
            totalCount = (long)(await count.ExecuteScalarAsync())!;
        }

        // ---- copied: the page arguments ----
        var pageArgs = new List<(string Name, object Value)>(args)
        {
            ("take", pageSize),
            ("skip", (page - 1) * pageSize)
        };
        // ---- end of copy ----
        var ids = new List<long>();
        await using (var pageCommand = new NpgsqlCommand(
            $"SELECT ut.* {from} {where} ORDER BY ut.\"UpdatedAt\" DESC, ut.\"Id\" DESC LIMIT @take OFFSET @skip",
            connection))
        {
            pageCommand.Parameters.AddRange(BuildParameters(pageArgs));
            await using var reader = await pageCommand.ExecuteReaderAsync();
            var idOrdinal = reader.GetOrdinal("Id");
            while (await reader.ReadAsync())
            {
                ids.Add(reader.GetInt64(idOrdinal));
            }
        }

        return (totalCount, ids);
    }

    // ---- copied: WorkflowRuntimeRepository.QuerySql.cs ----
    private static void AppendTaskOwnershipFilter(
        StringBuilder where,
        List<(string Name, object Value)> args,
        string? owner,
        string? ownership)
    {
        if (!string.IsNullOrWhiteSpace(owner))
        {
            args.Add(("owner", owner.Trim()));
            where.Append(" AND lower(COALESCE(ut.\"Assignee\", ut.\"ClaimedBy\")) = lower(@owner)");
        }

        switch (ownership)
        {
            case UserTaskOwnershipKinds.Assigned:
                where.Append(" AND ut.\"Assignee\" IS NOT NULL");
                break;
            case UserTaskOwnershipKinds.Claimed:
                where.Append(" AND ut.\"Assignee\" IS NULL AND ut.\"ClaimedBy\" IS NOT NULL");
                break;
            case UserTaskOwnershipKinds.Unassigned:
                where.Append(" AND ut.\"Assignee\" IS NULL AND ut.\"ClaimedBy\" IS NULL");
                break;
        }
    }
    // ---- end of copy ----
}

using System.Text;
using Npgsql;
using Flowbit.Infrastructure.Entities;
using Flowbit.Infrastructure.Repositories;
using Flowbit.Service.Models;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;

namespace Flowbit.Tests;

/// <summary>
/// Task distribution's count and page statements as they were before PERF-01 phase 2 changed
/// their multi-instance condition, copied from WorkflowRuntimeRepository at commit ac79d87 and run
/// as they ran: two statements, no transaction. <see cref="TaskManagementStatementComparisonTests"/>
/// compares the new ones with them.
/// </summary>
internal static partial class ReferenceTaskStatements
{
    public static async Task<(long Total, IReadOnlyList<long> TaskIds)> ListDistributableAsync(
        NpgsqlDataSource dataSource,
        string workflowKey,
        long? taskId,
        long? instanceId,
        long? workflowId,
        string? businessKey,
        int? nodeId,
        string? nodeExternalId,
        string? owner,
        string? ownership,
        VariableFilterExpression? variableFilter,
        bool includeVariables,
        int page,
        int pageSize)
    {
        // ---- copied: ListDistributableUserTasksAsync, up to the statements ----
        var where = new StringBuilder("""
            WHERE w."Status" = @runningInstance
              AND w."WorkflowKey" = @distributionWorkflowKey
              AND ut."Status" = @activeTask
              AND token."Status" = @activeToken
              AND (mie."Id" IS NULL OR mie."Status" = @activeExecution)
            """);
        var args = new List<(string Name, object Value)>
        {
            ("runningInstance", WorkflowInstanceStatuses.Running),
            ("distributionWorkflowKey", workflowKey),
            ("activeTask", UserTaskStatuses.Active),
            ("activeToken", ExecutionTokenStatuses.Active),
            ("activeExecution", MultiInstanceExecutionStatuses.Active)
        };

        if (taskId is not null)
        {
            args.Add(("taskId", taskId.Value));
            where.Append(" AND ut.\"Id\" = @taskId");
        }
        AppendInstanceIdFilter(where, args, instanceId);
        AppendWorkflowIdFilter(where, args, workflowId);
        AppendBusinessKeyFilter(where, args, businessKey);
        AppendNodeIdFilter(where, args, nodeId, useUserTaskProjection: true);
        AppendNodeExternalIdFilter(where, args, nodeExternalId, useUserTaskProjection: true);
        VariableFilterSqlCompiler.Append(where, args, variableFilter, "w.\"Id\"");

        AppendTaskOwnershipFilter(where, args, owner, ownership);

        const string from = """
            FROM flowbit.user_tasks ut
            JOIN flowbit.workflow_instances w ON w."Id" = ut."InstanceId"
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
}

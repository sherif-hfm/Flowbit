using System.Data;
using System.Text;
using System.Text.Json;
using Npgsql;
using Flowbit.Infrastructure.Entities;
using Flowbit.Infrastructure.Repositories;
using Flowbit.Service.Models;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;

namespace Flowbit.Tests;

/// <summary>
/// The inbox's count and page statements as they were before PERF-01 phase 2 rewrote them, copied
/// from WorkflowRuntimeRepository at commit ac79d87 and run as they ran: count first, then the page,
/// in one repeatable-read transaction. <see cref="InboxStatementComparisonTests"/> compares the new
/// statement with them over generated data.
/// </summary>
/// <remarks>
/// Only the text between the markers below is the copy; the code around it runs the statements and
/// reads what the comparison needs. Retire this reference with the next change of an inbox rule,
/// because from then on the two are meant to differ.
/// </remarks>
internal static partial class ReferenceTaskStatements
{
    public sealed record Row(long UserTaskId, long? DelegationId, string? ActingFor);

    public static async Task<(long Total, IReadOnlyList<Row> Rows)> ListInboxAsync(
        NpgsqlDataSource dataSource,
        InboxVisibilityEvaluationContext visibilityContext,
        long? instanceId,
        long? workflowId,
        string? workflowKey,
        string? businessKey,
        int? nodeId,
        string? nodeExternalId,
        VariableFilterExpression? variableFilter,
        IReadOnlyList<InboxSortCriterion> sort,
        int page,
        int pageSize,
        InboxDueAndPriorityCriteria? dueAndPriority)
    {
        var (where, args) = BuildInboxWhere(
            visibilityContext, instanceId, workflowId, workflowKey, businessKey,
            nodeId, nodeExternalId, variableFilter, dueAndPriority);
        // ---- copied: ListInboxAsync, the statements ----
        var eligibleOrderBy = BuildInboxOrderBy(sort, "e");
        var pageOrderBy = BuildInboxOrderBy(sort, "page");
        var eligibleCte = $"""
            WITH base_candidates AS MATERIALIZED (
                SELECT ut."Id",
                       ut."InstanceId",
                       ut."MultiInstanceExecutionId",
                       ut."InboxVisibilityConditionId",
                       delegation."Id" AS "DelegationId",
                       delegation."Delegator" AS "ActingFor",
                       ut."CreatedAt" AS "TaskCreatedAt",
                       ut."UpdatedAt" AS "TaskUpdatedAt",
                       w."CreatedAt" AS "InstanceCreatedAt",
                       w."UpdatedAt" AS "InstanceUpdatedAt",
                       ut."DueAt",
                       ut."Priority",
                       COALESCE(mie."OnePerActor", FALSE) AS "OnePerActor",
                       ut."Assignee",
                       ut."ClaimedBy",
                       w."WorkflowDefinitionId",
                       wd."Name" AS "WorkflowName",
                       ut."NodeId",
                       ut."NodeName"
                FROM flowbit.user_tasks ut
                JOIN flowbit.workflow_instances w ON ut."InstanceId" = w."Id"
                JOIN flowbit.workflow_definitions wd ON w."WorkflowDefinitionId" = wd."Id"
                LEFT JOIN flowbit.multi_instance_executions mie ON mie."Id" = ut."MultiInstanceExecutionId"
                LEFT JOIN LATERAL (
                    SELECT d."Id", d."Delegator"
                    FROM flowbit.user_delegations d
                    WHERE d."Delegate" = @user
                      AND d."Delegator" = COALESCE(ut."Assignee", ut."ClaimedBy")
                      AND d."WorkflowKey" = w."WorkflowKey"
                      AND d."RevokedAt" IS NULL
                      AND d."ValidFrom" <= @delegationAsOf
                      AND @delegationAsOf < d."ValidUntil"
                      AND d."AcceptanceState" IN ('notRequired', 'accepted')
                    ORDER BY d."ValidFrom" DESC, d."Id" DESC
                    LIMIT 1
                ) delegation ON TRUE
                {where}
            ),
            {InboxVisibilityEvaluationCtes},
            visible_candidates AS (
                SELECT candidate.*
                FROM base_candidates candidate
                WHERE candidate."InboxVisibilityConditionId" IS NULL
                   OR EXISTS (
                        SELECT 1
                        FROM visibility_results visible
                        WHERE visible."InstanceId" = candidate."InstanceId"
                          AND visible."InboxVisibilityConditionId" = candidate."InboxVisibilityConditionId"
                          AND lower(visible."ActingFor") IS NOT DISTINCT FROM lower(candidate."ActingFor")
                   )
            ),
            eligible AS (
                SELECT candidate."Id",
                       candidate."InstanceId",
                       candidate."MultiInstanceExecutionId",
                       candidate."DelegationId",
                       candidate."ActingFor",
                       candidate."TaskCreatedAt",
                       candidate."TaskUpdatedAt",
                       candidate."InstanceCreatedAt",
                       candidate."InstanceUpdatedAt",
                       candidate."DueAt",
                       candidate."Priority",
                       ROW_NUMBER() OVER (
                           PARTITION BY CASE
                               WHEN candidate."OnePerActor" THEN candidate."MultiInstanceExecutionId"
                               ELSE -candidate."Id"
                           END,
                           CASE
                               WHEN candidate."OnePerActor"
                               THEN lower(COALESCE(candidate."ActingFor", @user))
                               ELSE ''
                           END
                           ORDER BY
                               CASE
                                   WHEN candidate."OnePerActor"
                                        AND lower(candidate."Assignee") =
                                            lower(COALESCE(candidate."ActingFor", @user)) THEN 0
                                   WHEN candidate."OnePerActor"
                                        AND lower(candidate."ClaimedBy") =
                                            lower(COALESCE(candidate."ActingFor", @user)) THEN 1
                                   ELSE 2
                               END,
                               candidate."TaskUpdatedAt" DESC,
                               candidate."Id" DESC
                       ) AS inbox_rank
                FROM visible_candidates candidate
            )
            """;

        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        long totalCount;
        await using (var count = new NpgsqlCommand(
            $"{eligibleCte} SELECT COUNT(*) AS \"Value\" FROM eligible WHERE inbox_rank = 1",
            connection,
            transaction))
        {
            count.Parameters.AddRange(BuildParameters(args));
            totalCount = (long)(await count.ExecuteScalarAsync())!;
        }

        if (totalCount == 0)
        {
            await transaction.CommitAsync();
            return (0, []);
        }

        var skip = (page - 1) * pageSize;
        var pageArgs = new List<(string Name, object Value)>(args)
        {
            ("pendingTask", UserTaskStatuses.Pending),
            ("cancelledTask", UserTaskStatuses.Cancelled),
            ("take", pageSize),
            ("skip", skip)
        };
        var pageSql =
                $"""
                {eligibleCte},
                page_task_ids AS MATERIALIZED (
                    SELECT e."Id", e."InstanceId", e."MultiInstanceExecutionId",
                           e."DelegationId", e."ActingFor",
                           e."TaskCreatedAt", e."TaskUpdatedAt",
                           e."InstanceCreatedAt", e."InstanceUpdatedAt",
                           e."DueAt", e."Priority"
                    FROM eligible e
                    WHERE e.inbox_rank = 1
                    ORDER BY {eligibleOrderBy}
                    LIMIT @take OFFSET @skip
                ),
                page_instances AS (
                    SELECT DISTINCT page."InstanceId"
                    FROM page_task_ids page
                ),
                variable_values AS (
                    SELECT v."InstanceId",
                           jsonb_object_agg(v."VariableName", v."ValueJson") AS "VariablesJson"
                    FROM flowbit.instance_variable_current_values v
                    JOIN page_instances page ON page."InstanceId" = v."InstanceId"
                    GROUP BY v."InstanceId"
                ),
                page_executions AS (
                    SELECT DISTINCT page."MultiInstanceExecutionId" AS "ExecutionId"
                    FROM page_task_ids page
                    WHERE page."MultiInstanceExecutionId" IS NOT NULL
                ),
                mi_task_counts AS (
                    SELECT task."MultiInstanceExecutionId" AS "ExecutionId",
                           (COUNT(*) FILTER (WHERE task."Status" = @activeTask))::integer AS "ActiveCount",
                           (COUNT(*) FILTER (WHERE task."Status" = @pendingTask))::integer AS "PendingCount",
                           (COUNT(*) FILTER (WHERE task."Status" = @cancelledTask))::integer AS "CancelledCount"
                    FROM flowbit.user_tasks task
                    JOIN page_executions page
                      ON page."ExecutionId" = task."MultiInstanceExecutionId"
                    GROUP BY task."MultiInstanceExecutionId"
                ),
                mi_flow_counts AS (
                    SELECT flow."ExecutionId",
                           jsonb_object_agg(
                               flow."FlowId"::text,
                               flow."CompletedCount"
                               ORDER BY flow."FlowId") AS "FlowCountsJson"
                    FROM flowbit.multi_instance_flow_counts flow
                    JOIN page_executions page ON page."ExecutionId" = flow."ExecutionId"
                    GROUP BY flow."ExecutionId"
                )
                SELECT w."Id" AS "InstanceId",
                       wd."Id" AS "WorkflowId",
                       w."WorkflowDefinitionId" AS "WorkflowDefinitionId",
                       wd."Name" AS "WorkflowName",
                       wd."Version" AS "WorkflowVersion",
                       w."BusinessKey" AS "BusinessKey",
                       w."BusinessKeyUniqueness" AS "BusinessKeyUniqueness",
                       token."Id" AS "TokenId",
                       ut."Id" AS "UserTaskId",
                       ut."MultiInstanceExecutionId" AS "MultiInstanceExecutionId",
                       ut."ItemIndex" AS "ItemIndex",
                       ut."ItemValueJson"::text AS "ItemValueJson",
                       ut."Assignee" AS "Assignee",
                       ut."NodeId" AS "CurrentNodeId",
                       ut."NodeName" AS "CurrentNodeName",
                       ut."NodeExternalId" AS "CurrentNodeExternalId",
                       token."NodeType" AS "CurrentNodeType",
                       ut."Roles" AS "CurrentNodeRoles",
                       ut."RolePolicyId" AS "RolePolicyId",
                       ut."RequiresClaim" AS "CurrentRequiresClaim",
                       ut."RequiresAssignment" AS "CurrentRequiresAssignment",
                       w."Status" AS "Status",
                       ut."ClaimedBy" AS "ClaimedBy",
                       page."DelegationId" AS "DelegationId",
                       page."ActingFor" AS "ActingFor",
                       w."StartedBy" AS "StartedBy",
                       ut."CreatedAt" AS "TaskCreatedAt",
                       ut."UpdatedAt" AS "TaskUpdatedAt",
                       w."CreatedAt" AS "InstanceCreatedAt",
                       w."UpdatedAt" AS "InstanceUpdatedAt",
                       ut."DueAt" AS "DueAt",
                       ut."Priority" AS "Priority",
                       COALESCE(values."VariablesJson", jsonb_build_object())::text AS "VariablesJson",
                       mie."Id" AS "MiId",
                       mie."InstanceId" AS "MiInstanceId",
                       mie."TokenId" AS "MiTokenId",
                       mie."NodeId" AS "MiNodeId",
                       mie."Mode" AS "MiMode",
                       mie."Source" AS "MiSource",
                       mie."OnePerActor" AS "MiOnePerActor",
                       mie."ResultVariable" AS "MiResultVariable",
                       mie."Status" AS "MiStatus",
                       mie."TotalCount" AS "MiTotalCount",
                       mie."CompletedCount" AS "MiCompletedCount",
                       mie."CancelledCount" AS "MiCancelledCount",
                       mie."WinningFlowId" AS "MiWinningFlowId",
                       mie."CompletionReason" AS "MiCompletionReason",
                       mie."CreatedAt" AS "MiCreatedAt",
                       mie."UpdatedAt" AS "MiUpdatedAt",
                       mie."CompletedAt" AS "MiCompletedAt",
                       COALESCE(task_counts."ActiveCount", 0) AS "MiActiveTaskCount",
                       COALESCE(task_counts."PendingCount", 0) AS "MiPendingTaskCount",
                       COALESCE(task_counts."CancelledCount", 0) AS "MiCancelledTaskCount",
                       COALESCE(flow_counts."FlowCountsJson", jsonb_build_object())::text AS "MiFlowCountsJson"
                FROM page_task_ids page
                JOIN flowbit.user_tasks ut ON ut."Id" = page."Id"
                JOIN flowbit.workflow_instances w ON w."Id" = ut."InstanceId"
                JOIN flowbit.workflow_definitions wd ON wd."Id" = w."WorkflowDefinitionId"
                JOIN flowbit.execution_tokens token ON token."Id" = ut."TokenId"
                LEFT JOIN variable_values values ON values."InstanceId" = w."Id"
                LEFT JOIN flowbit.multi_instance_executions mie
                       ON mie."Id" = ut."MultiInstanceExecutionId"
                LEFT JOIN mi_task_counts task_counts
                       ON task_counts."ExecutionId" = mie."Id"
                LEFT JOIN mi_flow_counts flow_counts
                       ON flow_counts."ExecutionId" = mie."Id"
                ORDER BY {pageOrderBy}
                """;
        // ---- end of copy ----
        var rows = new List<Row>();
        await using (var pageCommand = new NpgsqlCommand(pageSql, connection, transaction))
        {
            pageCommand.Parameters.AddRange(BuildParameters(pageArgs));
            await using var reader = await pageCommand.ExecuteReaderAsync();
            var taskOrdinal = reader.GetOrdinal("UserTaskId");
            var delegationOrdinal = reader.GetOrdinal("DelegationId");
            var actingForOrdinal = reader.GetOrdinal("ActingFor");
            while (await reader.ReadAsync())
            {
                rows.Add(new Row(
                    reader.GetInt64(taskOrdinal),
                    reader.IsDBNull(delegationOrdinal) ? null : reader.GetInt64(delegationOrdinal),
                    reader.IsDBNull(actingForOrdinal) ? null : reader.GetString(actingForOrdinal)));
            }
        }

        await transaction.CommitAsync();
        return (totalCount, rows);
    }

    // ---- copied: the helpers the statements used ----
    private static string SerializeFixedVisibilityValues(
        InboxVisibilityEvaluationContext visibilityContext)
    {
        var canonical = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in visibilityContext.FixedValues)
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                canonical[key.ToLowerInvariant()] = value;
            }
        }
        return JsonSerializer.Serialize(canonical);
    }

    private static (StringBuilder Where, List<(string Name, object Value)> Args) BuildInboxWhere(
        InboxVisibilityEvaluationContext visibilityContext,
        long? instanceId,
        long? workflowId,
        string? workflowKey,
        string? businessKey,
        int? nodeId,
        string? nodeExternalId,
        VariableFilterExpression? variableFilter,
        InboxDueAndPriorityCriteria? dueAndPriority)
    {
        var user = visibilityContext.User;
        var roles = visibilityContext.Roles;
        var asOf = visibilityContext.AsOf;
        // Roles are matched case-insensitively (mirrors the in-memory role check),
        // so compare lower-cased node roles against lower-cased actor roles.
        var lowerRoles = roles
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim().ToLowerInvariant())
            .Distinct()
            .ToArray();

        // Actor-scoped inbox predicate (running user tasks the caller may see/act on).
        // Aliased as w so the variable EXISTS filters can correlate on w."Id".
        var where = new StringBuilder("""
             WHERE w."Status" = @status
              AND ut."Status" = @activeTask
              AND (NOT ut."RequiresAssignment" OR ut."Assignee" IS NOT NULL)
              AND (
                    cardinality(ut."Roles") = 0
                 OR EXISTS (
                      SELECT 1 FROM unnest(ut."Roles") AS node_role
                      WHERE lower(node_role) = ANY(@lowerRoles)
                    )
                  )
              AND (
                    lower(ut."Assignee") = lower(@user)
                 OR (ut."Assignee" IS NULL AND (
                      lower(ut."ClaimedBy") = lower(@user)
                   OR (
                      NOT (ut."RequiresClaim"
                               AND ut."ClaimedBy" IS NOT NULL
                               AND lower(ut."ClaimedBy") <> lower(@user))
                     )
                   OR EXISTS (
                      SELECT 1
                      FROM jsonb_array_elements(
                          CASE
                              WHEN jsonb_typeof(wd."Definition"->'sequenceFlows') = 'array'
                              THEN wd."Definition"->'sequenceFlows'
                              ELSE '[]'::jsonb
                          END) AS bypass_flow
                      WHERE (bypass_flow->>'sourceRef')::integer = ut."NodeId"
                        AND COALESCE((bypass_flow->>'isSelectable')::boolean, TRUE)
                        AND NOT COALESCE((bypass_flow->>'isDefault')::boolean, FALSE)
                        AND COALESCE((bypass_flow->>'canActWithoutClaim')::boolean, FALSE)
                     )
                    ))
                 OR delegation."Id" IS NOT NULL
                  )
              AND (
                    NOT COALESCE(mie."OnePerActor", FALSE)
                 OR NOT EXISTS (
                      SELECT 1
                      FROM flowbit.user_tasks completed
                      WHERE completed."MultiInstanceExecutionId" = mie."Id"
                        AND completed."Status" = @completedTask
                        AND completed."CompletedBy" IS NOT NULL
                        AND lower(COALESCE(
                                completed."CompletedActingFor",
                                completed."CompletedBy")) =
                            lower(COALESCE(delegation."Delegator", @user))
                    )
                  )
            """);

        var args = new List<(string Name, object Value)>
        {
            ("status", WorkflowInstanceStatuses.Running),
            ("activeTask", UserTaskStatuses.Active),
            ("completedTask", UserTaskStatuses.Completed),
            ("user", user),
            ("delegationAsOf", asOf),
            ("lowerRoles", lowerRoles),
            ("visibilityFixedValues", SerializeFixedVisibilityValues(visibilityContext))
        };

        AppendInstanceIdFilter(where, args, instanceId);
        AppendWorkflowIdFilter(where, args, workflowId);
        AppendWorkflowKeyFilter(where, args, workflowKey);
        AppendBusinessKeyFilter(where, args, businessKey);
        AppendNodeIdFilter(where, args, nodeId, useUserTaskProjection: true);
        AppendNodeExternalIdFilter(where, args, nodeExternalId, useUserTaskProjection: true);
        AppendDueAndPriorityFilters(where, args, dueAndPriority);
        VariableFilterSqlCompiler.Append(where, args, variableFilter, "w.\"Id\"");

        return (where, args);
    }

    // Due statuses are OR-combined and use the request's clock; the range and
    // priority bounds AND-combine with every other filter. All values are
    // parameter-bound. Children of one multi-instance execution share their
    // values, so these filters keep or drop the whole execution.
    private static void AppendDueAndPriorityFilters(
        StringBuilder where,
        List<(string Name, object Value)> args,
        InboxDueAndPriorityCriteria? criteria)
    {
        if (criteria is null)
        {
            return;
        }

        if (criteria.DueStatuses.Count > 0)
        {
            var statuses = new List<string>(criteria.DueStatuses.Count);
            if (criteria.DueStatuses.Contains(UserTaskDueStatuses.Overdue))
            {
                statuses.Add("ut.\"DueAt\" <= @dueNow");
            }
            if (criteria.DueStatuses.Contains(UserTaskDueStatuses.DueSoon))
            {
                statuses.Add("(ut.\"DueAt\" > @dueNow AND ut.\"DueAt\" <= @dueSoonUntil)");
            }
            if (criteria.DueStatuses.Contains(UserTaskDueStatuses.Upcoming))
            {
                statuses.Add("ut.\"DueAt\" > @dueSoonUntil");
            }
            if (criteria.DueStatuses.Contains(UserTaskDueStatuses.None))
            {
                statuses.Add("ut.\"DueAt\" IS NULL");
            }

            args.Add(("dueNow", criteria.Now));
            if (criteria.DueSoonUntil is DateTimeOffset dueSoonUntil)
            {
                args.Add(("dueSoonUntil", dueSoonUntil));
            }
            where.Append(" AND (").Append(string.Join(" OR ", statuses)).Append(')');
        }

        if (criteria.DueFrom is DateTimeOffset dueFrom)
        {
            args.Add(("dueFrom", dueFrom));
            where.Append(" AND ut.\"DueAt\" >= @dueFrom");
        }

        if (criteria.DueTo is DateTimeOffset dueTo)
        {
            args.Add(("dueTo", dueTo));
            where.Append(" AND ut.\"DueAt\" < @dueTo");
        }

        if (criteria.MinPriority is int minPriority)
        {
            args.Add(("minPriority", minPriority));
            where.Append(" AND ut.\"Priority\" >= @minPriority");
        }

        if (criteria.MaxPriority is int maxPriority)
        {
            args.Add(("maxPriority", maxPriority));
            where.Append(" AND ut.\"Priority\" <= @maxPriority");
        }
    }

    // Filters on the instance id (primary key). The value is parameter-bound,
    // so there is no SQL injection surface.
    private static void AppendInstanceIdFilter(
        StringBuilder where,
        List<(string Name, object Value)> args,
        long? instanceId)
    {
        if (instanceId is null)
        {
            return;
        }

        args.Add(("instanceId", instanceId.Value));
        where.Append(" AND w.\"Id\" = @instanceId");
    }

    // Filters on the owning workflow definition id. The value is parameter-bound,
    // so there is no SQL injection surface.
    private static void AppendWorkflowIdFilter(
        StringBuilder where,
        List<(string Name, object Value)> args,
        long? workflowId)
    {
        if (workflowId is null)
        {
            return;
        }

        args.Add(("workflowId", workflowId.Value));
        where.Append(" AND w.\"WorkflowDefinitionId\" = @workflowId");
    }

    // Filters on the stable, cross-version workflow key (the JSON model id stored on
    // workflow_definitions), matched via a correlated EXISTS against the instance's
    // definition. Because every version shares the key, this spans all versions. The
    // value is parameter-bound, so there is no SQL injection surface.
    private static void AppendWorkflowKeyFilter(
        StringBuilder where,
        List<(string Name, object Value)> args,
        string? workflowKey)
    {
        if (workflowKey is null)
        {
            return;
        }

        args.Add(("workflowKey", workflowKey));
        where.Append(
            " AND EXISTS (SELECT 1 FROM flowbit.workflow_definitions d" +
            " WHERE d.\"Id\" = w.\"WorkflowDefinitionId\" AND d.\"WorkflowKey\" = @workflowKey)");
    }

    // Business keys are normalized at start and stored with PostgreSQL's
    // deterministic C collation, so this is an exact, case-sensitive match.
    private static void AppendBusinessKeyFilter(
        StringBuilder where,
        List<(string Name, object Value)> args,
        string? businessKey)
    {
        if (string.IsNullOrWhiteSpace(businessKey))
        {
            return;
        }

        args.Add(("businessKey", businessKey.Trim()));
        where.Append(" AND w.\"BusinessKey\" = @businessKey");
    }

    // Filters on the token/task node id. The value is parameter-bound,
    // so there is no SQL injection surface.
    private static void AppendNodeIdFilter(
        StringBuilder where,
        List<(string Name, object Value)> args,
        int? nodeId,
        bool useUserTaskProjection = false,
        bool activeNodeOnly = false)
    {
        if (nodeId is null)
        {
            return;
        }

        args.Add(("nodeId", nodeId.Value));
        where.Append(useUserTaskProjection
            ? " AND ut.\"NodeId\" = @nodeId"
            : activeNodeOnly
                ? """
               AND EXISTS (
                    SELECT 1
                    FROM flowbit.execution_tokens position
                    WHERE position."InstanceId" = w."Id"
                      AND position."Status" = 'active'
                      AND position."NodeId" = @nodeId
                  )
              """
                : """
               AND EXISTS (
                    SELECT 1
                    FROM flowbit.execution_tokens position
                    WHERE position."InstanceId" = w."Id"
                      AND position."Status" <> 'merged'
                      AND position."NodeId" = @nodeId
                  )
              """);
    }

    // Filters on the projected token/task externalId (exact, case-insensitive).
    // The value is parameter-bound, so there is no SQL injection surface.
    private static void AppendNodeExternalIdFilter(
        StringBuilder where,
        List<(string Name, object Value)> args,
        string? nodeExternalId,
        bool useUserTaskProjection = false,
        bool activeNodeOnly = false)
    {
        if (string.IsNullOrWhiteSpace(nodeExternalId))
        {
            return;
        }

        args.Add(("nodeExternalId", nodeExternalId.Trim()));
        where.Append(useUserTaskProjection
            ? " AND lower(ut.\"NodeExternalId\") = lower(@nodeExternalId)"
            : activeNodeOnly
                ? """
               AND EXISTS (
                    SELECT 1
                    FROM flowbit.execution_tokens position
                    WHERE position."InstanceId" = w."Id"
                      AND position."Status" = 'active'
                      AND lower(position."NodeExternalId") = lower(@nodeExternalId)
                  )
              """
                : """
               AND EXISTS (
                    SELECT 1
                    FROM flowbit.execution_tokens position
                    WHERE position."InstanceId" = w."Id"
                      AND position."Status" <> 'merged'
                      AND lower(position."NodeExternalId") = lower(@nodeExternalId)
                  )
              """);
    }

    private static NpgsqlParameter[] BuildParameters(IEnumerable<(string Name, object Value)> args) =>
        args.Select(a => new NpgsqlParameter(a.Name, a.Value)).ToArray();

    private static string BuildInboxOrderBy(IReadOnlyList<InboxSortCriterion> requested, string alias)
    {
        IReadOnlyList<InboxSortCriterion> sort = requested.Count == 0
            ? [new InboxSortCriterion(InboxSortField.TaskUpdatedAt, SortDirection.Descending)]
            : requested;
        var parts = sort.Select(criterion =>
        {
            var column = criterion.Field switch
            {
                InboxSortField.UserTaskId => $"{alias}.\"Id\"",
                InboxSortField.InstanceId => $"{alias}.\"InstanceId\"",
                InboxSortField.TaskCreatedAt => $"{alias}.\"TaskCreatedAt\"",
                InboxSortField.TaskUpdatedAt => $"{alias}.\"TaskUpdatedAt\"",
                InboxSortField.InstanceCreatedAt => $"{alias}.\"InstanceCreatedAt\"",
                InboxSortField.InstanceUpdatedAt => $"{alias}.\"InstanceUpdatedAt\"",
                InboxSortField.DueAt => $"{alias}.\"DueAt\"",
                InboxSortField.Priority => $"{alias}.\"Priority\"",
                _ => throw new ArgumentOutOfRangeException(nameof(requested), criterion.Field, "Unsupported inbox sort field.")
            };
            // Tasks without a due date or priority sort last in both directions.
            var nulls = criterion.Field is InboxSortField.DueAt or InboxSortField.Priority
                ? " NULLS LAST"
                : string.Empty;
            return $"{column} {ToSqlDirection(criterion.Direction)}{nulls}";
        }).ToList();

        if (!sort.Any(criterion => criterion.Field == InboxSortField.UserTaskId))
        {
            parts.Add($"{alias}.\"Id\" {ToSqlDirection(sort[^1].Direction)}");
        }

        return string.Join(", ", parts);
    }

    private static string ToSqlDirection(SortDirection direction) => direction switch
    {
        SortDirection.Ascending => "ASC",
        SortDirection.Descending => "DESC",
        _ => throw new ArgumentOutOfRangeException(nameof(direction), direction, "Unsupported sort direction.")
    };
    private const string InboxVisibilityEvaluationCtes = """
        evaluation_targets AS MATERIALIZED (
            SELECT DISTINCT ON (
                       candidate."InstanceId",
                       candidate."InboxVisibilityConditionId",
                       COALESCE(lower(candidate."ActingFor"), ''))
                   candidate."InstanceId",
                   candidate."InboxVisibilityConditionId",
                   candidate."ActingFor",
                   candidate."WorkflowDefinitionId",
                   candidate."WorkflowName",
                   candidate."NodeId",
                   candidate."NodeName"
            FROM base_candidates candidate
            WHERE candidate."InboxVisibilityConditionId" IS NOT NULL
            ORDER BY candidate."InstanceId",
                     candidate."InboxVisibilityConditionId",
                     COALESCE(lower(candidate."ActingFor"), ''),
                     candidate."Id"
        ),
        visibility_results AS MATERIALIZED (
            SELECT target."InstanceId",
                   target."InboxVisibilityConditionId",
                   target."ActingFor"
            FROM evaluation_targets target
            JOIN flowbit.workflow_definition_user_task_conditions inbox_condition
              ON inbox_condition."Id" = target."InboxVisibilityConditionId"
            LEFT JOIN LATERAL (
                SELECT jsonb_object_agg(effective."VariableName", effective."ValueJson") AS "ValuesJson"
                FROM (
                    SELECT value."VariableName", value."ValueJson"
                    FROM flowbit.instance_variable_current_values value
                    WHERE value."InstanceId" = target."InstanceId"
                      AND value."VariableName" = ANY(inbox_condition."VariableNames")
                      AND NOT EXISTS (
                          SELECT 1
                          FROM flowbit.workflow_definition_shared_variable_bindings binding
                          WHERE binding."WorkflowDefinitionId" = target."WorkflowDefinitionId"
                            AND binding."Alias"::text = value."VariableName"
                      )
                    UNION ALL
                    SELECT binding."Alias"::text, current_value."ValueJson"
                    FROM flowbit.workflow_definition_shared_variable_bindings binding
                    JOIN flowbit.shared_variable_current_values current_value
                      ON current_value."SharedVariableId" = binding."SharedVariableId"
                     AND NOT current_value."IsDeleted"
                    WHERE binding."WorkflowDefinitionId" = target."WorkflowDefinitionId"
                      AND binding."Alias"::text = ANY(inbox_condition."VariableNames")
                ) effective
            ) inbox_values ON TRUE
            WHERE flowbit.evaluate_inbox_visibility_condition(
                inbox_condition."ProgramJson",
                COALESCE(inbox_values."ValuesJson", jsonb_build_object()),
                (@visibilityFixedValues)::jsonb
                || jsonb_strip_nulls(jsonb_build_object(
                    'sys.user', @user,
                    'sys.actingfor', target."ActingFor",
                    'sys.instanceid', target."InstanceId",
                    'sys.workflowid', target."WorkflowDefinitionId",
                    'sys.workflowname', target."WorkflowName",
                    'sys.nodeid', target."NodeId",
                    'sys.nodename', target."NodeName"
                ))
            ) IS TRUE
        )
        """;

    // ---- end of copy ----
}

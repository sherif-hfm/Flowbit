using System.Text;
using System.Text.Json;
using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
using Flowbit.Infrastructure.Data;
using Flowbit.Infrastructure.Entities;
using Flowbit.Service.Abstractions;
using Flowbit.Service.Models;
using Flowbit.Service.Services;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;

namespace Flowbit.Infrastructure.Repositories;

public sealed partial class WorkflowRuntimeRepository(
    AppDbContext dbContext,
    IInstanceVariableMutationTracker? variableMutationTracker = null,
    IBusinessCalendarResolver? businessCalendars = null,
    WorkflowSearchOptions? searchOptions = null)
    : IWorkflowRuntimeRepository, IWorkflowInstanceQueryRepository
{
    private readonly HashSet<long> loadedSequenceFlowSummaryInstances = [];

    // The time limit of the inbox, task-management, task-distribution, and instance-list
    // searches (PERF-01); hosts register theirs, and tests that build the repository get the default.
    private WorkflowSearchOptions SearchOptions { get; } = searchOptions ?? new WorkflowSearchOptions();

    public async Task<WorkflowInstanceRecord> AddInstanceAsync(
        long workflowDefinitionId,
        string workflowKey,
        string? idempotencyKey,
        string? businessKey,
        string? businessKeyUniqueness,
        CurrentNodeSnapshot node,
        string? startedBy,
        IReadOnlyList<string> startedByRoles,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string[]>? actorClaims = null,
        CallChildLinkRecord? callLink = null)
    {
        var now = DateTimeOffset.UtcNow;
        var entity = new WorkflowInstanceEntity
        {
            WorkflowDefinitionId = workflowDefinitionId,
            WorkflowKey = workflowKey,
            IdempotencyKey = idempotencyKey,
            BusinessKey = businessKey,
            BusinessKeyUniqueness = businessKeyUniqueness,
            Status = WorkflowInstanceStatuses.Running,
            StartedBy = startedBy,
            CreatedAt = now,
            UpdatedAt = now,
            CallRootInstanceId = callLink?.RootInstanceId,
            CallDepth = callLink?.Depth ?? 0
        };

        dbContext.WorkflowInstances.Add(entity);
        await dbContext.SaveChangesAsync(cancellationToken);

        // Persist the entry token immediately. Parallel forks need a durable token
        // identity before the first pass-through hop so every branch and history
        // record can be correlated to the activation that created it.
        var token = NewToken(entity, node, now);
        dbContext.ExecutionTokens.Add(token);
        await dbContext.SaveChangesAsync(cancellationToken);
        if (!IsAutomaticMultiInstance(node))
        {
            var nodeExecution = NewNodeExecution(
                entity,
                token,
                node,
                NodeExecutionKinds.Node,
                NodeExecutionStatuses.Active,
                null,
                null,
                new NodeExecutionActorRecord(startedBy, startedByRoles) { AuditClaims = actorClaims },
                now);
            dbContext.NodeExecutions.Add(nodeExecution);
            token.CurrentNodeExecution = nodeExecution;
        }
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToRecord(entity, token, null);
    }

    // EF1002: the SQL is assembled from static fragments plus @paramName placeholders
    // only; every caller-supplied name/value is bound via NpgsqlParameter, so there is
    // no interpolation of untrusted input and no injection surface.
#pragma warning disable EF1002
    public async Task<PagedResult<InstanceListItem>> ListInstancesAsync(
        string? status,
        long? instanceId,
        long? workflowId,
        string? workflowKey,
        string? businessKey,
        int? nodeId,
        string? nodeExternalId,
        VariableFilterExpression? variableFilter,
        IReadOnlyList<InstanceSortCriterion> sort,
        InstanceListAuthorization authorization,
        string? cursor,
        bool includeVariables,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var normalizedSort = WorkflowInstanceCursor.NormalizeSort(sort);
        var where = new StringBuilder("""
             WHERE (
                    @isGlobalReader
                 OR EXISTS (
                        SELECT 1
                        FROM jsonb_array_elements_text(
                            CASE
                                WHEN jsonb_typeof(d."Definition" -> 'taskAssignmentRoles') = 'array'
                                THEN d."Definition" -> 'taskAssignmentRoles'
                                ELSE '[]'::jsonb
                            END) AS workflow_reader_role
                        WHERE lower(workflow_reader_role) = ANY(@lowerCallerRoles)
                    )
                  )
            """);
        var args = new List<(string Name, object Value)>
        {
            ("isGlobalReader", authorization.IsGlobalReader),
            ("lowerCallerRoles", authorization.LowerCallerRoles.ToArray())
        };

        if (!string.IsNullOrWhiteSpace(status))
        {
            args.Add(("status", status));
            where.Append(" AND w.\"Status\" = @status");
        }

        AppendInstanceIdFilter(where, args, instanceId);
        AppendWorkflowIdFilter(where, args, workflowId);
        AppendWorkflowKeyFilter(where, args, workflowKey);
        AppendBusinessKeyFilter(where, args, businessKey);
        var activeNodeOnly = string.Equals(
            status,
            WorkflowInstanceStatuses.Running,
            StringComparison.OrdinalIgnoreCase);
        AppendNodeIdFilter(where, args, nodeId, activeNodeOnly: activeNodeOnly);
        AppendNodeExternalIdFilter(
            where,
            args,
            nodeExternalId,
            activeNodeOnly: activeNodeOnly);
        VariableFilterSqlCompiler.Append(where, args, variableFilter, "w.\"Id\"");

        var pageWhere = new StringBuilder(where.ToString());
        var pageArgs = new List<(string Name, object Value)>(args);
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!WorkflowInstanceCursor.TryDecode(
                    cursor,
                    normalizedSort,
                    out var cursorValues))
            {
                throw new WorkflowDomainException(
                    "The instance cursor is invalid, expired, or belongs to a different sort order.");
            }
            AppendInstanceCursor(
                pageWhere,
                pageArgs,
                normalizedSort,
                cursorValues);
        }
        pageArgs.Add(("take", pageSize + 1));
        var orderBy = BuildInstanceOrderBy(normalizedSort);
        var (totalCount, entities) = await SearchReadScope.RunAsync(dbContext, SearchOptions, async ct =>
        {
            var count = await dbContext.Database
                .SqlQueryRaw<long>(
                    $"""
                     SELECT COUNT(*) AS "Value"
                     FROM flowbit.workflow_instances AS w
                     INNER JOIN flowbit.workflow_definitions AS d
                        ON d."Id" = w."WorkflowDefinitionId"
                     {where}
                     """,
                    BuildParameters(args))
                .SingleAsync(ct);
            var pageEntities = await dbContext.WorkflowInstances
                .FromSqlRaw(
                    $"""
                     SELECT w.*
                     FROM flowbit.workflow_instances AS w
                     INNER JOIN flowbit.workflow_definitions AS d
                        ON d."Id" = w."WorkflowDefinitionId"
                     {pageWhere}
                     ORDER BY {orderBy}
                     LIMIT @take
                     """,
                    BuildParameters(pageArgs))
                .AsNoTracking()
                .ToListAsync(ct);
            return (count, pageEntities);
        }, cancellationToken);

        var hasMore = entities.Count > pageSize;
        if (hasMore)
        {
            entities.RemoveAt(entities.Count - 1);
        }
        var items = await ToListItemsAsync(entities, includeVariables, cancellationToken);
        var nextCursor = hasMore && entities.Count > 0
            ? WorkflowInstanceCursor.Encode(
                normalizedSort,
                entities[^1].Id,
                entities[^1].CreatedAt,
                entities[^1].UpdatedAt)
            : null;
        return new PagedResult<InstanceListItem>(
            items,
            page,
            pageSize,
            totalCount)
        {
            NextCursor = nextCursor
        };
    }

    public async Task<PagedResult<InboxListItem>> ListInboxAsync(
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
        CancellationToken cancellationToken,
        InboxDueAndPriorityCriteria? dueAndPriority = null)
    {
        ArgumentNullException.ThrowIfNull(visibilityContext);
        // Roles are matched case-insensitively (mirrors the in-memory role check),
        // so compare lower-cased node roles against lower-cased actor roles.
        var (where, args) = BuildInboxWhere(
            visibilityContext, instanceId, workflowId, workflowKey, businessKey,
            nodeId, nodeExternalId, variableFilter, dueAndPriority);
        var eligibleOrderBy = BuildInboxOrderBy(sort, "e");
        var pageOrderBy = BuildInboxOrderBy(sort, "page");
        // PERF-01 phase 2. task_candidates selects, through indexes, every active task the actor
        // could see: assigned to the actor, unassigned with one of the actor's roles or with no
        // role, or owned by a user who delegated to the actor. Today's whole WHERE then runs on
        // those candidates in base_candidates, unchanged, so the candidates may be wider than
        // the result but never narrower. A new way to own a task must add a selection here.
        // Each selection writes the task status as a literal, so a generic plan can use the
        // partial indexes. The selections are disjoint, the delegated one leaving out what the
        // others hold, so UNION ALL needs no de-duplication, which spilled to disk on a pool of
        // 50,000. The delegation lookup joins each delegator's newest grant, chosen once, and the
        // claim-bypass test reads a list of nodes built once (newest_grants, bypass_nodes),
        // instead of running for each task.
        const string candidateColumns = """
            ut."Id", ut."InstanceId", ut."MultiInstanceExecutionId", ut."InboxVisibilityConditionId",
                   ut."Status", ut."Roles", ut."Assignee", ut."ClaimedBy", ut."RequiresClaim",
                   ut."RequiresAssignment", ut."NodeId", ut."NodeName", ut."NodeExternalId",
                   ut."CreatedAt", ut."UpdatedAt", ut."DueAt", ut."Priority"
            """;
        // A filter on the instance or its business key narrows every selection too, so such an
        // inbox, which every task action reads to find its task, starts from that instance rather
        // than from a whole role pool. The WHERE applies both filters again with the parameters
        // BuildInboxWhere bound.
        var candidateFilter = new StringBuilder();
        var keyedInstances = string.Empty;
        if (instanceId is not null)
        {
            candidateFilter.Append(" AND ut.\"InstanceId\" = @instanceId");
        }

        if (!string.IsNullOrWhiteSpace(businessKey))
        {
            // Read once for the four selections; no index leads with the business key alone.
            keyedInstances = """
                keyed_instances AS MATERIALIZED (
                    SELECT keyed."Id" FROM flowbit.workflow_instances keyed WHERE keyed."BusinessKey" = @businessKey
                ),
                """;
            candidateFilter.Append(" AND ut.\"InstanceId\" IN (SELECT keyed_instances.\"Id\" FROM keyed_instances)");
        }
        var eligibleCte = $"""
            WITH my_delegations AS MATERIALIZED (
                SELECT d."Id", d."Delegator", d."WorkflowKey", d."ValidFrom"
                FROM flowbit.user_delegations d
                WHERE d."Delegate" = @user
                  AND d."RevokedAt" IS NULL
                  AND d."ValidFrom" <= @delegationAsOf
                  AND @delegationAsOf < d."ValidUntil"
                  AND d."AcceptanceState" IN ('notRequired', 'accepted')
            ),
            newest_grants AS MATERIALIZED (
                SELECT DISTINCT ON (grant_row."Delegator", grant_row."WorkflowKey")
                       grant_row."Id", grant_row."Delegator", grant_row."WorkflowKey"
                FROM my_delegations grant_row
                ORDER BY grant_row."Delegator", grant_row."WorkflowKey",
                         grant_row."ValidFrom" DESC, grant_row."Id" DESC
            ),
            {keyedInstances}
            task_candidates AS MATERIALIZED (
                SELECT {candidateColumns}
                FROM flowbit.user_tasks ut
                WHERE ut."Status" = 'active'
                  AND ut."Assignee" IS NOT NULL
                  AND lower(ut."Assignee") = lower(@user){candidateFilter}
                UNION ALL
                SELECT {candidateColumns}
                FROM flowbit.user_tasks ut
                WHERE ut."Status" = 'active'
                  AND ut."Assignee" IS NULL
                  AND flowbit.lower_text_array(ut."Roles") && @lowerRoles{candidateFilter}
                UNION ALL
                -- No role, so never in the selection above.
                SELECT {candidateColumns}
                FROM flowbit.user_tasks ut
                WHERE ut."Status" = 'active'
                  AND ut."Assignee" IS NULL
                  AND cardinality(ut."Roles") = 0{candidateFilter}
                UNION ALL
                -- A task has one owner, so it meets at most one delegator.
                SELECT {candidateColumns}
                FROM (SELECT DISTINCT lower(grant_row."Delegator") AS "Owner" FROM my_delegations grant_row) delegator
                JOIN flowbit.user_tasks ut
                  ON lower(COALESCE(ut."Assignee", ut."ClaimedBy")) = delegator."Owner"
                WHERE ut."Status" = 'active'
                  AND (ut."Assignee" IS NOT NULL OR ut."ClaimedBy" IS NOT NULL)
                  AND NOT COALESCE(ut."Assignee" IS NOT NULL AND lower(ut."Assignee") = lower(@user), FALSE)
                  AND NOT COALESCE(ut."Assignee" IS NULL
                                   AND (cardinality(ut."Roles") = 0
                                        OR flowbit.lower_text_array(ut."Roles") && @lowerRoles), FALSE){candidateFilter}
            ),
            bypass_nodes AS MATERIALIZED (
                SELECT DISTINCT wd."Id" AS "WorkflowDefinitionId",
                       (bypass_flow->>'sourceRef')::integer AS "NodeId"
                FROM (
                    SELECT DISTINCT claimed_instance."WorkflowDefinitionId"
                    FROM task_candidates claimed
                    JOIN flowbit.workflow_instances claimed_instance
                      ON claimed_instance."Id" = claimed."InstanceId"
                    WHERE claimed."Assignee" IS NULL
                      AND claimed."RequiresClaim"
                      AND claimed."ClaimedBy" IS NOT NULL
                      AND lower(claimed."ClaimedBy") <> lower(@user)
                ) claimed_definition
                JOIN flowbit.workflow_definitions wd ON wd."Id" = claimed_definition."WorkflowDefinitionId"
                CROSS JOIN LATERAL jsonb_array_elements(
                    CASE
                        WHEN jsonb_typeof(wd."Definition"->'sequenceFlows') = 'array'
                        THEN wd."Definition"->'sequenceFlows'
                        ELSE '[]'::jsonb
                    END) AS bypass_flow
                WHERE COALESCE((bypass_flow->>'isSelectable')::boolean, TRUE)
                  AND NOT COALESCE((bypass_flow->>'isDefault')::boolean, FALSE)
                  AND COALESCE((bypass_flow->>'canActWithoutClaim')::boolean, FALSE)
            ),
            base_candidates AS MATERIALIZED (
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
                FROM task_candidates ut
                JOIN flowbit.workflow_instances w ON ut."InstanceId" = w."Id"
                JOIN flowbit.workflow_definitions wd ON w."WorkflowDefinitionId" = wd."Id"
                LEFT JOIN flowbit.multi_instance_executions mie ON mie."Id" = ut."MultiInstanceExecutionId"
                LEFT JOIN newest_grants delegation
                       ON delegation."Delegator" = COALESCE(ut."Assignee", ut."ClaimedBy")
                      AND delegation."WorkflowKey" = w."WorkflowKey"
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
            eligible AS MATERIALIZED (
                -- A task of an execution without one item per actor is its own representative.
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
                       candidate."Priority"
                FROM visible_candidates candidate
                WHERE NOT candidate."OnePerActor"
                UNION ALL
                -- One item per actor: one representative for each execution and represented
                -- actor, assigned first, then claimed, then the newest.
                SELECT ranked."Id",
                       ranked."InstanceId",
                       ranked."MultiInstanceExecutionId",
                       ranked."DelegationId",
                       ranked."ActingFor",
                       ranked."TaskCreatedAt",
                       ranked."TaskUpdatedAt",
                       ranked."InstanceCreatedAt",
                       ranked."InstanceUpdatedAt",
                       ranked."DueAt",
                       ranked."Priority"
                FROM (
                    SELECT candidate.*,
                           ROW_NUMBER() OVER (
                               PARTITION BY candidate."MultiInstanceExecutionId",
                                            lower(COALESCE(candidate."ActingFor", @user))
                               ORDER BY
                                   CASE
                                       WHEN lower(candidate."Assignee") =
                                            lower(COALESCE(candidate."ActingFor", @user)) THEN 0
                                       WHEN lower(candidate."ClaimedBy") =
                                            lower(COALESCE(candidate."ActingFor", @user)) THEN 1
                                       ELSE 2
                                   END,
                                   candidate."TaskUpdatedAt" DESC,
                                   candidate."Id" DESC
                           ) AS inbox_rank
                    FROM visible_candidates candidate
                    WHERE candidate."OnePerActor"
                ) ranked
                WHERE ranked.inbox_rank = 1
            )
            """;

        var skip = (page - 1) * pageSize;
        var pageArgs = new List<(string Name, object Value)>(args)
        {
            ("pendingTask", UserTaskStatuses.Pending),
            ("cancelledTask", UserTaskStatuses.Cancelled),
            ("take", pageSize),
            ("skip", skip)
        };
        // One statement returns the total and the page, so they read one snapshot without a
        // repeatable-read transaction. The total is joined to the page's rows: a page past the
        // end still returns one row, which carries the total and no task. The page's variables
        // and multi-instance counts are materialized so each is computed once: a generic plan
        // otherwise aggregated them again for every row of the page.
        var rows = await SearchReadScope.RunAsync(dbContext, SearchOptions, ct => dbContext.Database
            .SqlQueryRaw<InboxPageRow>(
                $"""
                {eligibleCte},
                inbox_total AS (
                    SELECT COUNT(*) AS "TotalCount" FROM eligible
                ),
                page_task_ids AS MATERIALIZED (
                    SELECT e."Id", e."InstanceId", e."MultiInstanceExecutionId",
                           e."DelegationId", e."ActingFor",
                           e."TaskCreatedAt", e."TaskUpdatedAt",
                           e."InstanceCreatedAt", e."InstanceUpdatedAt",
                           e."DueAt", e."Priority"
                    FROM eligible e
                    ORDER BY {eligibleOrderBy}
                    LIMIT @take OFFSET @skip
                ),
                page_instances AS (
                    SELECT DISTINCT page."InstanceId"
                    FROM page_task_ids page
                ),
                variable_values AS MATERIALIZED (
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
                mi_task_counts AS MATERIALIZED (
                    SELECT task."MultiInstanceExecutionId" AS "ExecutionId",
                           (COUNT(*) FILTER (WHERE task."Status" = @activeTask))::integer AS "ActiveCount",
                           (COUNT(*) FILTER (WHERE task."Status" = @pendingTask))::integer AS "PendingCount",
                           (COUNT(*) FILTER (WHERE task."Status" = @cancelledTask))::integer AS "CancelledCount"
                    FROM flowbit.user_tasks task
                    JOIN page_executions page
                      ON page."ExecutionId" = task."MultiInstanceExecutionId"
                    GROUP BY task."MultiInstanceExecutionId"
                ),
                mi_flow_counts AS MATERIALIZED (
                    SELECT flow."ExecutionId",
                           jsonb_object_agg(
                               flow."FlowId"::text,
                               flow."CompletedCount"
                               ORDER BY flow."FlowId") AS "FlowCountsJson"
                    FROM flowbit.multi_instance_flow_counts flow
                    JOIN page_executions page ON page."ExecutionId" = flow."ExecutionId"
                    GROUP BY flow."ExecutionId"
                )
                SELECT inbox_total."TotalCount" AS "TotalCount",
                       w."Id" AS "InstanceId",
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
                FROM inbox_total
                LEFT JOIN (
                    page_task_ids page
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
                ) ON TRUE
                ORDER BY {pageOrderBy}
                """,
                BuildParameters(pageArgs))
            .ToListAsync(ct), cancellationToken);

        var totalCount = rows.Count > 0 ? rows[0].TotalCount : 0;
        var items = rows
            .Where(row => row.UserTaskId is not null)
            .Select(ToInboxListItem)
            .ToList();
        return new PagedResult<InboxListItem>(items, page, pageSize, totalCount);
    }

    public Task<PagedResult<ManagedUserTaskRecord>> ListManageableUserTasksAsync(
        IReadOnlyCollection<string> managerRoles, long? taskId, long? instanceId,
        long? workflowId, string? workflowKey, string? businessKey, int? nodeId,
        string? nodeExternalId, string? owner, string? ownership,
        VariableFilterExpression? variableFilter, int page, int pageSize,
        CancellationToken cancellationToken) =>
        ListManageableUserTasksAsync(managerRoles, taskId, instanceId, workflowId, workflowKey,
            businessKey, nodeId, nodeExternalId, owner, ownership, variableFilter, page, pageSize,
            cancellationToken, status: null);

    public async Task<PagedResult<ManagedUserTaskRecord>> ListManageableUserTasksAsync(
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
        CancellationToken cancellationToken,
        string? status)
    {
        var lowerRoles = managerRoles
            .Where(role => !string.IsNullOrWhiteSpace(role))
            .Select(role => role.Trim().ToLowerInvariant())
            .Distinct()
            .ToArray();
        // The caller may assign a version's active tasks when it holds one of its
        // taskAssignmentRoles, and manage the roles of its active and pending tasks when it holds
        // one of its taskRoleManagementRoles. Both depend only on the version, so the first stage
        // decides them once for each version (PERF-01) instead of once for each task, and keeps
        // only the versions where either holds.
        const string manageableDefinitions = """
            WITH manageable_definitions AS MATERIALIZED (
                SELECT decided."Id", decided."CanAssign", decided."CanManageRoles"
                FROM (
                    SELECT d."Id",
                           EXISTS (
                               SELECT 1
                               FROM jsonb_array_elements_text(
                                   CASE
                                       WHEN jsonb_typeof(d."Definition" -> 'taskAssignmentRoles') = 'array'
                                       THEN d."Definition" -> 'taskAssignmentRoles'
                                       ELSE '[]'::jsonb
                                   END) AS manager_role
                               WHERE lower(manager_role) = ANY(@lowerManagerRoles)
                           ) AS "CanAssign",
                           EXISTS (
                               SELECT 1
                               FROM jsonb_array_elements_text(CASE
                                       WHEN jsonb_typeof(d."Definition" -> 'taskRoleManagementRoles') = 'array'
                                       THEN d."Definition" -> 'taskRoleManagementRoles'
                                       ELSE '[]'::jsonb
                                   END) AS manager_role
                               WHERE lower(manager_role) = ANY(@lowerManagerRoles)
                           ) AS "CanManageRoles"
                    FROM flowbit.workflow_definitions d
                ) decided
                WHERE decided."CanAssign" OR decided."CanManageRoles"
            )
            """;
        // An item of a multi-instance task counts only while its execution is active. The test
        // names the task's own column: the foreign key makes it equal to mie."Id" IS NULL, but
        // PostgreSQL estimated that from the execution table, as almost no row, and so joined
        // 250,000 open tasks to their instances one at a time (PERF-01). Task distribution too.
        var where = new StringBuilder("""
            WHERE w."Status" = @runningInstance
              AND ut."Status" = ANY(@taskStatuses)
              AND token."Status" = @activeToken
              AND (ut."MultiInstanceExecutionId" IS NULL OR mie."Status" = @activeExecution)
              AND ((ut."Status" = 'active' AND manageable."CanAssign") OR manageable."CanManageRoles")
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
            JOIN manageable_definitions manageable ON manageable."Id" = w."WorkflowDefinitionId"
            JOIN flowbit.execution_tokens token ON token."Id" = ut."TokenId"
            LEFT JOIN flowbit.multi_instance_executions mie ON mie."Id" = ut."MultiInstanceExecutionId"
            """;
        var pageArgs = new List<(string Name, object Value)>(args)
        {
            ("take", pageSize),
            ("skip", (page - 1) * pageSize)
        };
        var (totalCount, tasks) = await SearchReadScope.RunAsync(dbContext, SearchOptions, async ct =>
        {
            var count = await dbContext.Database
                .SqlQueryRaw<long>(
                    $"{manageableDefinitions} SELECT COUNT(*) AS \"Value\" {from} {where}",
                    BuildParameters(args))
                .SingleAsync(ct);
            var pageTasks = await dbContext.UserTasks
                .FromSqlRaw(
                    $"{manageableDefinitions} SELECT ut.* {from} {where} ORDER BY ut.\"UpdatedAt\" DESC, ut.\"Id\" DESC LIMIT @take OFFSET @skip",
                    BuildParameters(pageArgs))
                .AsNoTracking()
                .ToListAsync(ct);
            return (count, pageTasks);
        }, cancellationToken);

        return new PagedResult<ManagedUserTaskRecord>(
            await ToManagedUserTaskRecordsAsync(tasks, false, cancellationToken),
            page,
            pageSize,
            totalCount);
    }

    public async Task<PagedResult<ManagedUserTaskRecord>> ListDistributableUserTasksAsync(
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
        int pageSize,
        CancellationToken cancellationToken)
    {
        var where = new StringBuilder("""
            WHERE w."Status" = @runningInstance
              AND w."WorkflowKey" = @distributionWorkflowKey
              AND ut."Status" = @activeTask
              AND token."Status" = @activeToken
              AND (ut."MultiInstanceExecutionId" IS NULL OR mie."Status" = @activeExecution)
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
        var pageArgs = new List<(string Name, object Value)>(args)
        {
            ("take", pageSize),
            ("skip", (page - 1) * pageSize)
        };
        var (totalCount, tasks) = await SearchReadScope.RunAsync(dbContext, SearchOptions, async ct =>
        {
            var count = await dbContext.Database
                .SqlQueryRaw<long>(
                    $"SELECT COUNT(*) AS \"Value\" {from} {where}",
                    BuildParameters(args))
                .SingleAsync(ct);
            var pageTasks = await dbContext.UserTasks
                .FromSqlRaw(
                    $"SELECT ut.* {from} {where} ORDER BY ut.\"UpdatedAt\" DESC, ut.\"Id\" DESC LIMIT @take OFFSET @skip",
                    BuildParameters(pageArgs))
                .AsNoTracking()
                .ToListAsync(ct);
            return (count, pageTasks);
        }, cancellationToken);

        return new PagedResult<ManagedUserTaskRecord>(
            await ToManagedUserTaskRecordsAsync(tasks, includeVariables, cancellationToken),
            page,
            pageSize,
            totalCount);
    }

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
                      FROM bypass_nodes bypass
                      WHERE bypass."WorkflowDefinitionId" = w."WorkflowDefinitionId"
                        AND bypass."NodeId" = ut."NodeId"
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
#pragma warning restore EF1002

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

    private static void AppendInstanceCursor(
        StringBuilder where,
        List<(string Name, object Value)> args,
        IReadOnlyList<InstanceSortCriterion> normalizedSort,
        WorkflowInstanceCursorValues cursor)
    {
        var predicates = new List<string>(normalizedSort.Count);
        var equalities = new List<string>(normalizedSort.Count);
        var addedParameters = new HashSet<string>(StringComparer.Ordinal);
        foreach (var criterion in normalizedSort)
        {
            var (column, parameterName, value) = criterion.Field switch
            {
                InstanceSortField.Id =>
                    ("w.\"Id\"", "cursorId", (object)cursor.Id),
                InstanceSortField.CreatedAt =>
                    ("w.\"CreatedAt\"", "cursorCreatedAt", cursor.CreatedAt),
                InstanceSortField.UpdatedAt =>
                    ("w.\"UpdatedAt\"", "cursorUpdatedAt", cursor.UpdatedAt),
                _ => throw new ArgumentOutOfRangeException(
                    nameof(normalizedSort),
                    criterion.Field,
                    "Unsupported instance sort field.")
            };
            if (addedParameters.Add(parameterName))
            {
                args.Add((parameterName, value));
            }

            var comparison = criterion.Direction == SortDirection.Ascending
                ? ">"
                : "<";
            var prefix = equalities.Count == 0
                ? string.Empty
                : string.Join(" AND ", equalities) + " AND ";
            predicates.Add(
                $"({prefix}{column} {comparison} @{parameterName})");
            equalities.Add($"{column} = @{parameterName}");
        }

        where.Append(" AND (")
            .Append(string.Join(" OR ", predicates))
            .Append(')');
    }

    private static string BuildInstanceOrderBy(IReadOnlyList<InstanceSortCriterion> requested)
    {
        var sort = WorkflowInstanceCursor.NormalizeSort(requested);
        var parts = sort.Select(criterion =>
        {
            var column = InstanceSortSqlColumn(criterion.Field);
            return $"{column} {ToSqlDirection(criterion.Direction)}";
        }).ToList();

        return string.Join(", ", parts);
    }

    private static string InstanceSortSqlColumn(InstanceSortField field) =>
        field switch
        {
            InstanceSortField.Id => "w.\"Id\"",
            InstanceSortField.CreatedAt => "w.\"CreatedAt\"",
            InstanceSortField.UpdatedAt => "w.\"UpdatedAt\"",
            _ => throw new ArgumentOutOfRangeException(
                nameof(field),
                field,
                "Unsupported instance sort field.")
        };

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

    private async Task<IReadOnlyList<InstanceListItem>> ToListItemsAsync(
        IReadOnlyList<WorkflowInstanceEntity> entities,
        bool includeVariables,
        CancellationToken cancellationToken)
    {
        if (entities.Count == 0)
        {
            return [];
        }

        // Fetch only the definition name/version (never the JSONB body) for the
        // bounded set of definitions referenced by this page.
        var definitionIds = entities.Select(e => e.WorkflowDefinitionId).Distinct().ToList();
        var definitions = await dbContext.WorkflowDefinitions.AsNoTracking()
            .Where(d => definitionIds.Contains(d.Id))
            .Select(d => new { d.Id, d.Name, d.Version })
            .ToDictionaryAsync(d => d.Id, cancellationToken);

        var instanceIds = entities.Select(e => e.Id).Distinct().ToList();
        var tokens = await dbContext.ExecutionTokens.AsNoTracking()
            .Where(t => instanceIds.Contains(t.InstanceId))
            .OrderBy(t => t.Id)
            .ToListAsync(cancellationToken);
        var tokensByInstance = tokens
            .GroupBy(t => t.InstanceId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<ExecutionTokenEntity>)g.ToList());
        var currentTasks = await dbContext.UserTasks.AsNoTracking()
            .Where(task =>
                instanceIds.Contains(task.InstanceId)
                && (task.Status == UserTaskStatuses.Active
                    || task.Status == UserTaskStatuses.Pending))
            .Select(task => new
            {
                task.Id,
                task.TokenId,
                task.NodeId,
                task.Status,
                task.UpdatedAt
            })
            .ToListAsync(cancellationToken);
        var taskByTokenAndNode = currentTasks
            .GroupBy(task => (task.TokenId, task.NodeId))
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderBy(task => task.Status == UserTaskStatuses.Active ? 0 : 1)
                    .ThenByDescending(task => task.UpdatedAt)
                    .ThenByDescending(task => task.Id)
                    .First().Id);
        var currentMultiInstances = await dbContext.MultiInstanceExecutions.AsNoTracking()
            .Where(execution =>
                instanceIds.Contains(execution.InstanceId)
                && execution.Status == MultiInstanceExecutionStatuses.Active)
            .Select(execution => new
            {
                execution.Id,
                execution.TokenId,
                execution.NodeId,
                execution.ActivityKind,
                execution.ActivationId,
                execution.UpdatedAt
            })
            .ToListAsync(cancellationToken);
        var multiByTokenAndNode = currentMultiInstances
            .Where(execution => execution.ActivityKind == "userTask")
            .GroupBy(execution => (execution.TokenId, execution.NodeId))
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderByDescending(execution => execution.UpdatedAt)
                    .ThenByDescending(execution => execution.Id)
                    .First().Id);
        // An automatic body belongs to exactly one token activation; a token that
        // entered the node again must not inherit an older body's correlation.
        var automaticByActivation = currentMultiInstances
            .Where(execution => execution.ActivityKind != "userTask" && execution.ActivationId is not null)
            .ToDictionary(execution => (execution.TokenId, execution.NodeId, execution.ActivationId!.Value));
        var taskSummaries = await GetUserTaskWorkSummariesAsync(instanceIds, cancellationToken);
        var variablesByInstance = includeVariables
            ? await GetLatestVariableValuesAsync(instanceIds, cancellationToken)
            : null;

        return entities.Select(e =>
        {
            definitions.TryGetValue(e.WorkflowDefinitionId, out var definition);
            if (!tokensByInstance.TryGetValue(e.Id, out var instanceTokens)
                || SelectRepresentativeToken(e.Status, instanceTokens) is not { } token)
            {
                throw new InvalidOperationException($"Workflow instance #{e.Id} has no execution token.");
            }
            var currentTokens = instanceTokens
                .Where(candidate =>
                    candidate.Status != ExecutionTokenStatuses.Merged
                    && (candidate.Status == ExecutionTokenStatuses.Active
                        || candidate.Id == token.Id))
                .OrderBy(candidate => candidate.Id)
                .ToList();
            var executionPositions = currentTokens.Select(candidate =>
            {
                taskByTokenAndNode.TryGetValue(
                    (candidate.Id, candidate.NodeId),
                    out var userTaskId);
                multiByTokenAndNode.TryGetValue(
                    (candidate.Id, candidate.NodeId),
                    out var multiInstanceExecutionId);
                automaticByActivation.TryGetValue(
                    (candidate.Id, candidate.NodeId, candidate.ActivationId),
                    out var automatic);
                return new InstanceExecutionPositionRecord(
                    candidate.Id,
                    candidate.NodeId,
                    candidate.NodeName,
                    candidate.NodeExternalId,
                    candidate.NodeType,
                    candidate.Status,
                    candidate.ArrivedViaFlowId,
                    candidate.TerminationReason,
                    userTaskId == 0 ? null : userTaskId,
                    multiInstanceExecutionId != 0 ? multiInstanceExecutionId : automatic?.Id,
                    candidate.ActivationId == Guid.Empty ? null : candidate.ActivationId,
                    candidate.WaitState,
                    candidate.WaitingJobId,
                    candidate.WaitingTimerSubscriptionId)
                {
                    MultiInstanceActivityKind = multiInstanceExecutionId != 0 ? "userTask" : automatic?.ActivityKind
                };
            }).ToArray();
            InstanceCompletionProjectionRecord? completion = null;
            if (e.Status == WorkflowInstanceStatuses.Completed)
            {
                var terminal = currentTokens
                    .Where(candidate =>
                        candidate.Status == ExecutionTokenStatuses.Completed
                        && candidate.TerminationReason is
                            ExecutionTokenTerminationReasons.NormalEnd
                            or ExecutionTokenTerminationReasons.TerminateEnd)
                    .OrderByDescending(candidate => candidate.UpdatedAt)
                    .ThenByDescending(candidate =>
                        candidate.TerminationReason
                        == ExecutionTokenTerminationReasons.TerminateEnd)
                    .ThenByDescending(candidate => candidate.Id)
                    .FirstOrDefault();
                if (terminal is not null)
                {
                    completion = new InstanceCompletionProjectionRecord(
                        terminal.TerminationReason
                        == ExecutionTokenTerminationReasons.TerminateEnd
                            ? WorkflowCompletionKinds.Terminate
                            : WorkflowCompletionKinds.Normal,
                        terminal.Id,
                        terminal.NodeId,
                        terminal.NodeName,
                        terminal.NodeExternalId,
                        terminal.UpdatedAt);
                }
            }
            taskSummaries.TryGetValue(e.Id, out var taskSummary);
            IReadOnlyDictionary<string, System.Text.Json.JsonElement>? variables = null;
            if (variablesByInstance is not null)
            {
                variables = variablesByInstance.TryGetValue(e.Id, out var values)
                    ? values
                    : new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.OrdinalIgnoreCase);
            }

            return new InstanceListItem(
                e.Id,
                definition?.Id ?? 0,
                e.WorkflowDefinitionId,
                definition?.Name ?? string.Empty,
                definition?.Version ?? 0,
                e.BusinessKey,
                e.BusinessKeyUniqueness,
                token.Id,
                null,
                null,
                null,
                null,
                null,
                token.NodeId,
                token.NodeName,
                token.NodeExternalId,
                token.NodeType,
                [],
                false,
                false,
                e.Status,
                taskSummary?.SoleClaimedBy,
                e.StartedBy,
                e.CreatedAt,
                e.UpdatedAt,
                taskSummary,
                variables,
                null,
                token.FaultCode,
                token.FaultDescription,
                executionPositions,
                completion);
        }).ToList();
    }

    private async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, System.Text.Json.JsonElement>>>
        GetLatestVariableValuesAsync(
            IReadOnlyCollection<long> instanceIds,
            CancellationToken cancellationToken)
    {
        var ids = instanceIds.ToArray();
        var rows = await dbContext.InstanceVariableCurrentValues
            .Where(variable => ids.Contains(variable.InstanceId))
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        return rows
            .GroupBy(variable => variable.InstanceId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyDictionary<string, System.Text.Json.JsonElement>)group.ToDictionary(
                    variable => variable.VariableName,
                    variable => variable.ValueJson.RootElement.Clone(),
                    StringComparer.OrdinalIgnoreCase));
    }

    public async Task<WorkflowInstanceRecord?> GetInstanceAsync(long id, CancellationToken cancellationToken)
    {
        var entity = await dbContext.WorkflowInstances.AsNoTracking()
            .SingleOrDefaultAsync(i => i.Id == id, cancellationToken);
        if (entity is null)
        {
            return null;
        }

        var token = await GetRepresentativeTokenEntityAsync(
            id,
            entity.Status,
            cancellationToken);
        var activeTasks = await dbContext.UserTasks.AsNoTracking()
            .Where(t => t.InstanceId == id && t.Status == UserTaskStatuses.Active)
            .OrderByDescending(t => t.Id)
            .Take(2)
            .ToListAsync(cancellationToken);
        var task = activeTasks.Count == 1 ? activeTasks[0] : null;
        return token is null ? null : ToRecord(entity, token, task);
    }

    public async Task<string?> GetInstanceStatusAsync(
        long id,
        CancellationToken cancellationToken)
    {
        var tracked = dbContext.WorkflowInstances.Local.SingleOrDefault(instance =>
            instance.Id == id);
        if (tracked is not null)
        {
            return tracked.Status;
        }
        return await dbContext.WorkflowInstances.AsNoTracking()
            .Where(instance => instance.Id == id)
            .Select(instance => instance.Status)
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WorkflowReactivationTargetVisitRecord>>
        ListReactivationTargetVisitsAsync(
        long instanceId,
        long workflowDefinitionId,
        CancellationToken cancellationToken)
    {
        var rows = await dbContext.Database
            .SqlQueryRaw<ReactivationTargetVisitRow>(
                """
                SELECT DISTINCT ON (execution."NodeId")
                       execution."Id" AS "NodeExecutionId",
                       execution."WorkflowDefinitionId",
                       execution."ExecutionTokenId",
                       execution."UserTaskId",
                       execution."MultiInstanceExecutionId",
                       execution."NodeId",
                       execution."NodeName",
                       execution."NodeExternalId",
                       execution."NodeType",
                       execution."ExecutionKind",
                       execution."Status",
                       execution."EntryGatewayBranchId",
                       execution."StartedAt",
                       execution."UpdatedAt",
                       execution."CompletedAt"
                FROM flowbit.node_executions AS execution
                WHERE execution."InstanceId" = @instance_id
                  AND execution."WorkflowDefinitionId" = @workflow_definition_id
                  AND execution."NodeType" = @user_task_type
                  AND execution."ExecutionKind" = @node_execution_kind
                  AND execution."UserTaskId" IS NOT NULL
                  AND execution."MultiInstanceExecutionId" IS NULL
                  AND execution."EntryGatewayBranchId" IS NULL
                  AND execution."Status" IN (@completed_status, @cancelled_status)
                ORDER BY execution."NodeId",
                         COALESCE(execution."CompletedAt", execution."UpdatedAt") DESC,
                         execution."Id" DESC
                """,
                new NpgsqlParameter("instance_id", instanceId),
                new NpgsqlParameter("workflow_definition_id", workflowDefinitionId),
                new NpgsqlParameter("user_task_type", BpmnFlowNodeTypes.UserTask),
                new NpgsqlParameter("node_execution_kind", NodeExecutionKinds.Node),
                new NpgsqlParameter("completed_status", NodeExecutionStatuses.Completed),
                new NpgsqlParameter("cancelled_status", NodeExecutionStatuses.Cancelled))
            .ToListAsync(cancellationToken);

        return rows
            .OrderByDescending(row => row.CompletedAt ?? row.UpdatedAt)
            .ThenByDescending(row => row.NodeExecutionId)
            .Select(row => new WorkflowReactivationTargetVisitRecord(
                row.NodeExecutionId,
                row.WorkflowDefinitionId,
                row.ExecutionTokenId,
                row.UserTaskId,
                row.MultiInstanceExecutionId,
                row.NodeId,
                row.NodeName,
                row.NodeExternalId,
                row.NodeType,
                row.ExecutionKind,
                row.Status,
                row.EntryGatewayBranchId,
                row.StartedAt,
                row.UpdatedAt,
                row.CompletedAt))
            .ToArray();
    }

    public async Task<WorkflowReactivationRuntimeStateRecord>
        GetReactivationRuntimeStateAsync(
        long instanceId,
        CancellationToken cancellationToken)
    {
        var row = await dbContext.Database
            .SqlQueryRaw<ReactivationRuntimeStateRow>(
                """
                SELECT
                    (SELECT COUNT(*)
                     FROM flowbit.execution_tokens token
                     WHERE token."InstanceId" = @instance_id
                       AND token."Status" = @active_token_status)
                        AS "ActiveExecutionTokenCount",
                    (SELECT COUNT(*)
                     FROM flowbit.user_tasks task
                     WHERE task."InstanceId" = @instance_id
                       AND task."Status" IN (@active_task_status, @pending_task_status))
                        AS "OpenUserTaskCount",
                    (SELECT COUNT(*)
                     FROM flowbit.node_executions execution
                     WHERE execution."InstanceId" = @instance_id
                       AND execution."Status" IN (
                           @active_node_execution_status,
                           @pending_node_execution_status))
                        AS "OpenNodeExecutionCount",
                    (SELECT COUNT(*)
                     FROM flowbit.multi_instance_executions execution
                     WHERE execution."InstanceId" = @instance_id
                       AND execution."Status" = @active_multi_instance_status)
                        AS "ActiveMultiInstanceExecutionCount",
                    (SELECT COUNT(*)
                     FROM flowbit.gateway_executions execution
                     WHERE execution."InstanceId" = @instance_id
                       AND execution."Status" = @active_gateway_execution_status)
                        AS "ActiveGatewayExecutionCount",
                    (SELECT COUNT(*)
                     FROM flowbit.gateway_branches branch
                     INNER JOIN flowbit.gateway_executions execution
                        ON execution."Id" = branch."ExecutionId"
                     WHERE execution."InstanceId" = @instance_id
                       AND branch."Status" = @active_gateway_branch_status)
                        AS "ActiveGatewayBranchCount",
                    ((SELECT COUNT(*)
                      FROM flowbit.workflow_jobs job
                      WHERE job."InstanceId" = @instance_id
                        AND job."Status" NOT IN (
                            @completed_job_status,
                            @cancelled_job_status,
                            @skipped_job_status))
                     + (SELECT COUNT(*)
                        FROM flowbit.administrative_action_batch_items item
                        WHERE item."InstanceId" = @instance_id
                          AND item."Status" IN (
                              @administrative_item_preparing_status,
                              @administrative_item_eligible_status,
                              @administrative_item_queued_status))
                     + (SELECT COUNT(*)
                        FROM flowbit.instance_variable_update_batch_items item
                        WHERE item."InstanceId" = @instance_id
                          AND item."Status" IN (
                              @variable_item_preparing_status,
                              @variable_item_eligible_status,
                              @variable_item_queued_status))
                     + (SELECT COUNT(*)
                        FROM flowbit.workflow_instance_version_change_batch_items item
                        WHERE item."InstanceId" = @instance_id
                          AND item."Status" IN (
                              @version_item_preparing_status,
                              @version_item_eligible_status,
                              @version_item_queued_status)))
                        AS "NonTerminalWorkflowJobCount",
                    (SELECT COUNT(*)
                     FROM flowbit.workflow_incidents incident
                     WHERE incident."InstanceId" = @instance_id
                       AND incident."Status" = @open_incident_status)
                        AS "OpenIncidentCount",
                    (SELECT COUNT(*)
                     FROM flowbit.timer_subscriptions subscription
                     WHERE subscription."InstanceId" = @instance_id
                       AND subscription."Status" IN (
                           @active_timer_status,
                           @paused_timer_status))
                        AS "ActiveOrPausedTimerSubscriptionCount",
                    (SELECT COUNT(*)
                     FROM flowbit.conditional_boundary_subscriptions subscription
                     WHERE subscription."InstanceId" = @instance_id
                       AND subscription."Status" = @active_conditional_subscription_status)
                        AS "ActiveConditionalBoundarySubscriptionCount",
                    (SELECT COUNT(*)
                     FROM flowbit.signal_subscriptions subscription
                     WHERE subscription."InstanceId" = @instance_id
                       AND subscription."Status" = 'active')
                        AS "ActiveSignalSubscriptionCount",
                    COALESCE(
                        (SELECT array_agg(state."Id" ORDER BY state."Id")
                         FROM flowbit.complex_gateway_states state
                         WHERE state."InstanceId" = @instance_id
                           AND (
                               state."Phase" <> @complex_waiting_for_start_phase
                               OR state."AutomaticActivationCount" <> 0
                               OR cardinality(state."ContributingFlowIds") > 0
                               OR cardinality(state."ActivationDrainStateIds") > 0
                               OR cardinality(state."DrainingTokenIds") > 0
                               OR state."ActiveExecutionId" IS NOT NULL)),
                        ARRAY[]::bigint[])
                        AS "NonResetComplexGatewayStateIds",
                    COALESCE(
                        (SELECT array_agg(token."Id" ORDER BY token."Id")
                         FROM flowbit.execution_tokens token
                         WHERE token."InstanceId" = @instance_id
                           AND (
                               token."ComplexGatewayStateId" IS NOT NULL
                               OR token."ComplexGatewayCycle" IS NOT NULL
                               OR cardinality(token."ComplexDrainStateIds") > 0
                               OR cardinality(token."AutomaticActivationStateIds") > 0)),
                        ARRAY[]::bigint[])
                        AS "RetainedComplexLineageTokenIds"
                """,
                new NpgsqlParameter("instance_id", instanceId),
                new NpgsqlParameter("active_token_status", ExecutionTokenStatuses.Active),
                new NpgsqlParameter("active_task_status", UserTaskStatuses.Active),
                new NpgsqlParameter("pending_task_status", UserTaskStatuses.Pending),
                new NpgsqlParameter(
                    "active_node_execution_status",
                    NodeExecutionStatuses.Active),
                new NpgsqlParameter(
                    "pending_node_execution_status",
                    NodeExecutionStatuses.Pending),
                new NpgsqlParameter(
                    "active_multi_instance_status",
                    MultiInstanceExecutionStatuses.Active),
                new NpgsqlParameter(
                    "active_gateway_execution_status",
                    GatewayExecutionStatuses.Active),
                new NpgsqlParameter(
                    "active_gateway_branch_status",
                    GatewayBranchStatuses.Active),
                new NpgsqlParameter("completed_job_status", WorkflowJobStatuses.Completed),
                new NpgsqlParameter("cancelled_job_status", WorkflowJobStatuses.Cancelled),
                new NpgsqlParameter("skipped_job_status", WorkflowJobStatuses.Skipped),
                new NpgsqlParameter(
                    "administrative_item_preparing_status",
                    AdministrativeActionBatchItemStatuses.Preparing),
                new NpgsqlParameter(
                    "administrative_item_eligible_status",
                    AdministrativeActionBatchItemStatuses.Eligible),
                new NpgsqlParameter(
                    "administrative_item_queued_status",
                    AdministrativeActionBatchItemStatuses.Queued),
                new NpgsqlParameter(
                    "variable_item_preparing_status",
                    InstanceVariableUpdateBatchItemStatuses.Preparing),
                new NpgsqlParameter(
                    "variable_item_eligible_status",
                    InstanceVariableUpdateBatchItemStatuses.Eligible),
                new NpgsqlParameter(
                    "variable_item_queued_status",
                    InstanceVariableUpdateBatchItemStatuses.Queued),
                new NpgsqlParameter(
                    "version_item_preparing_status",
                    InstanceVersionChangeBatchItemStatuses.Preparing),
                new NpgsqlParameter(
                    "version_item_eligible_status",
                    InstanceVersionChangeBatchItemStatuses.Eligible),
                new NpgsqlParameter(
                    "version_item_queued_status",
                    InstanceVersionChangeBatchItemStatuses.Queued),
                new NpgsqlParameter("open_incident_status", WorkflowIncidentStatuses.Open),
                new NpgsqlParameter("active_timer_status", TimerSubscriptionStatuses.Active),
                new NpgsqlParameter("paused_timer_status", TimerSubscriptionStatuses.Paused),
                new NpgsqlParameter(
                    "active_conditional_subscription_status",
                    ConditionalBoundarySubscriptionStatuses.Active),
                new NpgsqlParameter(
                    "complex_waiting_for_start_phase",
                    ComplexGatewayStatePhases.WaitingForStart))
            .SingleAsync(cancellationToken);

        return new WorkflowReactivationRuntimeStateRecord(
            row.ActiveExecutionTokenCount,
            row.OpenUserTaskCount,
            row.OpenNodeExecutionCount,
            row.ActiveMultiInstanceExecutionCount,
            row.ActiveGatewayExecutionCount,
            row.ActiveGatewayBranchCount,
            row.NonTerminalWorkflowJobCount,
            row.OpenIncidentCount,
            row.ActiveOrPausedTimerSubscriptionCount,
            row.ActiveConditionalBoundarySubscriptionCount,
            row.NonResetComplexGatewayStateIds,
            row.RetainedComplexLineageTokenIds,
            row.ActiveSignalSubscriptionCount);
    }

    public async Task<WorkflowInstanceRecord?> GetInstanceForUpdateAsync(
        long id,
        bool lockActiveUserTask,
        CancellationToken cancellationToken,
        bool bypassCallFence = false)
    {
        var entity = await dbContext.WorkflowInstances
            .FromSqlInterpolated($"SELECT * FROM flowbit.workflow_instances WHERE \"Id\" = {id} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (entity is null)
        {
            return null;
        }

        // A root skips this query, so an instance outside a call tree pays nothing.
        if (entity.CallRootInstanceId is not null && !bypassCallFence)
        {
            await EnsureCallFenceAsync(entity, cancellationToken);
        }

        // Preserve the mutation lock hierarchy for every instance transaction:
        // instance -> active gateway executions/states/branches -> active tokens -> multi-instance
        // executions -> user tasks. Stable id ordering also keeps independently
        // addressed task/branch operations from introducing lock-order cycles.
        _ = await dbContext.GatewayExecutions
            .FromSqlInterpolated($"SELECT * FROM flowbit.gateway_executions WHERE \"InstanceId\" = {id} AND \"Status\" = {GatewayExecutionStatuses.Active} ORDER BY \"Id\" FOR UPDATE")
            .ToListAsync(cancellationToken);
        _ = await dbContext.ComplexGatewayStates
            .FromSqlInterpolated($"""
                SELECT *
                FROM flowbit.complex_gateway_states
                WHERE "InstanceId" = {id}
                ORDER BY "Id"
                FOR UPDATE
                """)
            .ToListAsync(cancellationToken);
        _ = await dbContext.GatewayBranches
            .FromSqlInterpolated($"""
                SELECT *
                FROM flowbit.gateway_branches
                WHERE "ExecutionId" IN (
                    SELECT "Id"
                    FROM flowbit.gateway_executions
                    WHERE "InstanceId" = {id} AND "Status" = {GatewayExecutionStatuses.Active})
                  AND "Status" = {GatewayBranchStatuses.Active}
                ORDER BY "Id"
                FOR UPDATE
                """)
            .ToListAsync(cancellationToken);
        var tokens = await dbContext.ExecutionTokens
            .FromSqlInterpolated($"SELECT * FROM flowbit.execution_tokens WHERE \"InstanceId\" = {id} AND \"Status\" = {ExecutionTokenStatuses.Active} ORDER BY \"Id\" FOR UPDATE")
            .ToListAsync(cancellationToken);
        _ = await dbContext.MultiInstanceExecutions
            .FromSqlInterpolated($"SELECT * FROM flowbit.multi_instance_executions WHERE \"InstanceId\" = {id} AND \"Status\" = {MultiInstanceExecutionStatuses.Active} ORDER BY \"Id\" FOR UPDATE")
            .ToListAsync(cancellationToken);
        var token = SelectRepresentativeToken(entity.Status, tokens);
        if (entity.Status != WorkflowInstanceStatuses.Running || token is null)
        {
            token = await GetRepresentativeTokenEntityAsync(
                id,
                entity.Status,
                cancellationToken);
        }
        UserTaskEntity? task = null;
        if (lockActiveUserTask)
        {
            var lockedTasks = await dbContext.UserTasks
                .FromSqlInterpolated($"SELECT * FROM flowbit.user_tasks WHERE \"InstanceId\" = {id} AND \"Status\" IN ({UserTaskStatuses.Active}, {UserTaskStatuses.Pending}) ORDER BY \"Id\" FOR UPDATE")
                .ToListAsync(cancellationToken);
            var activeTasks = lockedTasks
                .Where(candidate => candidate.Status == UserTaskStatuses.Active)
                .ToList();
            // Singular compatibility callers must not silently bind to an
            // arbitrary branch when parallel execution exposes multiple tasks.
            task = activeTasks.Count == 1 ? activeTasks[0] : null;
        }
        return token is null ? null : ToRecord(entity, token, task);
    }

    public async Task<ExecutionTokenRecord?> GetExecutionTokenAsync(
        long tokenId,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        var tracked = dbContext.ExecutionTokens.Local.SingleOrDefault(entity => entity.Id == tokenId);
        if (tracked is not null)
        {
            return ToRecord(tracked);
        }
        var entity = forUpdate
            ? await dbContext.ExecutionTokens
                .FromSqlInterpolated($"SELECT * FROM flowbit.execution_tokens WHERE \"Id\" = {tokenId} FOR UPDATE")
                .SingleOrDefaultAsync(cancellationToken)
            : await dbContext.ExecutionTokens.AsNoTracking()
                .SingleOrDefaultAsync(token => token.Id == tokenId, cancellationToken);
        return entity is null ? null : ToRecord(entity);
    }

    public async Task<IReadOnlyList<ExecutionTokenRecord>> GetExecutionTokensAsync(
        IReadOnlyCollection<long> tokenIds,
        CancellationToken cancellationToken)
    {
        if (tokenIds.Count == 0)
        {
            return [];
        }

        var distinctIds = tokenIds.Distinct().ToArray();
        var local = dbContext.ExecutionTokens.Local
            .Where(token => distinctIds.Contains(token.Id))
            .ToList();
        var localIds = local.Select(token => token.Id).ToHashSet();
        var missingIds = distinctIds.Where(id => !localIds.Contains(id)).ToArray();
        var persisted = missingIds.Length == 0
            ? []
            : await dbContext.ExecutionTokens
                .Where(token => missingIds.Contains(token.Id))
                .OrderBy(token => token.Id)
                .ToListAsync(cancellationToken);
        return persisted
            .Concat(local)
            .Distinct()
            .OrderBy(token => token.Id)
            .Select(ToRecord)
            .ToList();
    }

    public async Task<IReadOnlyList<ExecutionTokenRecord>> GetExecutionTokensForUpdateAsync(
        IReadOnlyCollection<long> tokenIds,
        CancellationToken cancellationToken)
    {
        if (tokenIds.Count == 0)
        {
            return [];
        }

        var distinctIds = tokenIds.Distinct().Order().ToArray();
        var entities = await dbContext.ExecutionTokens
            .FromSqlInterpolated(
                $"""
                SELECT *
                FROM flowbit.execution_tokens
                WHERE "Id" = ANY ({distinctIds})
                ORDER BY "Id"
                FOR UPDATE
                """)
            .ToListAsync(cancellationToken);
        return entities.Select(ToRecord).ToList();
    }

    // Tracked entities hold a mutation's changes, some not yet flushed, so a read inside its
    // transaction lays them over the stored rows. A snapshot read follows a commit and locks
    // nothing: what is still tracked is only as new as that commit, the snapshot may be
    // newer, and the read's other rows come from the snapshot alone. So it lays nothing over.
    private IEnumerable<TEntity> TrackedOverlay<TEntity>(DbSet<TEntity> set)
        where TEntity : class =>
        dbContext.InSnapshotRead ? [] : set.Local;

    public async Task<IReadOnlyList<ExecutionTokenRecord>> ListExecutionTokensAsync(
        long instanceId,
        string? status,
        CancellationToken cancellationToken)
    {
        IQueryable<ExecutionTokenEntity> query =
            status == ExecutionTokenStatuses.Active
                ? dbContext.ExecutionTokens
                : dbContext.ExecutionTokens.AsNoTracking();
        query = query
            .Where(token => token.InstanceId == instanceId);
        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(token => token.Status == status);
        }
        var entities = await query
            .OrderBy(token => token.Id)
            .ToListAsync(cancellationToken);
        var byId = entities.ToDictionary(token => token.Id);
        foreach (var tracked in TrackedOverlay(dbContext.ExecutionTokens).Where(token => token.InstanceId == instanceId))
        {
            byId[tracked.Id] = tracked;
        }

        return byId.Values
            .Where(token => string.IsNullOrWhiteSpace(status) || token.Status == status)
            .OrderBy(token => token.Id)
            .Select(ToRecord)
            .ToList();
    }

    public async Task<IReadOnlyList<ExecutionTokenRecord>> ListActiveConditionalWaitTokensAsync(
        long instanceId,
        IReadOnlyCollection<int> nodeIds,
        long? onlyTokenId,
        CancellationToken cancellationToken)
    {
        if (nodeIds.Count == 0)
        {
            return [];
        }

        var distinctNodeIds = nodeIds.Distinct().ToArray();
        var query = dbContext.ExecutionTokens.Where(token =>
            token.InstanceId == instanceId
            && token.Status == ExecutionTokenStatuses.Active
            && distinctNodeIds.Contains(token.NodeId)
            && token.NodeType == BpmnFlowNodeTypes.IntermediateConditionalCatchEvent
            && token.WaitState == null
            && token.WaitingJobId == null);
        if (onlyTokenId is not null)
        {
            query = query.Where(token => token.Id == onlyTokenId.Value);
        }

        var entities = await query.OrderBy(token => token.Id).ToListAsync(cancellationToken);
        var byId = entities.ToDictionary(token => token.Id);
        foreach (var tracked in dbContext.ExecutionTokens.Local.Where(token =>
                     token.InstanceId == instanceId
                     && token.Status == ExecutionTokenStatuses.Active
                     && distinctNodeIds.Contains(token.NodeId)
                     && token.NodeType == BpmnFlowNodeTypes.IntermediateConditionalCatchEvent
                     && token.WaitState is null
                     && token.WaitingJobId is null
                     && (onlyTokenId is null || token.Id == onlyTokenId.Value)))
        {
            byId[tracked.Id] = tracked;
        }

        return byId.Values
            .OrderBy(token => token.Id)
            .Select(ToRecord)
            .ToArray();
    }

    public async Task<IReadOnlyList<ExecutionTokenRecord>> ListCurrentExecutionTokensAsync(
        long instanceId,
        long representativeTokenId,
        CancellationToken cancellationToken)
    {
        var entities = await dbContext.ExecutionTokens.AsNoTracking()
            .Where(token =>
                token.InstanceId == instanceId
                && (token.Status == ExecutionTokenStatuses.Active
                    || token.Id == representativeTokenId))
            .OrderBy(token => token.Id)
            .ToListAsync(cancellationToken);
        var byId = entities.ToDictionary(token => token.Id);
        foreach (var tracked in dbContext.ExecutionTokens.Local.Where(token =>
                     token.InstanceId == instanceId))
        {
            byId[tracked.Id] = tracked;
        }
        return byId.Values
            .OrderBy(token => token.Id)
            .Select(ToRecord)
            .ToList();
    }

    public async Task<ExecutionTokenRecord> AddExecutionTokenAsync(
        long instanceId,
        CurrentNodeSnapshot node,
        long? gatewayBranchId,
        int? arrivedViaFlowId,
        NodeExecutionActorRecord triggeredBy,
        CancellationToken cancellationToken,
        int automaticActivationCount = 0,
        IReadOnlyCollection<long>? automaticActivationStateIds = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(automaticActivationCount);
        var instance = dbContext.WorkflowInstances.Local.SingleOrDefault(entity => entity.Id == instanceId)
            ?? await dbContext.WorkflowInstances.SingleAsync(entity => entity.Id == instanceId, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var token = NewToken(
            instance,
            node,
            now,
            automaticActivationCount,
            automaticActivationStateIds);
        token.GatewayBranchId = gatewayBranchId;
        token.ArrivedViaFlowId = arrivedViaFlowId;
        dbContext.ExecutionTokens.Add(token);
        await dbContext.SaveChangesAsync(cancellationToken);
        UserTaskEntity? task = null;
        if (node.Type == BpmnFlowNodeTypes.UserTask && !node.IsMultiInstance)
        {
            task = NewUserTask(
                instance,
                token,
                node,
                now,
                status: node.AsyncBefore ? UserTaskStatuses.Pending : UserTaskStatuses.Active);
            task.DueAt ??= await ResolveWorkingDueAtAsync(instance.Id, node, now, cancellationToken);
            task.RolePolicy = await CreateRolePolicyAsync(instance, node, now, cancellationToken);
            dbContext.UserTasks.Add(task);
        }
        if (!IsAutomaticMultiInstance(node))
        {
            var nodeExecutionStatus = node.AsyncBefore
                ? NodeExecutionStatuses.Pending
                : NodeExecutionStatuses.Active;
            var nodeExecution = NewNodeExecution(
                instance,
                token,
                node,
                NodeExecutionKinds.Node,
                nodeExecutionStatus,
                gatewayBranchId,
                arrivedViaFlowId,
                triggeredBy,
                now,
                task);
            dbContext.NodeExecutions.Add(nodeExecution);
            token.CurrentNodeExecution = nodeExecution;
        }
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToRecord(token);
    }

    public async Task<IReadOnlyList<ExecutionTokenRecord>> AddExecutionTokensAsync(
        long instanceId,
        IReadOnlyList<ExecutionTokenCreateRecord> creates,
        CancellationToken cancellationToken)
    {
        if (creates.Count == 0)
        {
            return [];
        }

        var instance = dbContext.WorkflowInstances.Local.SingleOrDefault(entity =>
                entity.Id == instanceId)
            ?? await dbContext.WorkflowInstances.SingleAsync(entity =>
                entity.Id == instanceId, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var tokens = creates.Select(create =>
        {
            ArgumentOutOfRangeException.ThrowIfNegative(create.AutomaticActivationCount);
            var token = NewToken(
                instance,
                create.Node,
                now,
                create.AutomaticActivationCount,
                create.AutomaticActivationStateIds);
            token.GatewayBranchId = create.GatewayBranchId;
            token.ArrivedViaFlowId = create.ArrivedViaFlowId;
            return token;
        }).ToArray();

        dbContext.ExecutionTokens.AddRange(tokens);
        await dbContext.SaveChangesAsync(cancellationToken);

        for (var index = 0; index < creates.Count; index++)
        {
            var create = creates[index];
            var token = tokens[index];
            // Automatic bodies have no parent visit, including queued entry and
            // entry failures before any items exist. Their item repository owns
            // every automaticActivityItem visit after successful initialization.
            if (IsAutomaticMultiInstance(create.Node)) continue;
            UserTaskEntity? task = null;
            if (create.Node.Type == BpmnFlowNodeTypes.UserTask
                && !create.Node.IsMultiInstance)
            {
                task = NewUserTask(
                    instance,
                    token,
                    create.Node,
                    now,
                    status: create.Node.AsyncBefore
                        ? UserTaskStatuses.Pending
                        : UserTaskStatuses.Active);
                task.DueAt ??= await ResolveWorkingDueAtAsync(instance.Id, create.Node, now, cancellationToken);
                task.RolePolicy = await CreateRolePolicyAsync(instance, create.Node, now, cancellationToken);
                dbContext.UserTasks.Add(task);
            }
            var nodeExecution = NewNodeExecution(
                instance,
                token,
                create.Node,
                NodeExecutionKinds.Node,
                create.Node.AsyncBefore
                    ? NodeExecutionStatuses.Pending
                    : NodeExecutionStatuses.Active,
                create.GatewayBranchId,
                create.ArrivedViaFlowId,
                create.TriggeredBy,
                now,
                task);
            dbContext.NodeExecutions.Add(nodeExecution);
            token.CurrentNodeExecution = nodeExecution;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return tokens.Select(ToRecord).ToArray();
    }

    public async Task<IReadOnlyList<ExecutionTokenRecord>> AddGatewayBranchTokensAsync(
        long instanceId,
        CurrentNodeSnapshot gateway,
        long? parentBranchId,
        IReadOnlyList<long> gatewayBranchIds,
        IReadOnlyCollection<long> complexDrainStateIds,
        NodeExecutionActorRecord triggeredBy,
        CancellationToken cancellationToken,
        int automaticActivationCount = 0,
        IReadOnlyCollection<long>? automaticActivationStateIds = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(automaticActivationCount);
        if (gatewayBranchIds.Count == 0)
        {
            return [];
        }

        var instance = dbContext.WorkflowInstances.Local.SingleOrDefault(entity => entity.Id == instanceId)
            ?? await dbContext.WorkflowInstances.SingleAsync(
                entity => entity.Id == instanceId,
                cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var tokens = gatewayBranchIds
            .Select(branchId =>
            {
                var token = NewToken(
                    instance,
                    gateway,
                    now,
                    automaticActivationCount,
                    automaticActivationStateIds);
                // The spawned token already belongs to its child branch so an
                // immediate scoped interrupt can see/cancel it. Its gateway
                // node-execution entry snapshot still records parentBranchId;
                // AdvanceAutomaticTokenAsync records the child as the exit.
                token.GatewayBranchId = branchId;
                token.ComplexDrainStateIds = complexDrainStateIds
                    .Distinct()
                    .OrderBy(id => id)
                    .ToArray();
                return token;
            })
            .ToList();

        dbContext.ExecutionTokens.AddRange(tokens);
        await dbContext.SaveChangesAsync(cancellationToken);

        foreach (var token in tokens)
        {
            var nodeExecution = NewNodeExecution(
                instance,
                token,
                gateway,
                NodeExecutionKinds.Node,
                NodeExecutionStatuses.Active,
                parentBranchId,
                null,
                triggeredBy,
                now);
            dbContext.NodeExecutions.Add(nodeExecution);
            token.CurrentNodeExecution = nodeExecution;
        }
        await dbContext.SaveChangesAsync(cancellationToken);
        return tokens.Select(ToRecord).ToList();
    }

    public async Task UpdateExecutionTokenAsync(
        long tokenId,
        CurrentNodeSnapshot node,
        string tokenStatus,
        long? gatewayBranchId,
        int? arrivedViaFlowId,
        string? terminationReason,
        string? claimedBy,
        NodeExecutionActorRecord triggeredBy,
        NodeExecutionCompletionRecord? currentCompletion,
        CancellationToken cancellationToken,
        bool deferSave = false,
        int? automaticActivationCount = null,
        IReadOnlyCollection<long>? automaticActivationStateIds = null)
    {
        if (automaticActivationCount is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(automaticActivationCount));
        }
        var token = dbContext.ExecutionTokens.Local.SingleOrDefault(entity => entity.Id == tokenId)
            ?? await dbContext.ExecutionTokens.SingleAsync(entity => entity.Id == tokenId, cancellationToken);
        var instance = dbContext.WorkflowInstances.Local.SingleOrDefault(entity => entity.Id == token.InstanceId)
            ?? await dbContext.WorkflowInstances.SingleAsync(entity => entity.Id == token.InstanceId, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        if (token.CurrentNodeExecution is not null || token.CurrentNodeExecutionId is not null)
        {
            var completion = currentCompletion
                ?? new NodeExecutionCompletionRecord(
                    NodeExecutionRecordStatuses.Completed,
                    NodeExecutionCompletionReasons.Normal,
                    null,
                    arrivedViaFlowId,
                    gatewayBranchId,
                    triggeredBy);
            await CompleteCurrentNodeExecutionAsync(token, completion, now, cancellationToken);
        }
        token.NodeId = node.Id;
        token.NodeName = node.Name;
        token.NodeExternalId = node.ExternalId;
        token.NodeType = node.Type;
        token.FaultCode = node.FaultCode;
        token.FaultDescription = node.FaultDescription;
        token.Status = tokenStatus;
        token.GatewayBranchId = gatewayBranchId;
        token.ArrivedViaFlowId = arrivedViaFlowId;
        token.ComplexGatewayStateId = null;
        token.ComplexGatewayCycle = null;
        token.TerminationReason = terminationReason;
        token.ActivationId = Guid.NewGuid();
        if (automaticActivationCount is int nextAutomaticActivationCount)
        {
            token.AutomaticActivationCount = nextAutomaticActivationCount;
        }
        if (automaticActivationStateIds is not null)
        {
            token.AutomaticActivationStateIds = NormalizeAutomaticActivationStateIds(
                automaticActivationStateIds);
        }
        token.WaitState = null;
        token.WaitingJobId = null;
        token.WaitingTimerSubscriptionId = null;
        token.WaitingMultiInstanceExecutionId = null;
        token.UpdatedAt = now;
        instance.UpdatedAt = now;

        UserTaskEntity? task = null;
        if (tokenStatus == ExecutionTokenStatuses.Active
            && node.Type == BpmnFlowNodeTypes.UserTask
            && !node.IsMultiInstance)
        {
            task = NewUserTask(
                instance,
                token,
                node,
                now,
                claimedBy,
                node.AsyncBefore ? UserTaskStatuses.Pending : UserTaskStatuses.Active);
            task.DueAt ??= await ResolveWorkingDueAtAsync(instance.Id, node, now, cancellationToken);
            task.RolePolicy = await CreateRolePolicyAsync(instance, node, now, cancellationToken);
            dbContext.UserTasks.Add(task);
        }

        token.CurrentNodeExecution = null;
        token.CurrentNodeExecutionId = null;
        if (!node.IsMultiInstance)
        {
            var executionStatus = tokenStatus switch
            {
                ExecutionTokenStatuses.Active when node.AsyncBefore => NodeExecutionStatuses.Pending,
                ExecutionTokenStatuses.Active => NodeExecutionStatuses.Active,
                ExecutionTokenStatuses.Faulted => NodeExecutionStatuses.Faulted,
                ExecutionTokenStatuses.Cancelled => NodeExecutionStatuses.Cancelled,
                ExecutionTokenStatuses.Merged => NodeExecutionStatuses.Merged,
                _ => NodeExecutionStatuses.Completed
            };
            var targetExecution = NewNodeExecution(
                instance,
                token,
                node,
                NodeExecutionKinds.Node,
                executionStatus is NodeExecutionStatuses.Pending
                    ? NodeExecutionStatuses.Pending
                    : NodeExecutionStatuses.Active,
                gatewayBranchId,
                arrivedViaFlowId,
                triggeredBy,
                now,
                task);
            if (executionStatus is not (
                    NodeExecutionStatuses.Active
                    or NodeExecutionStatuses.Pending))
            {
                CompleteNodeExecution(
                    targetExecution,
                    new NodeExecutionCompletionRecord(
                        executionStatus,
                        terminationReason switch
                        {
                            ExecutionTokenTerminationReasons.TerminateEnd =>
                                NodeExecutionCompletionReasons.TerminateEnd,
                            ExecutionTokenTerminationReasons.ErrorEnd =>
                                NodeExecutionCompletionReasons.ErrorEnd,
                            _ => NodeExecutionCompletionReasons.NormalEnd
                        },
                        null,
                        null,
                        gatewayBranchId,
                        triggeredBy,
                        node.FaultCode,
                        node.FaultDescription),
                    now);
            }
            dbContext.NodeExecutions.Add(targetExecution);
            if (executionStatus is NodeExecutionStatuses.Active or NodeExecutionStatuses.Pending)
            {
                token.CurrentNodeExecution = targetExecution;
            }
        }
        if (!deferSave)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<bool> SetExecutionTokenWaitAsync(
        long tokenId,
        Guid activationId,
        string waitState,
        long? waitingJobId,
        long? waitingTimerSubscriptionId,
        CancellationToken cancellationToken)
    {
        var token = dbContext.ExecutionTokens.Local.SingleOrDefault(entity => entity.Id == tokenId)
            ?? await dbContext.ExecutionTokens.SingleOrDefaultAsync(
                entity => entity.Id == tokenId,
                cancellationToken);
        if (token is null
            || token.Status != ExecutionTokenStatuses.Active
            || token.ActivationId != activationId)
        {
            return false;
        }

        if (token.WaitState is not null)
        {
            return token.WaitState == waitState
                   && token.WaitingJobId == waitingJobId
                   && token.WaitingTimerSubscriptionId == waitingTimerSubscriptionId
                   && token.WaitingMultiInstanceExecutionId is null;
        }

        token.WaitState = waitState;
        token.WaitingJobId = waitingJobId;
        token.WaitingTimerSubscriptionId = waitingTimerSubscriptionId;
        token.WaitingMultiInstanceExecutionId = null;
        token.UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    }

    public async Task<bool> ClearExecutionTokenWaitAsync(
        long tokenId,
        Guid activationId,
        string waitState,
        long? waitingJobId,
        long? waitingTimerSubscriptionId,
        CancellationToken cancellationToken)
    {
        var token = dbContext.ExecutionTokens.Local.SingleOrDefault(entity => entity.Id == tokenId)
            ?? await dbContext.ExecutionTokens.SingleOrDefaultAsync(
                entity => entity.Id == tokenId,
                cancellationToken);
        if (token is null
            || token.Status != ExecutionTokenStatuses.Active
            || token.ActivationId != activationId
            || token.WaitState != waitState
            || token.WaitingJobId != waitingJobId
            || token.WaitingTimerSubscriptionId != waitingTimerSubscriptionId
            || token.WaitingMultiInstanceExecutionId is not null)
        {
            return false;
        }

        token.WaitState = null;
        token.WaitingJobId = null;
        token.WaitingTimerSubscriptionId = null;
        token.WaitingMultiInstanceExecutionId = null;
        token.UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    }

    public async Task<bool> SetExecutionTokenAutomaticActivationCountAsync(
        long tokenId,
        Guid activationId,
        int automaticActivationCount,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(automaticActivationCount);
        var token = dbContext.ExecutionTokens.Local.SingleOrDefault(entity => entity.Id == tokenId)
            ?? await dbContext.ExecutionTokens.SingleOrDefaultAsync(
                entity => entity.Id == tokenId,
                cancellationToken);
        if (token is null
            || token.Status != ExecutionTokenStatuses.Active
            || token.ActivationId != activationId)
        {
            return false;
        }

        token.AutomaticActivationCount = automaticActivationCount;
        token.UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    }

    public async Task<bool> SetExecutionTokenAutomaticActivationStateIdsAsync(
        long tokenId,
        Guid activationId,
        IReadOnlyCollection<long> automaticActivationStateIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(automaticActivationStateIds);
        var normalizedStateIds = NormalizeAutomaticActivationStateIds(
            automaticActivationStateIds);
        var token = dbContext.ExecutionTokens.Local.SingleOrDefault(entity => entity.Id == tokenId)
            ?? await dbContext.ExecutionTokens.SingleOrDefaultAsync(
                entity => entity.Id == tokenId,
                cancellationToken);
        if (token is null
            || token.Status != ExecutionTokenStatuses.Active
            || token.ActivationId != activationId)
        {
            return false;
        }

        token.AutomaticActivationStateIds = normalizedStateIds;
        token.UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    }

    public async Task<ExecutionTokenRecord?> ActivatePendingNodeAsync(
        long tokenId,
        Guid activationId,
        string? claimedBy,
        CancellationToken cancellationToken)
    {
        var token = dbContext.ExecutionTokens.Local.SingleOrDefault(entity => entity.Id == tokenId)
            ?? await dbContext.ExecutionTokens.SingleOrDefaultAsync(
                entity => entity.Id == tokenId,
                cancellationToken);
        if (token is null
            || token.Status != ExecutionTokenStatuses.Active
            || token.ActivationId != activationId
            || token.CurrentNodeExecutionId is null)
        {
            return null;
        }

        var execution = token.CurrentNodeExecution
            ?? dbContext.NodeExecutions.Local.SingleOrDefault(entity =>
                entity.Id == token.CurrentNodeExecutionId.Value)
            ?? await dbContext.NodeExecutions.SingleOrDefaultAsync(
                entity => entity.Id == token.CurrentNodeExecutionId.Value,
                cancellationToken);
        if (execution?.Status == NodeExecutionStatuses.Active)
        {
            return ToRecord(token);
        }
        if (execution?.Status != NodeExecutionStatuses.Pending)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        execution.Status = NodeExecutionStatuses.Active;
        execution.StartedAt = now;
        execution.UpdatedAt = now;
        var pendingTasks = await dbContext.UserTasks
            .Where(task =>
                task.TokenId == tokenId
                && task.NodeId == token.NodeId
                && task.Status == UserTaskStatuses.Pending)
            .OrderBy(task => task.Id)
            .ToListAsync(cancellationToken);
        foreach (var task in pendingTasks)
        {
            task.Status = UserTaskStatuses.Active;
            if (claimedBy is not null)
            {
                task.ClaimedBy = claimedBy;
            }
            task.UpdatedAt = now;
        }
        token.UpdatedAt = now;
        return ToRecord(token);
    }

    public async Task<bool> CompleteCurrentNodeForWaitAsync(
        long tokenId,
        Guid activationId,
        NodeExecutionCompletionRecord completion,
        CancellationToken cancellationToken)
    {
        var token = dbContext.ExecutionTokens.Local.SingleOrDefault(entity => entity.Id == tokenId)
            ?? await dbContext.ExecutionTokens.SingleOrDefaultAsync(
                entity => entity.Id == tokenId,
                cancellationToken);
        if (token is null
            || token.Status != ExecutionTokenStatuses.Active
            || token.ActivationId != activationId
            || token.CurrentNodeExecutionId is null)
        {
            return false;
        }

        await CompleteCurrentNodeExecutionAsync(
            token,
            completion,
            DateTimeOffset.UtcNow,
            cancellationToken);
        return true;
    }

    public async Task SetExecutionTokenStatusAsync(
        long tokenId,
        string tokenStatus,
        string? terminationReason,
        NodeExecutionCompletionRecord completion,
        CancellationToken cancellationToken)
    {
        var token = dbContext.ExecutionTokens.Local.SingleOrDefault(entity => entity.Id == tokenId)
            ?? await dbContext.ExecutionTokens.SingleAsync(entity => entity.Id == tokenId, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        token.Status = tokenStatus;
        token.TerminationReason = terminationReason;
        token.ComplexGatewayStateId = null;
        token.ComplexGatewayCycle = null;
        token.WaitState = null;
        token.WaitingJobId = null;
        token.WaitingTimerSubscriptionId = null;
        token.WaitingMultiInstanceExecutionId = null;
        token.UpdatedAt = now;
        await CompleteCurrentNodeExecutionAsync(token, completion, now, cancellationToken);
        var persistedTasks = await dbContext.UserTasks
            .Where(entity => entity.TokenId == tokenId
                             && (entity.Status == UserTaskStatuses.Active
                                 || entity.Status == UserTaskStatuses.Pending))
            .OrderBy(entity => entity.Id)
            .ToListAsync(cancellationToken);
        var tasks = persistedTasks
            .Concat(dbContext.UserTasks.Local.Where(entity =>
                entity.TokenId == tokenId
                && (entity.Status == UserTaskStatuses.Active
                    || entity.Status == UserTaskStatuses.Pending)))
            .Distinct()
            .ToList();
        foreach (var task in tasks)
        {
            if (task.Status is UserTaskStatuses.Active or UserTaskStatuses.Pending)
            {
                if (tokenStatus == ExecutionTokenStatuses.Merged)
                {
                    throw new InvalidOperationException(
                        $"Execution token #{tokenId} cannot merge while it owns open user tasks.");
                }
                CompleteTask(task, true, now);
                await CompleteUserTaskNodeExecutionAsync(
                    task,
                    completion with
                    {
                        Status = NodeExecutionRecordStatuses.Cancelled,
                        SelectedFlowId = null,
                        ExitedViaFlowId = null
                    },
                    now,
                    cancellationToken);
            }
        }
    }

    public async Task SetExecutionTokensStatusAsync(
        IReadOnlyCollection<long> tokenIds,
        string tokenStatus,
        string? terminationReason,
        string completionReason,
        NodeExecutionActorRecord actor,
        CancellationToken cancellationToken)
    {
        if (tokenIds.Count == 0)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var persisted = await dbContext.ExecutionTokens
            .Where(token => tokenIds.Contains(token.Id)
                            && token.Status == ExecutionTokenStatuses.Active)
            .OrderBy(token => token.Id)
            .ToListAsync(cancellationToken);
        var tokens = persisted
            .Concat(dbContext.ExecutionTokens.Local.Where(token =>
                tokenIds.Contains(token.Id) && token.Status == ExecutionTokenStatuses.Active))
            .Distinct()
            .OrderBy(token => token.Id)
            .ToList();
        var currentExecutionIds = tokens
            .Where(token => token.CurrentNodeExecution is null
                            && token.CurrentNodeExecutionId is not null)
            .Select(token => token.CurrentNodeExecutionId!.Value)
            .Distinct()
            .ToArray();
        if (currentExecutionIds.Length > 0)
        {
            var currentExecutions = await dbContext.NodeExecutions
                .Where(execution => currentExecutionIds.Contains(execution.Id))
                .ToDictionaryAsync(execution => execution.Id, cancellationToken);
            foreach (var token in tokens.Where(token =>
                         token.CurrentNodeExecution is null
                         && token.CurrentNodeExecutionId is not null))
            {
                token.CurrentNodeExecution = currentExecutions.GetValueOrDefault(
                    token.CurrentNodeExecutionId!.Value);
            }
        }
        foreach (var token in tokens)
        {
            if (token.Status != ExecutionTokenStatuses.Active)
            {
                continue;
            }
            token.Status = tokenStatus;
            token.TerminationReason = terminationReason;
            token.ComplexGatewayStateId = null;
            token.ComplexGatewayCycle = null;
            token.WaitState = null;
            token.WaitingJobId = null;
            token.WaitingTimerSubscriptionId = null;
            token.WaitingMultiInstanceExecutionId = null;
            token.UpdatedAt = now;
            await CompleteCurrentNodeExecutionAsync(
                token,
                new NodeExecutionCompletionRecord(
                    NodeExecutionRecordStatuses.Cancelled,
                    completionReason,
                    null,
                    null,
                    token.GatewayBranchId,
                    actor),
                now,
                cancellationToken);
        }
    }

    public async Task MergeExecutionTokensAsync(
        IReadOnlyCollection<long> tokenIds,
        long? exitGatewayBranchId,
        string completionReason,
        NodeExecutionActorRecord actor,
        CancellationToken cancellationToken)
    {
        if (tokenIds.Count == 0)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var persisted = await dbContext.ExecutionTokens
            .Where(token => tokenIds.Contains(token.Id)
                            && token.Status == ExecutionTokenStatuses.Active)
            .OrderBy(token => token.Id)
            .ToListAsync(cancellationToken);
        var tokens = persisted
            .Concat(dbContext.ExecutionTokens.Local.Where(token =>
                tokenIds.Contains(token.Id) && token.Status == ExecutionTokenStatuses.Active))
            .Distinct()
            .OrderBy(token => token.Id)
            .ToList();
        var currentExecutionIds = tokens
            .Where(token => token.CurrentNodeExecution is null
                            && token.CurrentNodeExecutionId is not null)
            .Select(token => token.CurrentNodeExecutionId!.Value)
            .Distinct()
            .ToArray();
        if (currentExecutionIds.Length > 0)
        {
            var currentExecutions = await dbContext.NodeExecutions
                .Where(execution => currentExecutionIds.Contains(execution.Id))
                .ToDictionaryAsync(execution => execution.Id, cancellationToken);
            foreach (var token in tokens.Where(token =>
                         token.CurrentNodeExecution is null
                         && token.CurrentNodeExecutionId is not null))
            {
                token.CurrentNodeExecution = currentExecutions.GetValueOrDefault(
                    token.CurrentNodeExecutionId!.Value);
            }
        }

        foreach (var token in tokens)
        {
            token.Status = ExecutionTokenStatuses.Merged;
            token.TerminationReason = ExecutionTokenTerminationReasons.GatewayJoinMerged;
            token.ComplexGatewayStateId = null;
            token.ComplexGatewayCycle = null;
            token.WaitState = null;
            token.WaitingJobId = null;
            token.WaitingTimerSubscriptionId = null;
            token.WaitingMultiInstanceExecutionId = null;
            token.UpdatedAt = now;
            await CompleteCurrentNodeExecutionAsync(
                token,
                new NodeExecutionCompletionRecord(
                    NodeExecutionRecordStatuses.Merged,
                    completionReason,
                    null,
                    null,
                    exitGatewayBranchId,
                    actor),
                now,
                cancellationToken);
        }
    }

    public async Task SetLastReactivationTokenAsync(
        long instanceId,
        long tokenId,
        CancellationToken cancellationToken)
    {
        var instance = dbContext.WorkflowInstances.Local.SingleOrDefault(entity => entity.Id == instanceId)
            ?? await dbContext.WorkflowInstances.SingleAsync(entity => entity.Id == instanceId, cancellationToken);
        instance.LastReactivationTokenId = tokenId;
    }

    public async Task SetInstanceStatusAsync(
        long instanceId,
        string status,
        CancellationToken cancellationToken)
    {
        var instance = dbContext.WorkflowInstances.Local.SingleOrDefault(entity => entity.Id == instanceId)
            ?? await dbContext.WorkflowInstances.SingleAsync(entity => entity.Id == instanceId, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        if (status == WorkflowInstanceStatuses.Running)
        {
            if (instance.HistoryPrunedAt is not null)
            {
                throw new WorkflowConflictException(
                    "History has been removed by retention; this instance cannot be reactivated.");
            }
            instance.FinishedAt = null;
        }
        else if (status is WorkflowInstanceStatuses.Completed or WorkflowInstanceStatuses.Cancelled or WorkflowInstanceStatuses.Faulted)
        {
            if (instance.Status == WorkflowInstanceStatuses.Running || instance.FinishedAt is null)
            {
                instance.FinishedAt = now;
            }
        }
        instance.Status = status;
        instance.UpdatedAt = now;
        if (status is WorkflowInstanceStatuses.Faulted or WorkflowInstanceStatuses.Cancelled)
        {
            await CancelActiveGatewayScopesAsync(
                instanceId,
                status == WorkflowInstanceStatuses.Faulted ? "errorEnd" : "instanceCancel",
                now,
                cancellationToken);
        }
        await ReleaseBusinessKeyClaimAsync(instance, status, cancellationToken);
    }

    public async Task<GatewayExecutionRecord> AddGatewayExecutionAsync(
        long instanceId,
        int gatewayNodeId,
        string gatewayType,
        string direction,
        string? phase,
        int? cycle,
        long? parentBranchId,
        IReadOnlyList<int> selectedFlowIds,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var execution = new GatewayExecutionEntity
        {
            InstanceId = instanceId,
            GatewayNodeId = gatewayNodeId,
            GatewayType = gatewayType,
            Direction = direction,
            Phase = phase,
            Cycle = cycle,
            SelectedFlowIds = selectedFlowIds.ToArray(),
            ParentBranchId = parentBranchId,
            Status = GatewayExecutionStatuses.Active,
            CreatedAt = now,
            UpdatedAt = now
        };
        if (direction == GatewayExecutionDirections.Split)
        {
            for (var index = 0; index < selectedFlowIds.Count; index++)
            {
                execution.Branches.Add(new GatewayBranchEntity
                {
                    OriginatingFlowId = selectedFlowIds[index],
                    Ordinal = index,
                    Status = GatewayBranchStatuses.Active,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
        }
        dbContext.GatewayExecutions.Add(execution);
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToRecord(execution);
    }

    public async Task<IReadOnlyList<GatewayExecutionRecord>> ListGatewayExecutionsAsync(
        long instanceId,
        string? status,
        CancellationToken cancellationToken)
    {
        IQueryable<GatewayExecutionEntity> query =
            status == GatewayExecutionStatuses.Active
                ? dbContext.GatewayExecutions
                : dbContext.GatewayExecutions.AsNoTracking();
        query = query
            .Where(execution => execution.InstanceId == instanceId);
        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(execution => execution.Status == status);
        }
        var entities = await query
            .ToListAsync(cancellationToken);
        var byId = entities.ToDictionary(execution => execution.Id);
        foreach (var tracked in TrackedOverlay(dbContext.GatewayExecutions)
                     .Where(execution => execution.InstanceId == instanceId))
        {
            byId[tracked.Id] = tracked;
        }
        return byId.Values
            .Where(execution => string.IsNullOrWhiteSpace(status) || execution.Status == status)
            .OrderBy(execution => execution.Id)
            .Select(ToRecord)
            .ToList();
    }

    public async Task<IReadOnlyList<GatewayExecutionRecord>> ListCurrentGatewayExecutionsAsync(
        long instanceId,
        CancellationToken cancellationToken)
    {
        var entities = await dbContext.GatewayExecutions
            .Where(execution =>
                execution.InstanceId == instanceId
                && execution.Status == GatewayExecutionStatuses.Active)
            .OrderBy(execution => execution.Id)
            .ToListAsync(cancellationToken);
        var byId = entities.ToDictionary(execution => execution.Id);
        foreach (var tracked in dbContext.GatewayExecutions.Local.Where(execution =>
                     execution.InstanceId == instanceId))
        {
            byId[tracked.Id] = tracked;
        }
        return byId.Values
            .OrderBy(execution => execution.Id)
            .Select(ToRecord)
            .ToList();
    }

    public async Task<GatewayExecutionRecord?> GetGatewayExecutionAsync(
        long executionId,
        CancellationToken cancellationToken)
    {
        var tracked = dbContext.GatewayExecutions.Local
            .SingleOrDefault(execution => execution.Id == executionId);
        if (tracked is not null)
        {
            return ToRecord(tracked);
        }
        var execution = await dbContext.GatewayExecutions.AsNoTracking()
            .SingleOrDefaultAsync(
                candidate => candidate.Id == executionId,
                cancellationToken);
        return execution is null ? null : ToRecord(execution);
    }

    public async Task<IReadOnlyList<GatewayBranchRecord>> ListGatewayBranchesAsync(
        long executionId,
        CancellationToken cancellationToken)
    {
        var localBranches = dbContext.GatewayBranches.Local
            .Where(branch => branch.ExecutionId == executionId)
            .OrderBy(branch => branch.Ordinal)
            .ThenBy(branch => branch.Id)
            .ToList();
        if (localBranches.Count > 0
            && dbContext.GatewayExecutions.Local.Any(execution => execution.Id == executionId))
        {
            return localBranches.Select(ToRecord).ToList();
        }

        var entities = await dbContext.GatewayBranches.AsNoTracking()
            .Where(branch => branch.ExecutionId == executionId)
            .ToListAsync(cancellationToken);
        var byId = entities.ToDictionary(branch => branch.Id);
        foreach (var tracked in dbContext.GatewayBranches.Local
                     .Where(branch => branch.ExecutionId == executionId))
        {
            byId[tracked.Id] = tracked;
        }
        return byId.Values
            .OrderBy(branch => branch.Ordinal)
            .ThenBy(branch => branch.Id)
            .Select(ToRecord)
            .ToList();
    }

    public async Task<IReadOnlyList<GatewayBranchRecord>> ListGatewayBranchesForInstanceAsync(
        long instanceId,
        bool activeOnly,
        CancellationToken cancellationToken)
    {
        IQueryable<GatewayBranchEntity> query = activeOnly
            ? dbContext.GatewayBranches
            : dbContext.GatewayBranches.AsNoTracking();
        query = query
            .Where(branch => branch.Execution != null
                             && branch.Execution.InstanceId == instanceId);
        if (activeOnly)
        {
            query = query.Where(branch =>
                branch.Status == GatewayBranchStatuses.Active
                && branch.Execution!.Status == GatewayExecutionStatuses.Active);
        }
        var entities = await query
            .OrderBy(branch => branch.Id)
            .ToListAsync(cancellationToken);
        var byId = entities.ToDictionary(branch => branch.Id);
        foreach (var tracked in TrackedOverlay(dbContext.GatewayBranches).Where(branch =>
                     branch.Execution?.InstanceId == instanceId
                     || dbContext.GatewayExecutions.Local.Any(execution =>
                         execution.Id == branch.ExecutionId && execution.InstanceId == instanceId)))
        {
            byId[tracked.Id] = tracked;
        }
        var localExecutionStatuses = TrackedOverlay(dbContext.GatewayExecutions)
            .Where(execution => execution.InstanceId == instanceId)
            .ToDictionary(execution => execution.Id, execution => execution.Status);
        return byId.Values
            .Where(branch =>
                !activeOnly
                || (branch.Status == GatewayBranchStatuses.Active
                    && (!localExecutionStatuses.TryGetValue(branch.ExecutionId, out var executionStatus)
                        || executionStatus == GatewayExecutionStatuses.Active)))
            .OrderBy(branch => branch.Id)
            .Select(ToRecord)
            .ToList();
    }

    public async Task<IReadOnlyList<GatewayBranchRecord>> ListGatewayBranchesForExecutionsAsync(
        IReadOnlyCollection<long> executionIds,
        CancellationToken cancellationToken)
    {
        if (executionIds.Count == 0)
        {
            return [];
        }

        var distinctExecutionIds = executionIds.Distinct().ToArray();
        var entities = await dbContext.GatewayBranches.AsNoTracking()
            .Where(branch => distinctExecutionIds.Contains(branch.ExecutionId))
            .OrderBy(branch => branch.Id)
            .ToListAsync(cancellationToken);
        var byId = entities.ToDictionary(branch => branch.Id);
        foreach (var tracked in dbContext.GatewayBranches.Local.Where(branch =>
                     distinctExecutionIds.Contains(branch.ExecutionId)))
        {
            byId[tracked.Id] = tracked;
        }
        return byId.Values
            .OrderBy(branch => branch.Id)
            .Select(ToRecord)
            .ToList();
    }

    public Task SetGatewayExecutionStatusAsync(
        long executionId,
        string status,
        string completionReason,
        int? interruptingNodeId,
        long? interruptingTokenId,
        CancellationToken cancellationToken) =>
        SetGatewayExecutionsStatusAsync(
            [executionId],
            status,
            completionReason,
            interruptingNodeId,
            interruptingTokenId,
            cancellationToken);

    public async Task SetGatewayExecutionsStatusAsync(
        IReadOnlyCollection<long> executionIds,
        string status,
        string completionReason,
        int? interruptingNodeId,
        long? interruptingTokenId,
        CancellationToken cancellationToken)
    {
        if (executionIds.Count == 0)
        {
            return;
        }

        var distinctExecutionIds = executionIds.Distinct().ToArray();
        var localExecutions = dbContext.GatewayExecutions.Local
            .Where(execution => distinctExecutionIds.Contains(execution.Id))
            .ToList();
        var localExecutionIds = localExecutions
            .Select(execution => execution.Id)
            .ToHashSet();
        var missingExecutionIds = distinctExecutionIds
            .Where(id => !localExecutionIds.Contains(id))
            .ToArray();
        var persistedExecutions = missingExecutionIds.Length == 0
            ? []
            : await dbContext.GatewayExecutions
                .Where(execution => missingExecutionIds.Contains(execution.Id))
                .OrderBy(execution => execution.Id)
                .ToListAsync(cancellationToken);
        var executions = persistedExecutions
            .Concat(localExecutions)
            .Distinct()
            .OrderBy(execution => execution.Id)
            .ToList();
        if (executions.Count != distinctExecutionIds.Length)
        {
            throw new InvalidOperationException("One or more gateway executions no longer exist.");
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var execution in executions)
        {
            execution.Status = status;
            execution.CompletionReason = completionReason;
            execution.InterruptingNodeId = interruptingNodeId;
            execution.InterruptingTokenId = interruptingTokenId;
            execution.UpdatedAt = now;
            execution.CompletedAt = status == GatewayExecutionStatuses.Active ? null : now;
        }

        var branchStatus = status switch
        {
            GatewayExecutionStatuses.Joined or GatewayExecutionStatuses.Completed =>
                GatewayBranchStatuses.Completed,
            GatewayExecutionStatuses.Cancelled => GatewayBranchStatuses.Cancelled,
            _ => null
        };
        if (branchStatus is not null)
        {
            var splitExecutionIds = executions
                .Where(execution => execution.Direction == GatewayExecutionDirections.Split)
                .Select(execution => execution.Id)
                .ToArray();
            if (splitExecutionIds.Length == 0)
            {
                return;
            }
            var persistedBranches = await dbContext.GatewayBranches
                .Where(branch => splitExecutionIds.Contains(branch.ExecutionId)
                                 && branch.Status == GatewayBranchStatuses.Active)
                .OrderBy(branch => branch.Id)
                .ToListAsync(cancellationToken);
            var activeBranches = persistedBranches
                .Concat(dbContext.GatewayBranches.Local.Where(branch =>
                    splitExecutionIds.Contains(branch.ExecutionId)
                    && branch.Status == GatewayBranchStatuses.Active))
                .Distinct()
                .OrderBy(branch => branch.Id)
                .ToList();
            foreach (var branch in activeBranches)
            {
                // The database predicate cannot see an earlier unsaved status
                // change in this DbContext; preserve branch-specific merged or
                // interrupted states already staged by the engine.
                if (branch.Status != GatewayBranchStatuses.Active)
                {
                    continue;
                }
                branch.Status = branchStatus;
                branch.UpdatedAt = now;
                branch.CompletedAt = now;
            }
        }
    }

    public Task SetGatewayBranchStatusAsync(
        long branchId,
        string status,
        CancellationToken cancellationToken) =>
        SetGatewayBranchesStatusAsync([branchId], status, cancellationToken);

    public async Task SetGatewayBranchesStatusAsync(
        IReadOnlyCollection<long> branchIds,
        string status,
        CancellationToken cancellationToken)
    {
        if (branchIds.Count == 0)
        {
            return;
        }

        var distinctBranchIds = branchIds.Distinct().ToArray();
        var localBranches = dbContext.GatewayBranches.Local
            .Where(branch => distinctBranchIds.Contains(branch.Id))
            .ToList();
        var localBranchIds = localBranches
            .Select(branch => branch.Id)
            .ToHashSet();
        var missingBranchIds = distinctBranchIds
            .Where(id => !localBranchIds.Contains(id))
            .ToArray();
        var persistedBranches = missingBranchIds.Length == 0
            ? []
            : await dbContext.GatewayBranches
                .Where(branch => missingBranchIds.Contains(branch.Id))
                .OrderBy(branch => branch.Id)
                .ToListAsync(cancellationToken);
        var branches = persistedBranches
            .Concat(localBranches)
            .Distinct()
            .OrderBy(branch => branch.Id)
            .ToList();
        if (branches.Count != distinctBranchIds.Length)
        {
            throw new InvalidOperationException("One or more gateway branches no longer exist.");
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var branch in branches)
        {
            branch.Status = status;
            branch.UpdatedAt = now;
            branch.CompletedAt = status == GatewayBranchStatuses.Active ? null : now;
        }
    }

    public async Task<ComplexGatewayStateRecord?> GetComplexGatewayStateAsync(
        long instanceId,
        int gatewayNodeId,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        var tracked = dbContext.ComplexGatewayStates.Local.SingleOrDefault(state =>
            state.InstanceId == instanceId && state.GatewayNodeId == gatewayNodeId);
        if (tracked is not null)
        {
            return ToRecord(tracked);
        }
        var entity = forUpdate
            ? await dbContext.ComplexGatewayStates
                .FromSqlInterpolated($"""
                    SELECT *
                    FROM flowbit.complex_gateway_states
                    WHERE "InstanceId" = {instanceId} AND "GatewayNodeId" = {gatewayNodeId}
                    FOR UPDATE
                    """)
                .SingleOrDefaultAsync(cancellationToken)
            : await dbContext.ComplexGatewayStates.AsNoTracking()
                .SingleOrDefaultAsync(state =>
                    state.InstanceId == instanceId && state.GatewayNodeId == gatewayNodeId,
                    cancellationToken);
        return entity is null ? null : ToRecord(entity);
    }

    public async Task<IReadOnlyList<ComplexGatewayStateRecord>> ListComplexGatewayStatesAsync(
        long instanceId,
        CancellationToken cancellationToken)
    {
        var trackedStates = TrackedOverlay(dbContext.ComplexGatewayStates)
            .Where(state => state.InstanceId == instanceId)
            .OrderBy(state => state.GatewayNodeId)
            .ToList();
        // Mutation transactions lock and track every state for the instance in
        // GetInstanceForUpdateAsync, so the local set is complete and avoids a
        // repeated reader during scope reconciliation. A snapshot read locks nothing:
        // an instance still tracked from an earlier commit says nothing about the states.
        if (dbContext.InLockingTransaction
            && dbContext.WorkflowInstances.Local.Any(instance => instance.Id == instanceId))
        {
            return trackedStates.Select(ToRecord).ToList();
        }
        var entities = await dbContext.ComplexGatewayStates.AsNoTracking()
            .Where(state => state.InstanceId == instanceId)
            .OrderBy(state => state.GatewayNodeId)
            .ToListAsync(cancellationToken);
        var byId = entities.ToDictionary(state => state.Id);
        foreach (var tracked in trackedStates)
        {
            byId[tracked.Id] = tracked;
        }
        return byId.Values
            .OrderBy(state => state.GatewayNodeId)
            .Select(ToRecord)
            .ToList();
    }

    public async Task<ComplexGatewayStateRecord> SaveComplexGatewayStateAsync(
        long instanceId,
        int gatewayNodeId,
        string phase,
        int cycle,
        IReadOnlyCollection<int> contributingFlowIds,
        IReadOnlyCollection<int> remainingFlowIds,
        IReadOnlyCollection<long> activationDrainStateIds,
        IReadOnlyCollection<long> drainingTokenIds,
        long? activeExecutionId,
        CancellationToken cancellationToken,
        int? automaticActivationCount = null)
    {
        if (automaticActivationCount is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(automaticActivationCount));
        }
        var state = dbContext.ComplexGatewayStates.Local.SingleOrDefault(candidate =>
                        candidate.InstanceId == instanceId && candidate.GatewayNodeId == gatewayNodeId)
                    ?? await dbContext.ComplexGatewayStates.SingleOrDefaultAsync(candidate =>
                        candidate.InstanceId == instanceId && candidate.GatewayNodeId == gatewayNodeId,
                        cancellationToken);
        var now = DateTimeOffset.UtcNow;
        if (state is null)
        {
            state = new ComplexGatewayStateEntity
            {
                InstanceId = instanceId,
                GatewayNodeId = gatewayNodeId,
                CreatedAt = now
            };
            dbContext.ComplexGatewayStates.Add(state);
        }
        state.Phase = phase;
        state.Cycle = cycle;
        state.ContributingFlowIds = contributingFlowIds.OrderBy(id => id).ToArray();
        state.RemainingFlowIds = remainingFlowIds.OrderBy(id => id).ToArray();
        state.ActivationDrainStateIds = activationDrainStateIds.OrderBy(id => id).ToArray();
        state.DrainingTokenIds = drainingTokenIds.OrderBy(id => id).ToArray();
        state.ActiveExecutionId = activeExecutionId;
        if (automaticActivationCount is int nextAutomaticActivationCount)
        {
            state.AutomaticActivationCount = nextAutomaticActivationCount;
        }
        state.UpdatedAt = now;
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToRecord(state);
    }

    public async Task<AutomaticActivationStateConsumptionRecord>
        ConsumeExecutionTokenAutomaticActivationStateAsync(
            long instanceId,
            long complexGatewayStateId,
            int fallbackAutomaticActivationCount,
            CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(complexGatewayStateId);
        ArgumentOutOfRangeException.ThrowIfNegative(fallbackAutomaticActivationCount);

        var transaction = (NpgsqlTransaction)(dbContext.Database.CurrentTransaction
            ?? throw new InvalidOperationException(
                "Automatic-activation state consumption requires an instance transaction."))
            .GetDbTransaction();
        var connection = transaction.Connection
            ?? throw new InvalidOperationException(
                "The automatic-activation state transaction has no PostgreSQL connection.");
        // A human/message/timer reset may have lowered a tracked token's count
        // or cleared its lineage earlier in this transaction. Flush that state
        // before the set-based aggregate so an older persisted count or marker
        // can never override the authoritative reset. This does not commit the
        // surrounding instance transaction.
        await dbContext.SaveChangesAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var trackedMatches = dbContext.ExecutionTokens.Local
            .Where(token => token.InstanceId == instanceId
                            && token.AutomaticActivationStateIds.Contains(complexGatewayStateId))
            .ToList();
        var hasTrackedMatches = trackedMatches.Count > 0;
        var maximumCount = hasTrackedMatches
            ? trackedMatches.Max(token => token.AutomaticActivationCount)
            : fallbackAutomaticActivationCount;
        var inheritedStateIds = trackedMatches
            .SelectMany(token => token.AutomaticActivationStateIds)
            .Where(id => id != complexGatewayStateId)
            .ToHashSet();

        await using var command = new NpgsqlCommand(
            """
            WITH matching AS MATERIALIZED
            (
                SELECT token."Id"
                FROM flowbit.execution_tokens AS token
                WHERE token."InstanceId" = @instance_id
                  AND cardinality(token."AutomaticActivationStateIds") > 0
                  AND token."AutomaticActivationStateIds"
                      @> ARRAY[@state_id]::bigint[]
                ORDER BY token."Id"
                FOR UPDATE
            ),
            consumed AS
            (
                UPDATE flowbit.execution_tokens AS token
                SET "AutomaticActivationStateIds" =
                        array_remove(token."AutomaticActivationStateIds", @state_id),
                    "UpdatedAt" = @now
                FROM matching
                WHERE token."Id" = matching."Id"
                RETURNING
                    token."AutomaticActivationCount",
                    token."AutomaticActivationStateIds"
            ),
            inherited AS
            (
                SELECT DISTINCT marker.state_id
                FROM consumed
                CROSS JOIN LATERAL
                    unnest(consumed."AutomaticActivationStateIds") AS marker(state_id)
                WHERE marker.state_id <> @state_id
            )
            SELECT
                COUNT(*)::integer,
                CASE
                    WHEN COUNT(*) = 0 THEN @fallback_count
                    ELSE MAX(consumed."AutomaticActivationCount")
                END::integer,
                COALESCE(
                    (SELECT array_agg(inherited.state_id ORDER BY inherited.state_id)
                     FROM inherited),
                    '{}'::bigint[])
            FROM consumed
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("instance_id", instanceId);
        command.Parameters.AddWithValue("state_id", complexGatewayStateId);
        command.Parameters.AddWithValue("fallback_count", fallbackAutomaticActivationCount);
        command.Parameters.AddWithValue("now", now);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException(
                    "Automatic-activation state consumption returned no aggregate row.");
            }
            var hasPersistedMatches = reader.GetInt32(0) > 0;
            var persistedMaximumCount = reader.GetInt32(1);
            if (hasPersistedMatches)
            {
                maximumCount = hasTrackedMatches
                    ? Math.Max(maximumCount, persistedMaximumCount)
                    : persistedMaximumCount;
            }
            inheritedStateIds.UnionWith(reader.GetFieldValue<long[]>(2));
        }

        foreach (var token in trackedMatches)
        {
            token.AutomaticActivationStateIds = token.AutomaticActivationStateIds
                .Where(id => id != complexGatewayStateId)
                .ToArray();
            token.UpdatedAt = now;
        }

        return new AutomaticActivationStateConsumptionRecord(
            maximumCount,
            inheritedStateIds.OrderBy(id => id).ToArray());
    }

    public async Task RegisterTokenAtComplexGatewayAsync(
        long tokenId,
        long? complexGatewayStateId,
        int? complexGatewayCycle,
        CancellationToken cancellationToken)
    {
        var token = dbContext.ExecutionTokens.Local.SingleOrDefault(candidate => candidate.Id == tokenId)
                    ?? await dbContext.ExecutionTokens.SingleAsync(
                        candidate => candidate.Id == tokenId,
                        cancellationToken);
        token.ComplexGatewayStateId = complexGatewayStateId;
        token.ComplexGatewayCycle = complexGatewayCycle;
        token.UpdatedAt = DateTimeOffset.UtcNow;
    }

    public async Task AddComplexDrainMarkerAsync(
        IReadOnlyCollection<long> tokenIds,
        long complexGatewayStateId,
        CancellationToken cancellationToken)
    {
        if (tokenIds.Count == 0)
        {
            return;
        }
        var persisted = await dbContext.ExecutionTokens
            .Where(token => tokenIds.Contains(token.Id)
                            && token.Status == ExecutionTokenStatuses.Active)
            .OrderBy(token => token.Id)
            .ToListAsync(cancellationToken);
        var tokens = persisted
            .Concat(dbContext.ExecutionTokens.Local.Where(token =>
                tokenIds.Contains(token.Id) && token.Status == ExecutionTokenStatuses.Active))
            .Distinct()
            .ToList();
        foreach (var token in tokens)
        {
            token.ComplexDrainStateIds = token.ComplexDrainStateIds
                .Append(complexGatewayStateId)
                .Distinct()
                .OrderBy(id => id)
                .ToArray();
        }
    }

    public async Task SetComplexDrainMarkersAsync(
        long tokenId,
        IReadOnlyCollection<long> complexGatewayStateIds,
        CancellationToken cancellationToken)
    {
        var token = dbContext.ExecutionTokens.Local.SingleOrDefault(entity => entity.Id == tokenId)
                    ?? await dbContext.ExecutionTokens.SingleAsync(
                        entity => entity.Id == tokenId,
                        cancellationToken);
        token.ComplexDrainStateIds = complexGatewayStateIds
            .Distinct()
            .OrderBy(id => id)
            .ToArray();
    }

    public async Task ClearComplexDrainMarkerAsync(
        long instanceId,
        long complexGatewayStateId,
        CancellationToken cancellationToken)
    {
        var persisted = await dbContext.ExecutionTokens
            .Where(token => token.InstanceId == instanceId
                            && token.Status == ExecutionTokenStatuses.Active
                            && token.ComplexDrainStateIds.Contains(complexGatewayStateId))
            .OrderBy(token => token.Id)
            .ToListAsync(cancellationToken);
        var tokens = persisted
            .Concat(dbContext.ExecutionTokens.Local.Where(token =>
                token.InstanceId == instanceId
                && token.Status == ExecutionTokenStatuses.Active
                && token.ComplexDrainStateIds.Contains(complexGatewayStateId)))
            .Distinct()
            .ToList();
        foreach (var token in tokens)
        {
            token.ComplexDrainStateIds = token.ComplexDrainStateIds
                .Where(id => id != complexGatewayStateId)
                .ToArray();
        }
    }

    public async Task CancelOpenUserTasksForTokensAsync(
        IReadOnlyCollection<long> tokenIds,
        string completionReason,
        NodeExecutionActorRecord actor,
        CancellationToken cancellationToken,
        string? completionKind = null,
        string? administrativeReason = null,
        long? administrativeActionBatchId = null)
    {
        if (tokenIds.Count == 0) return;
        var distinctTokenIds = tokenIds.Distinct().ToArray();
        var now = DateTimeOffset.UtcNow;
        var ownsTransaction = dbContext.Database.CurrentTransaction is null;
        await using var ownedTransaction = ownsTransaction
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        try
        {
            var locallyClosedMultiInstanceTaskIds = dbContext.UserTasks.Local
                .Where(task =>
                    task.Id > 0
                    && task.MultiInstanceExecutionId is not null
                    && distinctTokenIds.Contains(task.TokenId)
                    && task.Status is not (UserTaskStatuses.Active or UserTaskStatuses.Pending))
                .Select(task => task.Id)
                .Distinct()
                .ToArray();
            var cancelledMultiInstanceTaskIds =
                await CancelMultiInstanceTasksSetBasedAsync(
                    executionId: null,
                    distinctTokenIds,
                    locallyClosedMultiInstanceTaskIds,
                    completionReason,
                    actor,
                    now,
                    cancellationToken,
                    completionKind,
                    administrativeReason,
                    administrativeActionBatchId);
            AcceptBulkCancelledMultiInstanceTasks(
                cancelledMultiInstanceTaskIds,
                completionReason,
                actor,
                now,
                completionKind,
                administrativeReason,
                administrativeActionBatchId);

            var persistedTasks = await dbContext.UserTasks
                .Include(task => task.Token)
                .Include(task => task.NodeExecution)
                .Where(task =>
                    task.MultiInstanceExecutionId == null
                    && distinctTokenIds.Contains(task.TokenId)
                    && (task.Status == UserTaskStatuses.Active
                        || task.Status == UserTaskStatuses.Pending))
                .ToListAsync(cancellationToken);
            var tasks = persistedTasks
                .Concat(dbContext.UserTasks.Local.Where(task =>
                    task.MultiInstanceExecutionId == null
                    && distinctTokenIds.Contains(task.TokenId)
                    && (task.Status == UserTaskStatuses.Active
                        || task.Status == UserTaskStatuses.Pending)))
                .Distinct()
                .ToList();
            foreach (var task in tasks)
            {
                if (task.Status is UserTaskStatuses.Active or UserTaskStatuses.Pending)
                {
                    CompleteTask(task, true, now);
                    task.CompletionKind = completionKind;
                    task.CompletionReason = administrativeReason;
                    task.AdministrativeActionBatchId = administrativeActionBatchId;
                    await CompleteUserTaskNodeExecutionAsync(
                        task,
                        new NodeExecutionCompletionRecord(
                            NodeExecutionRecordStatuses.Cancelled,
                            completionReason,
                            null,
                            null,
                            task.Token?.GatewayBranchId,
                            actor),
                        now,
                        cancellationToken);
                }
            }

            if (ownedTransaction is not null)
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                await ownedTransaction.CommitAsync(cancellationToken);
            }
        }
        catch
        {
            if (ownedTransaction is not null)
            {
                await ownedTransaction.RollbackAsync(cancellationToken);
                dbContext.ChangeTracker.Clear();
            }
            throw;
        }
    }

    public async Task CancelActiveMultiInstancesForTokensAsync(
        IReadOnlyCollection<long> tokenIds,
        string completionReason,
        NodeExecutionActorRecord actor,
        CancellationToken cancellationToken)
    {
        if (tokenIds.Count == 0) return;
        var distinctTokenIds = tokenIds.Distinct().ToArray();
        var now = DateTimeOffset.UtcNow;
        var normalizedCompletionReason = completionReason switch
        {
            NodeExecutionCompletionReasons.InstanceCancelled => "instanceCancel",
            NodeExecutionCompletionReasons.GatewayScopeCancelled =>
                ExecutionTokenTerminationReasons.GatewayScopeCancelled,
            NodeExecutionCompletionReasons.TerminateEnd =>
                ExecutionTokenTerminationReasons.TerminateEnd,
            NodeExecutionCompletionReasons.ErrorEnd =>
                ExecutionTokenTerminationReasons.ErrorEnd,
            _ => completionReason
        };
        var ownsTransaction = dbContext.Database.CurrentTransaction is null;
        await using var ownedTransaction = ownsTransaction
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        try
        {
            // Human executions only. Automatic bodies settle through the
            // automatic repository, which also cancels their items and ledger.
            var localExecutions = dbContext.MultiInstanceExecutions.Local
                .Where(execution =>
                    execution.ActivityKind == "userTask"
                    && distinctTokenIds.Contains(execution.TokenId)
                    && execution.Status == MultiInstanceExecutionStatuses.Active)
                .ToList();
            if (localExecutions.Any(execution =>
                    dbContext.Entry(execution).State is EntityState.Added or EntityState.Modified))
            {
                await dbContext.SaveChangesAsync(cancellationToken);
            }

            await dbContext.MultiInstanceExecutions
                .Where(execution =>
                    execution.ActivityKind == "userTask"
                    && distinctTokenIds.Contains(execution.TokenId)
                    && execution.Status == MultiInstanceExecutionStatuses.Active)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(
                        execution => execution.Status,
                        MultiInstanceExecutionStatuses.Cancelled)
                    .SetProperty(
                        execution => execution.CancelledCount,
                        execution => execution.TotalCount - execution.CompletedCount)
                    .SetProperty(
                        execution => execution.CompletionReason,
                        normalizedCompletionReason)
                    .SetProperty(execution => execution.UpdatedAt, now)
                    .SetProperty(execution => execution.CompletedAt, now),
                    cancellationToken);
            foreach (var execution in localExecutions)
            {
                execution.Status = MultiInstanceExecutionStatuses.Cancelled;
                execution.CancelledCount = execution.TotalCount - execution.CompletedCount;
                execution.CompletionReason = normalizedCompletionReason;
                execution.UpdatedAt = now;
                execution.CompletedAt = now;
                var entry = dbContext.Entry(execution);
                entry.OriginalValues.SetValues(entry.CurrentValues);
                entry.State = EntityState.Unchanged;
            }

            if (ownedTransaction is not null)
            {
                await ownedTransaction.CommitAsync(cancellationToken);
            }
        }
        catch
        {
            if (ownedTransaction is not null)
            {
                await ownedTransaction.RollbackAsync(cancellationToken);
                dbContext.ChangeTracker.Clear();
            }
            throw;
        }
    }

    private async Task CancelActiveGatewayScopesAsync(
        long instanceId,
        string completionReason,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var executions = await dbContext.GatewayExecutions
            .Where(execution => execution.InstanceId == instanceId
                                && execution.Status == GatewayExecutionStatuses.Active)
            .OrderBy(execution => execution.Id)
            .ToListAsync(cancellationToken);
        executions = executions
            .Where(execution => execution.Status == GatewayExecutionStatuses.Active)
            .ToList();
        if (executions.Count == 0)
        {
            return;
        }

        var executionIds = executions.Select(execution => execution.Id).ToArray();
        var activeBranches = await dbContext.GatewayBranches
            .Where(branch => executionIds.Contains(branch.ExecutionId)
                             && branch.Status == GatewayBranchStatuses.Active)
            .OrderBy(branch => branch.Id)
            .ToListAsync(cancellationToken);
        foreach (var branch in activeBranches)
        {
            if (branch.Status != GatewayBranchStatuses.Active)
            {
                continue;
            }
            branch.Status = GatewayBranchStatuses.Cancelled;
            branch.UpdatedAt = now;
            branch.CompletedAt = now;
        }

        foreach (var execution in executions)
        {
            if (execution.Status != GatewayExecutionStatuses.Active)
            {
                continue;
            }
            execution.Status = GatewayExecutionStatuses.Cancelled;
            execution.CompletionReason = completionReason;
            execution.InterruptingNodeId = null;
            execution.InterruptingTokenId = null;
            execution.UpdatedAt = now;
            execution.CompletedAt = now;
        }
    }

    private static InboxListItem ToInboxListItem(InboxPageRow row)
    {
        MultiInstanceProgressRecord? progress = null;
        if (row.MultiInstanceExecutionId is not null)
        {
            if (row.MiId is null
                || row.MiInstanceId is null
                || row.MiTokenId is null
                || row.MiNodeId is null
                || row.MiMode is null
                || row.MiSource is null
                || row.MiOnePerActor is null
                || row.MiResultVariable is null
                || row.MiStatus is null
                || row.MiTotalCount is null
                || row.MiCompletedCount is null
                || row.MiCancelledCount is null
                || row.MiCreatedAt is null
                || row.MiUpdatedAt is null)
            {
                throw new InvalidOperationException(
                    $"User task #{row.UserTaskId} references a missing multi-instance execution.");
            }

            var execution = new MultiInstanceExecutionRecord(
                row.MiId.Value,
                row.MiInstanceId.Value,
                row.MiTokenId.Value,
                row.MiNodeId.Value,
                row.MiMode,
                row.MiSource,
                row.MiOnePerActor.Value,
                row.MiResultVariable,
                row.MiStatus,
                row.MiTotalCount.Value,
                row.MiCompletedCount.Value,
                row.MiCancelledCount.Value,
                row.MiWinningFlowId,
                row.MiCompletionReason,
                row.MiCreatedAt.Value,
                row.MiUpdatedAt.Value,
                row.MiCompletedAt);
            progress = new MultiInstanceProgressRecord(
                execution,
                row.MiActiveTaskCount,
                row.MiPendingTaskCount,
                row.MiCancelledTaskCount,
                ParseFlowCounts(row.MiFlowCountsJson));
        }

        // The page's inner joins fill every column below; a missing one is a broken row.
        return new InboxListItem(
            Required(row.InstanceId, nameof(row.InstanceId)),
            Required(row.WorkflowId, nameof(row.WorkflowId)),
            Required(row.WorkflowDefinitionId, nameof(row.WorkflowDefinitionId)),
            row.WorkflowName ?? throw MissingInboxColumn(nameof(row.WorkflowName)),
            Required(row.WorkflowVersion, nameof(row.WorkflowVersion)),
            row.BusinessKey,
            row.BusinessKeyUniqueness,
            Required(row.TokenId, nameof(row.TokenId)),
            Required(row.UserTaskId, nameof(row.UserTaskId)),
            row.MultiInstanceExecutionId,
            row.ItemIndex,
            ParseJsonValue(row.ItemValueJson),
            row.Assignee,
            Required(row.CurrentNodeId, nameof(row.CurrentNodeId)),
            row.CurrentNodeName ?? throw MissingInboxColumn(nameof(row.CurrentNodeName)),
            row.CurrentNodeExternalId,
            row.CurrentNodeType ?? throw MissingInboxColumn(nameof(row.CurrentNodeType)),
            row.CurrentNodeRoles ?? throw MissingInboxColumn(nameof(row.CurrentNodeRoles)),
            Required(row.CurrentRequiresClaim, nameof(row.CurrentRequiresClaim)),
            Required(row.CurrentRequiresAssignment, nameof(row.CurrentRequiresAssignment)),
            row.Status ?? throw MissingInboxColumn(nameof(row.Status)),
            row.ClaimedBy,
            row.StartedBy,
            Required(row.TaskCreatedAt, nameof(row.TaskCreatedAt)),
            Required(row.TaskUpdatedAt, nameof(row.TaskUpdatedAt)),
            Required(row.InstanceCreatedAt, nameof(row.InstanceCreatedAt)),
            Required(row.InstanceUpdatedAt, nameof(row.InstanceUpdatedAt)),
            ParseVariables(row.VariablesJson),
            progress)
        {
            RolePolicyId = row.RolePolicyId,
            ActingFor = row.ActingFor,
            DelegationId = row.DelegationId,
            DueAt = row.DueAt,
            Priority = row.Priority
        };

        static T Required<T>(T? value, string column) where T : struct =>
            value ?? throw MissingInboxColumn(column);
    }

    private static InvalidOperationException MissingInboxColumn(string column) =>
        new($"An inbox row with a task has no {column}.");

    private static JsonElement? ParseJsonValue(string? json)
    {
        if (json is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static IReadOnlyDictionary<string, JsonElement> ParseVariables(string json)
    {
        using var document = JsonDocument.Parse(json);
        var variables = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            variables[property.Name] = property.Value.Clone();
        }

        return variables;
    }

    private static IReadOnlyDictionary<int, int> ParseFlowCounts(string json)
    {
        using var document = JsonDocument.Parse(json);
        var counts = new Dictionary<int, int>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (int.TryParse(property.Name, out var flowId))
            {
                counts[flowId] = property.Value.GetInt32();
            }
        }

        return counts;
    }

    // Unmapped EF Core raw-SQL result. JSONB aggregates are projected as text so
    // the persistence boundary owns cloning JsonElement values and no JsonDocument
    // lifetime escapes this repository.
    private sealed class ReactivationTargetVisitRow
    {
        public long NodeExecutionId { get; set; }
        public long WorkflowDefinitionId { get; set; }
        public long ExecutionTokenId { get; set; }
        public long? UserTaskId { get; set; }
        public long? MultiInstanceExecutionId { get; set; }
        public int NodeId { get; set; }
        public string NodeName { get; set; } = string.Empty;
        public string? NodeExternalId { get; set; }
        public string NodeType { get; set; } = string.Empty;
        public string ExecutionKind { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public long? EntryGatewayBranchId { get; set; }
        public DateTimeOffset? StartedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
    }

    private sealed class ReactivationRuntimeStateRow
    {
        public long ActiveExecutionTokenCount { get; set; }
        public long OpenUserTaskCount { get; set; }
        public long OpenNodeExecutionCount { get; set; }
        public long ActiveMultiInstanceExecutionCount { get; set; }
        public long ActiveGatewayExecutionCount { get; set; }
        public long ActiveGatewayBranchCount { get; set; }
        public long NonTerminalWorkflowJobCount { get; set; }
        public long OpenIncidentCount { get; set; }
        public long ActiveOrPausedTimerSubscriptionCount { get; set; }
        public long ActiveConditionalBoundarySubscriptionCount { get; set; }
        public long ActiveSignalSubscriptionCount { get; set; }
        public long[] NonResetComplexGatewayStateIds { get; set; } = [];
        public long[] RetainedComplexLineageTokenIds { get; set; } = [];
    }

    // The inbox statement returns the total on every row and, for a page past the end, one row
    // with the total alone, so every column of a task is nullable here; ToInboxListItem reads
    // only rows with a task, whose inner joins fill them.
    private sealed class InboxPageRow
    {
        public long TotalCount { get; set; }
        public long? RolePolicyId { get; set; }
        public long? InstanceId { get; set; }
        public long? WorkflowId { get; set; }
        public long? WorkflowDefinitionId { get; set; }
        public string? WorkflowName { get; set; }
        public int? WorkflowVersion { get; set; }
        public string? BusinessKey { get; set; }
        public string? BusinessKeyUniqueness { get; set; }
        public long? TokenId { get; set; }
        public long? UserTaskId { get; set; }
        public long? MultiInstanceExecutionId { get; set; }
        public int? ItemIndex { get; set; }
        public string? ItemValueJson { get; set; }
        public string? Assignee { get; set; }
        public int? CurrentNodeId { get; set; }
        public string? CurrentNodeName { get; set; }
        public string? CurrentNodeExternalId { get; set; }
        public string? CurrentNodeType { get; set; }
        public string[]? CurrentNodeRoles { get; set; }
        public bool? CurrentRequiresClaim { get; set; }
        public bool? CurrentRequiresAssignment { get; set; }
        public string? Status { get; set; }
        public string? ClaimedBy { get; set; }
        public long? DelegationId { get; set; }
        public string? ActingFor { get; set; }
        public string? StartedBy { get; set; }
        public DateTimeOffset? TaskCreatedAt { get; set; }
        public DateTimeOffset? TaskUpdatedAt { get; set; }
        public DateTimeOffset? InstanceCreatedAt { get; set; }
        public DateTimeOffset? InstanceUpdatedAt { get; set; }
        public DateTimeOffset? DueAt { get; set; }
        public int? Priority { get; set; }
        public string VariablesJson { get; set; } = string.Empty;
        public long? MiId { get; set; }
        public long? MiInstanceId { get; set; }
        public long? MiTokenId { get; set; }
        public int? MiNodeId { get; set; }
        public string? MiMode { get; set; }
        public string? MiSource { get; set; }
        public bool? MiOnePerActor { get; set; }
        public string? MiResultVariable { get; set; }
        public string? MiStatus { get; set; }
        public int? MiTotalCount { get; set; }
        public int? MiCompletedCount { get; set; }
        public int? MiCancelledCount { get; set; }
        public int? MiWinningFlowId { get; set; }
        public string? MiCompletionReason { get; set; }
        public DateTimeOffset? MiCreatedAt { get; set; }
        public DateTimeOffset? MiUpdatedAt { get; set; }
        public DateTimeOffset? MiCompletedAt { get; set; }
        public int MiActiveTaskCount { get; set; }
        public int MiPendingTaskCount { get; set; }
        public int MiCancelledTaskCount { get; set; }
        public string MiFlowCountsJson { get; set; } = string.Empty;
    }

    private static UserTaskRecord ToUserTaskRecord(UserTaskPageRow row) =>
        new(row.Id, row.InstanceId, row.TokenId, row.NodeId, row.NodeName,
            row.NodeExternalId, row.Roles, row.RequiresClaim, row.RequiresAssignment,
            row.Status, row.ClaimedBy, row.MultiInstanceExecutionId, row.ItemIndex,
            ParseJsonValue(row.ItemValueJson), row.Assignee, row.SelectedFlowId,
            ParseOptionalDictionary(row.ResultJson), row.CompletedBy, row.CompletedByRoles,
            row.CreatedAt, row.UpdatedAt, row.CompletedAt, row.NodeExecutionId)
        {
            RolePolicyId = row.RolePolicyId,
            CompletedActingFor = row.CompletedActingFor,
            CompletionDelegationId = row.CompletionDelegationId,
            ActingFor = row.ActingFor,
            DelegationId = row.DelegationId,
            DueAt = row.DueAt,
            Priority = row.Priority
        };

    private static Dictionary<string, JsonElement>? ParseOptionalDictionary(string? json) =>
        json is null
            ? null
            : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);

    private sealed class UserTaskPageRow
    {
        public long? RolePolicyId { get; set; }
        public long Id { get; set; }
        public long InstanceId { get; set; }
        public long TokenId { get; set; }
        public int NodeId { get; set; }
        public string NodeName { get; set; } = string.Empty;
        public string? NodeExternalId { get; set; }
        public string[] Roles { get; set; } = [];
        public bool RequiresClaim { get; set; }
        public bool RequiresAssignment { get; set; }
        public string Status { get; set; } = string.Empty;
        public string? ClaimedBy { get; set; }
        public long? MultiInstanceExecutionId { get; set; }
        public int? ItemIndex { get; set; }
        public string? ItemValueJson { get; set; }
        public string? Assignee { get; set; }
        public int? SelectedFlowId { get; set; }
        public string? ResultJson { get; set; }
        public string? CompletedBy { get; set; }
        public string[]? CompletedByRoles { get; set; }
        public string? CompletedActingFor { get; set; }
        public long? CompletionDelegationId { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        public DateTimeOffset? DueAt { get; set; }
        public int? Priority { get; set; }
        public long? NodeExecutionId { get; set; }
        public long? DelegationId { get; set; }
        public string? ActingFor { get; set; }
    }

    private async Task<IReadOnlyList<ManagedUserTaskRecord>> ToManagedUserTaskRecordsAsync(
        IReadOnlyList<UserTaskEntity> tasks,
        bool includeVariables,
        CancellationToken cancellationToken)
    {
        if (tasks.Count == 0) return [];
        var instanceIds = tasks.Select(task => task.InstanceId).Distinct().ToList();
        var instances = await dbContext.WorkflowInstances.AsNoTracking()
            .Where(instance => instanceIds.Contains(instance.Id))
            .ToDictionaryAsync(instance => instance.Id, cancellationToken);
        var definitionIds = instances.Values
            .Select(instance => instance.WorkflowDefinitionId)
            .Distinct()
            .ToList();
        var definitions = await dbContext.WorkflowDefinitions.AsNoTracking()
            .Where(definition => definitionIds.Contains(definition.Id))
            .Select(definition => new
            {
                definition.Id,
                definition.WorkflowKey,
                definition.Name,
                definition.Version
            })
            .ToDictionaryAsync(definition => definition.Id, cancellationToken);
        var variablesByInstance = includeVariables
            ? await GetLatestVariableValuesAsync(instanceIds, cancellationToken)
            : null;

        return tasks.Select(task =>
        {
            var instance = instances[task.InstanceId];
            var definition = definitions[instance.WorkflowDefinitionId];
            return new ManagedUserTaskRecord(
                task.Id,
                task.InstanceId,
                task.TokenId,
                definition.Id,
                definition.WorkflowKey,
                definition.Name,
                definition.Version,
                instance.BusinessKey,
                task.NodeId,
                task.NodeName,
                task.NodeExternalId,
                task.Roles,
                task.RequiresClaim,
                task.RequiresAssignment,
                task.ClaimedBy,
                task.Assignee,
                task.MultiInstanceExecutionId,
                task.ItemIndex,
                task.ItemValueJson?.RootElement.Clone(),
                task.CreatedAt,
                task.UpdatedAt,
                variablesByInstance is null
                    ? null
                    : variablesByInstance.GetValueOrDefault(task.InstanceId)
                      ?? new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.OrdinalIgnoreCase))
            {
                Status = task.Status,
                RolePolicyId = task.RolePolicyId,
                DueAt = task.DueAt,
                Priority = task.Priority
            };
        }).ToList();
    }

    public async Task<MultiInstanceExecutionRecord> AddMultiInstanceAsync(
        long instanceId,
        long tokenId,
        CurrentNodeSnapshot node,
        MultiInstanceModel configuration,
        IReadOnlyList<System.Text.Json.JsonElement?> items,
        IReadOnlyList<int> outcomeFlowIds,
        NodeExecutionActorRecord triggeredBy,
        CancellationToken cancellationToken)
    {
        var token = dbContext.ExecutionTokens.Local.SingleOrDefault(t => t.Id == tokenId)
            ?? await dbContext.ExecutionTokens.SingleAsync(
                t => t.Id == tokenId
                     && t.InstanceId == instanceId
                     && t.Status == ExecutionTokenStatuses.Active,
                cancellationToken);
        var workflowDefinitionId = await GetCurrentWorkflowDefinitionIdAsync(
            instanceId,
            cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var execution = new MultiInstanceExecutionEntity
        {
            InstanceId = instanceId,
            TokenId = tokenId,
            NodeId = node.Id,
            Mode = configuration.Mode,
            Source = configuration.Source,
            OnePerActor = configuration.Source == MultiInstanceSources.Cardinality
                          && configuration.OnePerActor,
            ResultVariable = configuration.ResultVariable,
            Status = MultiInstanceExecutionStatuses.Active,
            TotalCount = items.Count,
            CreatedAt = now,
            UpdatedAt = now
        };
        var ownsTransaction = dbContext.Database.CurrentTransaction is null;
        await using var ownedTransaction = ownsTransaction
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        try
        {
            var transaction = (NpgsqlTransaction)(dbContext.Database.CurrentTransaction
                ?? throw new InvalidOperationException(
                    "Multi-instance fan-out requires a database transaction."))
                .GetDbTransaction();
            var connection = transaction.Connection
                ?? throw new InvalidOperationException(
                    "The multi-instance transaction has no PostgreSQL connection.");

            var ownerInstance = dbContext.WorkflowInstances.Local.SingleOrDefault(row => row.Id == instanceId)
                ?? await dbContext.WorkflowInstances.SingleAsync(row => row.Id == instanceId, cancellationToken);
            // Async-before fan-out can create the first retained evidence of this
            // arrival without moving the token. Invalidate diagram summaries in
            // this same transaction, including arrivals from async-after/MI sources.
            ownerInstance.UpdatedAt = now;
            execution.RolePolicy = await CreateRolePolicyAsync(ownerInstance, node, now, cancellationToken);
            await dbContext.SaveChangesAsync(cancellationToken);
            execution.RolePolicyId = execution.RolePolicy.Id;
            node = node with { Roles = execution.RolePolicy.Roles };

            await using (var insertExecution = new NpgsqlCommand(
                """
                INSERT INTO flowbit.multi_instance_executions
                    ("InstanceId", "TokenId", "NodeId", "Mode", "Source",
                     "OnePerActor", "ResultVariable", "Status", "TotalCount",
                     "CompletedCount", "CancelledCount", "CreatedAt", "UpdatedAt", "RolePolicyId")
                VALUES
                    (@instance_id, @token_id, @node_id, @mode, @source,
                     @one_per_actor, @result_variable, 'active', @total_count,
                     0, 0, @now, @now, @role_policy_id)
                RETURNING "Id"
                """,
                connection,
                transaction))
            {
                insertExecution.Parameters.AddWithValue("instance_id", instanceId);
                insertExecution.Parameters.AddWithValue("token_id", tokenId);
                insertExecution.Parameters.AddWithValue("node_id", node.Id);
                insertExecution.Parameters.AddWithValue("role_policy_id", execution.RolePolicyId.Value);
                insertExecution.Parameters.AddWithValue("mode", configuration.Mode);
                insertExecution.Parameters.AddWithValue("source", configuration.Source);
                insertExecution.Parameters.AddWithValue("one_per_actor", execution.OnePerActor);
                insertExecution.Parameters.AddWithValue("result_variable", configuration.ResultVariable);
                insertExecution.Parameters.AddWithValue("total_count", items.Count);
                insertExecution.Parameters.AddWithValue("now", now);
                execution.Id = Convert.ToInt64(
                    await insertExecution.ExecuteScalarAsync(cancellationToken),
                    System.Globalization.CultureInfo.InvariantCulture);
            }

            await using (var insertFlowCounts = new NpgsqlCommand(
                """
                INSERT INTO flowbit.multi_instance_flow_counts
                    ("ExecutionId", "FlowId", "CompletedCount")
                SELECT @execution_id, flow_id, 0
                FROM unnest(@flow_ids::integer[]) AS flow_id
                """,
                connection,
                transaction))
            {
                insertFlowCounts.Parameters.AddWithValue("execution_id", execution.Id);
                insertFlowCounts.Parameters.AddWithValue(
                    "flow_ids",
                    outcomeFlowIds.Distinct().ToArray());
                await insertFlowCounts.ExecuteNonQueryAsync(cancellationToken);
            }

            var itemValues = items
                .Select(static item => item?.GetRawText())
                .ToArray();
            var assignees = configuration.Source == MultiInstanceSources.Collection
                ? items.Select(static item => item?.GetString()?.Trim()).ToArray()
                : new string?[items.Count];
            await using (var insertItems = new NpgsqlCommand(
                """
                WITH item_source AS
                (
                    SELECT
                        (ordinality - 1)::integer AS item_index,
                        item_value,
                        assignee,
                        CASE
                            WHEN @parallel OR ordinality = 1 THEN 'active'
                            ELSE 'pending'
                        END AS item_status
                    FROM unnest(@item_values::text[], @assignees::text[])
                        WITH ORDINALITY AS source(item_value, assignee, ordinality)
                ),
                inserted_tasks AS
                (
                    INSERT INTO flowbit.user_tasks
                        ("InstanceId", "TokenId", "NodeId", "NodeName",
                         "NodeExternalId", "Roles", "RequiresClaim",
                         "RequiresAssignment", "Status", "CreatedAt", "UpdatedAt",
                         "MultiInstanceExecutionId", "ItemIndex", "ItemValueJson",
                         "Assignee", "RolePolicyId", "DueAt", "Priority")
                    SELECT
                        @instance_id, @token_id, @node_id, @node_name,
                        @node_external_id, @roles, @requires_claim,
                        @requires_assignment, item_status, @now, @now,
                        @execution_id, item_index,
                        CASE
                            WHEN item_value IS NULL THEN NULL
                            ELSE item_value::jsonb
                        END,
                        assignee, @role_policy_id, @due_at, @priority
                    FROM item_source
                    ORDER BY item_index
                    RETURNING "Id", "ItemIndex", "Status"
                ),
                inserted_executions AS
                (
                    INSERT INTO flowbit.node_executions
                        ("InstanceId", "WorkflowDefinitionId", "ExecutionTokenId",
                         "UserTaskId",
                         "MultiInstanceExecutionId", "ItemIndex", "NodeId",
                         "NodeName", "NodeExternalId", "NodeType", "ExecutionKind",
                         "Status", "EntryGatewayBranchId", "EnteredViaFlowId",
                         "NodeRolesJson", "TriggeredBy", "TriggeredByRolesJson", "TriggeredByClaimsJson",
                         "TriggeredActingFor", "TriggeredDelegationId", "CreatedAt",
                         "StartedAt", "UpdatedAt", "IsCutoverSeeded")
                    SELECT
                        @instance_id, @workflow_definition_id, @token_id, task."Id",
                        @execution_id, task."ItemIndex", @node_id,
                        @node_name, @node_external_id, @node_type, 'userTaskItem',
                        task."Status", @entry_gateway_branch_id, @entered_via_flow_id,
                        @node_roles, @triggered_by, @triggered_by_roles, @triggered_by_claims,
                        @triggered_acting_for, @triggered_delegation_id, @now,
                        CASE WHEN task."Status" = 'pending' THEN NULL ELSE @now END,
                        @now, false
                    FROM inserted_tasks AS task
                    ORDER BY task."ItemIndex"
                    RETURNING "Id"
                )
                SELECT count(*) FROM inserted_executions
                """,
                connection,
                transaction))
            {
                insertItems.Parameters.AddWithValue("instance_id", instanceId);
                insertItems.Parameters.AddWithValue(
                    "workflow_definition_id",
                    workflowDefinitionId);
                insertItems.Parameters.AddWithValue("token_id", tokenId);
                insertItems.Parameters.AddWithValue("execution_id", execution.Id);
                insertItems.Parameters.AddWithValue("node_id", node.Id);
                insertItems.Parameters.AddWithValue("role_policy_id", execution.RolePolicyId.Value);
                insertItems.Parameters.AddWithValue("node_name", node.Name);
                insertItems.Parameters.Add(new NpgsqlParameter(
                    "node_external_id",
                    NpgsqlDbType.Text)
                {
                    Value = (object?)node.ExternalId ?? DBNull.Value
                });
                insertItems.Parameters.AddWithValue("node_type", node.Type);
                insertItems.Parameters.AddWithValue("roles", node.Roles.ToArray());
                insertItems.Parameters.AddWithValue(
                    "requires_claim",
                    configuration.Source == MultiInstanceSources.Cardinality && node.RequiresClaim);
                insertItems.Parameters.AddWithValue(
                    "requires_assignment",
                    node.RequiresAssignment);
                insertItems.Parameters.AddWithValue(
                    "parallel",
                    configuration.Mode == MultiInstanceModes.Parallel);
                insertItems.Parameters.Add(new NpgsqlParameter(
                    "item_values",
                    NpgsqlDbType.Array | NpgsqlDbType.Text)
                {
                    Value = itemValues
                });
                insertItems.Parameters.Add(new NpgsqlParameter(
                    "assignees",
                    NpgsqlDbType.Array | NpgsqlDbType.Text)
                {
                    Value = assignees
                });
                insertItems.Parameters.Add(new NpgsqlParameter(
                    "entry_gateway_branch_id",
                    NpgsqlDbType.Bigint)
                {
                    Value = (object?)token.GatewayBranchId ?? DBNull.Value
                });
                insertItems.Parameters.Add(new NpgsqlParameter(
                    "entered_via_flow_id",
                    NpgsqlDbType.Integer)
                {
                    Value = (object?)token.ArrivedViaFlowId ?? DBNull.Value
                });
                insertItems.Parameters.Add(new NpgsqlParameter(
                    "node_roles",
                    NpgsqlDbType.Jsonb)
                {
                    Value = JsonSerializer.Serialize(node.Roles)
                });
                insertItems.Parameters.Add(new NpgsqlParameter(
                    "triggered_by",
                    NpgsqlDbType.Text)
                {
                    Value = (object?)triggeredBy.User ?? DBNull.Value
                });
                insertItems.Parameters.Add(new NpgsqlParameter(
                    "triggered_by_roles",
                    NpgsqlDbType.Jsonb)
                {
                    Value = JsonSerializer.Serialize(triggeredBy.Roles)
                });
                insertItems.Parameters.Add(new NpgsqlParameter("triggered_by_claims", NpgsqlDbType.Jsonb)
                {
                    Value = triggeredBy.AuditClaims is null
                        ? DBNull.Value
                        : JsonSerializer.Serialize(triggeredBy.AuditClaims)
                });
                insertItems.Parameters.Add(new NpgsqlParameter(
                    "triggered_acting_for",
                    NpgsqlDbType.Text)
                {
                    Value = (object?)triggeredBy.ActingFor ?? DBNull.Value
                });
                insertItems.Parameters.Add(new NpgsqlParameter(
                    "triggered_delegation_id",
                    NpgsqlDbType.Bigint)
                {
                    Value = (object?)triggeredBy.DelegationId ?? DBNull.Value
                });
                // Every child, including pending sequential ones, gets the
                // execution's due time and priority.
                insertItems.Parameters.Add(new NpgsqlParameter(
                    "due_at",
                    NpgsqlDbType.TimestampTz)
                {
                    Value = (object?)(ResolveDueAt(node, now)
                        ?? await ResolveWorkingDueAtAsync(instanceId, node, now, cancellationToken))
                        ?? DBNull.Value
                });
                insertItems.Parameters.Add(new NpgsqlParameter(
                    "priority",
                    NpgsqlDbType.Integer)
                {
                    Value = (object?)node.Priority ?? DBNull.Value
                });
                insertItems.Parameters.AddWithValue("now", now);
                var inserted = Convert.ToInt32(
                    await insertItems.ExecuteScalarAsync(cancellationToken),
                    System.Globalization.CultureInfo.InvariantCulture);
                if (inserted != items.Count)
                {
                    throw new InvalidOperationException(
                        $"Multi-instance fan-out created {inserted} item executions; expected {items.Count}.");
                }
            }

            dbContext.MultiInstanceExecutions.Attach(execution);
            token.CurrentNodeExecution = null;
            token.CurrentNodeExecutionId = null;
            if (ownedTransaction is not null)
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                await ownedTransaction.CommitAsync(cancellationToken);
            }
            return ToRecord(execution);
        }
        catch
        {
            if (ownedTransaction is not null)
            {
                await ownedTransaction.RollbackAsync(cancellationToken);
                dbContext.ChangeTracker.Clear();
            }
            throw;
        }
    }

    public async Task<MultiInstanceExecutionRecord?> GetActiveMultiInstanceAsync(
        long tokenId,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        MultiInstanceExecutionEntity? entity;
        if (forUpdate)
        {
            entity = await dbContext.MultiInstanceExecutions
                .FromSqlInterpolated($"SELECT * FROM flowbit.multi_instance_executions WHERE \"TokenId\" = {tokenId} AND \"ActivityKind\" = 'userTask' AND \"Status\" = {MultiInstanceExecutionStatuses.Active} ORDER BY \"Id\" DESC LIMIT 1 FOR UPDATE")
                .Include(execution => execution.RolePolicy)
                .SingleOrDefaultAsync(cancellationToken);
        }
        else
        {
            entity = await dbContext.MultiInstanceExecutions.Include(execution => execution.RolePolicy).AsNoTracking()
                .Where(e => e.ActivityKind == "userTask" && e.TokenId == tokenId
                            && e.Status == MultiInstanceExecutionStatuses.Active)
                .OrderByDescending(e => e.Id)
                .FirstOrDefaultAsync(cancellationToken);
        }
        return entity is null ? null : ToRecord(entity);
    }

    public async Task<IReadOnlyList<MultiInstanceExecutionRecord>> ListMultiInstancesAsync(
        long instanceId,
        string? status,
        CancellationToken cancellationToken)
    {
        var query = dbContext.MultiInstanceExecutions.Include(execution => execution.RolePolicy).AsNoTracking()
            .Where(execution => execution.ActivityKind == "userTask" && execution.InstanceId == instanceId);
        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(execution => execution.Status == status);
        }
        return (await query.OrderBy(execution => execution.Id).ToListAsync(cancellationToken))
            .Select(ToRecord)
            .ToList();
    }

    public async Task<IReadOnlyList<MultiInstanceExecutionRecord>> ListCurrentMultiInstancesAsync(
        long instanceId,
        CancellationToken cancellationToken)
    {
        var entities = await dbContext.MultiInstanceExecutions.Include(execution => execution.RolePolicy).AsNoTracking()
            .Where(execution =>
                execution.ActivityKind == "userTask" && execution.InstanceId == instanceId
                && execution.Status == MultiInstanceExecutionStatuses.Active)
            .OrderBy(execution => execution.Id)
            .ToListAsync(cancellationToken);
        var byId = entities.ToDictionary(execution => execution.Id);
        foreach (var tracked in dbContext.MultiInstanceExecutions.Local.Where(execution =>
                     execution.ActivityKind == "userTask" && execution.InstanceId == instanceId))
        {
            byId[tracked.Id] = tracked;
        }
        return byId.Values
            .OrderBy(execution => execution.Id)
            .Select(ToRecord)
            .ToList();
    }

    public async Task<UserTaskRecord?> GetUserTaskAsync(long taskId, bool forUpdate, CancellationToken cancellationToken)
    {
        UserTaskEntity? entity;
        if (forUpdate)
        {
            entity = await dbContext.UserTasks
                .FromSqlInterpolated($"SELECT * FROM flowbit.user_tasks WHERE \"Id\" = {taskId} FOR UPDATE")
                .Include(task => task.RolePolicy)
                .SingleOrDefaultAsync(cancellationToken);
        }
        else
        {
            entity = await dbContext.UserTasks.Include(task => task.RolePolicy).AsNoTracking()
                .SingleOrDefaultAsync(t => t.Id == taskId, cancellationToken);
        }
        if (entity is null)
        {
            return null;
        }
        var nodeExecutionId = dbContext.NodeExecutions.Local
            .SingleOrDefault(execution => execution.UserTaskId == entity.Id)?.Id
            ?? await dbContext.NodeExecutions.AsNoTracking()
                .Where(execution => execution.UserTaskId == entity.Id)
                .Select(execution => (long?)execution.Id)
                .SingleOrDefaultAsync(cancellationToken);
        return ToRecord(entity, nodeExecutionId);
    }

    public Task<bool> IsUserTaskVisibleAsync(
        long taskId,
        InboxVisibilityEvaluationContext visibilityContext,
        string? actingFor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(visibilityContext);
        var args = VisibilityPredicateParameters(visibilityContext, actingFor);
        args.Add(("taskId", taskId));
#pragma warning disable EF1002
        return dbContext.Database.SqlQueryRaw<bool>(
                """
                SELECT CASE
                    WHEN ut."InboxVisibilityConditionId" IS NULL THEN TRUE
                    ELSE flowbit.evaluate_inbox_visibility_condition(
                        inbox_condition."ProgramJson",
                        COALESCE(inbox_values."ValuesJson", jsonb_build_object()),
                        (@visibilityFixedValues)::jsonb
                        || jsonb_strip_nulls(jsonb_build_object(
                            'sys.user', @user,
                            'sys.actingfor', @actingFor::text,
                            'sys.instanceid', w."Id",
                            'sys.workflowid', w."WorkflowDefinitionId",
                            'sys.workflowname', wd."Name",
                            'sys.nodeid', ut."NodeId",
                            'sys.nodename', ut."NodeName"
                        ))
                    ) IS TRUE
                END AS "Value"
                FROM flowbit.user_tasks ut
                JOIN flowbit.workflow_instances w ON w."Id" = ut."InstanceId"
                JOIN flowbit.workflow_definitions wd ON wd."Id" = w."WorkflowDefinitionId"
                LEFT JOIN flowbit.workflow_definition_user_task_conditions inbox_condition
                       ON inbox_condition."Id" = ut."InboxVisibilityConditionId"
                LEFT JOIN LATERAL (
                    SELECT jsonb_object_agg(effective."VariableName", effective."ValueJson") AS "ValuesJson"
                    FROM (
                        SELECT value."VariableName", value."ValueJson"
                        FROM flowbit.instance_variable_current_values value
                        WHERE value."InstanceId" = w."Id"
                          AND value."VariableName" = ANY(inbox_condition."VariableNames")
                          AND NOT EXISTS (
                              SELECT 1
                              FROM flowbit.workflow_definition_shared_variable_bindings binding
                              WHERE binding."WorkflowDefinitionId" = w."WorkflowDefinitionId"
                                AND binding."Alias"::text = value."VariableName"
                          )
                        UNION ALL
                        SELECT binding."Alias"::text, current_value."ValueJson"
                        FROM flowbit.workflow_definition_shared_variable_bindings binding
                        JOIN flowbit.shared_variable_current_values current_value
                          ON current_value."SharedVariableId" = binding."SharedVariableId"
                         AND NOT current_value."IsDeleted"
                        WHERE binding."WorkflowDefinitionId" = w."WorkflowDefinitionId"
                          AND binding."Alias"::text = ANY(inbox_condition."VariableNames")
                    ) effective
                ) inbox_values ON inbox_condition."Id" IS NOT NULL
                WHERE ut."Id" = @taskId
                """,
                BuildParameters(args))
            .SingleOrDefaultAsync(cancellationToken);
#pragma warning restore EF1002
    }

    public Task<bool> IsUserTaskNodeVisibleAsync(
        long instanceId,
        int nodeId,
        InboxVisibilityEvaluationContext visibilityContext,
        string? actingFor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(visibilityContext);
        var args = VisibilityPredicateParameters(visibilityContext, actingFor);
        args.Add(("instanceId", instanceId));
        args.Add(("nodeId", nodeId));
#pragma warning disable EF1002
        return dbContext.Database.SqlQueryRaw<bool>(
                """
                SELECT CASE
                    WHEN inbox_condition."Id" IS NULL THEN TRUE
                    ELSE flowbit.evaluate_inbox_visibility_condition(
                        inbox_condition."ProgramJson",
                        COALESCE(inbox_values."ValuesJson", jsonb_build_object()),
                        (@visibilityFixedValues)::jsonb
                        || jsonb_strip_nulls(jsonb_build_object(
                            'sys.user', @user,
                            'sys.actingfor', @actingFor::text,
                            'sys.instanceid', w."Id",
                            'sys.workflowid', w."WorkflowDefinitionId",
                            'sys.workflowname', wd."Name",
                            'sys.nodeid', @nodeId,
                            'sys.nodename', inbox_condition."NodeName"
                        ))
                    ) IS TRUE
                END AS "Value"
                FROM flowbit.workflow_instances w
                JOIN flowbit.workflow_definitions wd ON wd."Id" = w."WorkflowDefinitionId"
                LEFT JOIN flowbit.workflow_definition_user_task_conditions inbox_condition
                       ON inbox_condition."WorkflowDefinitionId" = w."WorkflowDefinitionId"
                      AND inbox_condition."NodeId" = @nodeId
                LEFT JOIN LATERAL (
                    SELECT jsonb_object_agg(effective."VariableName", effective."ValueJson") AS "ValuesJson"
                    FROM (
                        SELECT value."VariableName", value."ValueJson"
                        FROM flowbit.instance_variable_current_values value
                        WHERE value."InstanceId" = w."Id"
                          AND value."VariableName" = ANY(inbox_condition."VariableNames")
                          AND NOT EXISTS (
                              SELECT 1
                              FROM flowbit.workflow_definition_shared_variable_bindings binding
                              WHERE binding."WorkflowDefinitionId" = w."WorkflowDefinitionId"
                                AND binding."Alias"::text = value."VariableName"
                          )
                        UNION ALL
                        SELECT binding."Alias"::text, current_value."ValueJson"
                        FROM flowbit.workflow_definition_shared_variable_bindings binding
                        JOIN flowbit.shared_variable_current_values current_value
                          ON current_value."SharedVariableId" = binding."SharedVariableId"
                         AND NOT current_value."IsDeleted"
                        WHERE binding."WorkflowDefinitionId" = w."WorkflowDefinitionId"
                          AND binding."Alias"::text = ANY(inbox_condition."VariableNames")
                    ) effective
                ) inbox_values ON inbox_condition."Id" IS NOT NULL
                WHERE w."Id" = @instanceId
                """,
                BuildParameters(args))
            .SingleOrDefaultAsync(cancellationToken);
#pragma warning restore EF1002
    }

    private static List<(string Name, object Value)> VisibilityPredicateParameters(
        InboxVisibilityEvaluationContext visibilityContext,
        string? actingFor) =>
        [
            ("user", visibilityContext.User),
            ("actingFor", (object?)actingFor ?? DBNull.Value),
            ("visibilityFixedValues", SerializeFixedVisibilityValues(visibilityContext))
        ];

    public async Task<UserTaskRecord?> GetActiveUserTaskAsync(
        long instanceId,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<UserTaskEntity> entities;
        if (forUpdate)
        {
            entities = await dbContext.UserTasks
                .FromSqlInterpolated($"SELECT * FROM flowbit.user_tasks WHERE \"InstanceId\" = {instanceId} AND \"Status\" = {UserTaskStatuses.Active} ORDER BY \"Id\" FOR UPDATE")
                .Include(task => task.RolePolicy)
                .ToListAsync(cancellationToken);
        }
        else
        {
            entities = await dbContext.UserTasks.Include(task => task.RolePolicy).AsNoTracking()
                .Where(t => t.InstanceId == instanceId && t.Status == UserTaskStatuses.Active)
                .OrderBy(t => t.Id)
                .ToListAsync(cancellationToken);
        }

        var activeById = entities.ToDictionary(t => t.Id);
        foreach (var tracked in dbContext.UserTasks.Local.Where(t => t.InstanceId == instanceId))
        {
            if (tracked.Status == UserTaskStatuses.Active)
            {
                activeById[tracked.Id] = tracked;
            }
            else
            {
                activeById.Remove(tracked.Id);
            }
        }

        if (activeById.Count != 1)
        {
            return null;
        }
        var active = activeById.Values.Single();
        var nodeExecutionId = dbContext.NodeExecutions.Local
            .SingleOrDefault(execution => execution.UserTaskId == active.Id)?.Id
            ?? await dbContext.NodeExecutions.AsNoTracking()
                .Where(execution => execution.UserTaskId == active.Id)
                .Select(execution => (long?)execution.Id)
                .SingleOrDefaultAsync(cancellationToken);
        return ToRecord(active, nodeExecutionId);
    }

    public async Task<MultiInstanceExecutionRecord?> GetMultiInstanceAsync(
        long executionId,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        MultiInstanceExecutionEntity? entity;
        if (forUpdate)
        {
            entity = await dbContext.MultiInstanceExecutions
                .FromSqlInterpolated($"SELECT * FROM flowbit.multi_instance_executions WHERE \"Id\" = {executionId} AND \"ActivityKind\" = 'userTask' FOR UPDATE")
                .Include(execution => execution.RolePolicy)
                .SingleOrDefaultAsync(cancellationToken);
        }
        else
        {
            entity = await dbContext.MultiInstanceExecutions.Include(execution => execution.RolePolicy).AsNoTracking()
                .SingleOrDefaultAsync(e => e.Id == executionId && e.ActivityKind == "userTask", cancellationToken);
        }
        return entity is null ? null : ToRecord(entity);
    }

    public async Task<IReadOnlyList<UserTaskRecord>> ListUserTasksAsync(
        long instanceId,
        string? status,
        CancellationToken cancellationToken)
    {
        var query = dbContext.UserTasks.Include(task => task.RolePolicy).AsNoTracking().Where(t => t.InstanceId == instanceId);
        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(t => t.Status == status);
        return (await query.OrderByDescending(t => t.UpdatedAt).ThenByDescending(t => t.Id)
                .ToListAsync(cancellationToken))
            .Select(entity => ToRecord(entity)).ToList();
    }

    public async Task<IReadOnlyList<UserTaskRecord>> ListCurrentUserTasksAsync(
        long instanceId,
        CancellationToken cancellationToken)
    {
        var entities = await dbContext.UserTasks.Include(task => task.RolePolicy).AsNoTracking()
            .Where(task =>
                task.InstanceId == instanceId
                && (task.Status == UserTaskStatuses.Active
                    || task.Status == UserTaskStatuses.Pending))
            .OrderByDescending(task => task.UpdatedAt)
            .ThenByDescending(task => task.Id)
            .ToListAsync(cancellationToken);
        var byId = entities.ToDictionary(task => task.Id);
        foreach (var tracked in dbContext.UserTasks.Local.Where(task =>
                     task.InstanceId == instanceId))
        {
            byId[tracked.Id] = tracked;
        }
        return byId.Values
            .OrderByDescending(task => task.UpdatedAt)
            .ThenByDescending(task => task.Id)
            .Select(task => ToRecord(task))
            .ToList();
    }

    public async Task<PagedResult<UserTaskRecord>> ListUserTasksPageAsync(
        long instanceId,
        string? status,
        InboxVisibilityEvaluationContext visibilityContext,
        bool enforcePersonalAuthorization,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(visibilityContext);
        var user = visibilityContext.User;
        var roles = visibilityContext.Roles;
        var asOf = visibilityContext.AsOf;
        var lowerRoles = roles
            .Where(role => !string.IsNullOrWhiteSpace(role))
            .Select(role => role.Trim().ToLowerInvariant())
            .Distinct()
            .ToArray();
        var where = new StringBuilder("""
             WHERE ut."InstanceId" = @instanceId
            """);
        if (enforcePersonalAuthorization)
        {
            where.Append("""
               AND (
                    ut."Assignee" IS NULL
                    OR lower(ut."Assignee") = lower(@user)
                    OR delegation."Id" IS NOT NULL
               )
               AND (NOT ut."RequiresAssignment" OR ut."Assignee" IS NOT NULL)
               AND (
                    cardinality(ut."Roles") = 0
                    OR EXISTS (
                        SELECT 1 FROM unnest(ut."Roles") AS node_role
                        WHERE lower(node_role) = ANY(@lowerRoles)
                    )
               )
            """);
        }
        var args = new List<(string Name, object Value)>
        {
            ("instanceId", instanceId),
            ("user", user),
            ("delegationAsOf", asOf),
            ("lowerRoles", lowerRoles),
            ("visibilityFixedValues", SerializeFixedVisibilityValues(visibilityContext))
        };
        if (!string.IsNullOrWhiteSpace(status))
        {
            where.Append(" AND ut.\"Status\" = @taskStatus");
            args.Add(("taskStatus", status));
        }

#pragma warning disable EF1002
        var eligibleCte = $"""
            WITH base_candidates AS MATERIALIZED (
                SELECT ut."Id",
                       ut."InstanceId",
                       ut."InboxVisibilityConditionId",
                       CASE
                           WHEN delegation."Id" IS NOT NULL
                                AND (cardinality(ut."Roles") = 0 OR EXISTS (
                                    SELECT 1 FROM unnest(ut."Roles") AS node_role
                                    WHERE lower(node_role) = ANY(@lowerRoles)))
                           THEN delegation."Id"
                       END AS "DelegationId",
                       CASE
                           WHEN delegation."Id" IS NOT NULL
                                AND (cardinality(ut."Roles") = 0 OR EXISTS (
                                    SELECT 1 FROM unnest(ut."Roles") AS node_role
                                    WHERE lower(node_role) = ANY(@lowerRoles)))
                           THEN delegation."Delegator"
                       END AS "ActingFor",
                       w."WorkflowDefinitionId",
                       wd."Name" AS "WorkflowName",
                       ut."NodeId",
                       ut."NodeName"
                FROM flowbit.user_tasks ut
                JOIN flowbit.workflow_instances w ON w."Id" = ut."InstanceId"
                JOIN flowbit.workflow_definitions wd ON wd."Id" = w."WorkflowDefinitionId"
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
            eligible AS MATERIALIZED (
                SELECT candidate."Id",
                       candidate."DelegationId",
                       candidate."ActingFor"
                FROM base_candidates candidate
                WHERE candidate."InboxVisibilityConditionId" IS NULL
                   OR EXISTS (
                        SELECT 1
                        FROM visibility_results visible
                        WHERE visible."InstanceId" = candidate."InstanceId"
                          AND visible."InboxVisibilityConditionId" = candidate."InboxVisibilityConditionId"
                          AND lower(visible."ActingFor") IS NOT DISTINCT FROM lower(candidate."ActingFor")
                   )
            )
            """;
        var ownsTransaction = dbContext.Database.CurrentTransaction is null;
        await using var ownedTransaction = ownsTransaction
            ? await dbContext.Database.BeginTransactionAsync(
                IsolationLevel.RepeatableRead,
                cancellationToken)
            : null;
        var totalCount = await dbContext.Database
            .SqlQueryRaw<long>(
                $"{eligibleCte} SELECT COUNT(*) AS \"Value\" FROM eligible",
                BuildParameters(args))
            .SingleAsync(cancellationToken);
        if (totalCount == 0)
        {
            if (ownedTransaction is not null)
            {
                await ownedTransaction.CommitAsync(cancellationToken);
            }

            return new PagedResult<UserTaskRecord>([], page, pageSize, totalCount);
        }
        var pageArgs = new List<(string Name, object Value)>(args)
        {
            ("take", pageSize),
            ("skip", (page - 1) * pageSize)
        };
        var taskRows = await dbContext.Database
            .SqlQueryRaw<UserTaskPageRow>(
                $"""
                {eligibleCte}
                SELECT ut."Id" AS "Id",
                       ut."InstanceId" AS "InstanceId",
                       ut."TokenId" AS "TokenId",
                       ut."NodeId" AS "NodeId",
                       ut."NodeName" AS "NodeName",
                       ut."NodeExternalId" AS "NodeExternalId",
                       ut."Roles" AS "Roles",
                       ut."RolePolicyId" AS "RolePolicyId",
                       ut."RequiresClaim" AS "RequiresClaim",
                       ut."RequiresAssignment" AS "RequiresAssignment",
                       ut."Status" AS "Status",
                       ut."ClaimedBy" AS "ClaimedBy",
                       ut."MultiInstanceExecutionId" AS "MultiInstanceExecutionId",
                       ut."ItemIndex" AS "ItemIndex",
                       ut."ItemValueJson"::text AS "ItemValueJson",
                       ut."Assignee" AS "Assignee",
                       ut."SelectedFlowId" AS "SelectedFlowId",
                       ut."ResultJson"::text AS "ResultJson",
                       ut."CompletedBy" AS "CompletedBy",
                       ut."CompletedByRoles" AS "CompletedByRoles",
                       ut."CompletedActingFor" AS "CompletedActingFor",
                       ut."CompletionDelegationId" AS "CompletionDelegationId",
                       ut."CreatedAt" AS "CreatedAt",
                       ut."UpdatedAt" AS "UpdatedAt",
                       ut."CompletedAt" AS "CompletedAt",
                       ut."DueAt" AS "DueAt",
                       ut."Priority" AS "Priority",
                       node_execution."Id" AS "NodeExecutionId",
                       eligible."DelegationId" AS "DelegationId",
                       eligible."ActingFor" AS "ActingFor"
                FROM eligible
                JOIN flowbit.user_tasks ut ON ut."Id" = eligible."Id"
                LEFT JOIN flowbit.node_executions node_execution
                       ON node_execution."UserTaskId" = ut."Id"
                ORDER BY ut."UpdatedAt" DESC, ut."Id" DESC
                LIMIT @take OFFSET @skip
                """,
                BuildParameters(pageArgs))
            .ToListAsync(cancellationToken);
#pragma warning restore EF1002

        if (ownedTransaction is not null)
        {
            await ownedTransaction.CommitAsync(cancellationToken);
        }

        var rolePolicies = await GetRolePoliciesAsync(
            taskRows.Where(row => row.RolePolicyId.HasValue).Select(row => row.RolePolicyId!.Value)
                .Distinct().ToArray(), cancellationToken);
        return new PagedResult<UserTaskRecord>(
            taskRows.Select(row => ToUserTaskRecord(row) with
            {
                RolePolicy = row.RolePolicyId is long policyId ? rolePolicies.GetValueOrDefault(policyId) : null
            }).ToList(), page, pageSize, totalCount);
    }

    public async Task<IReadOnlyList<UserTaskRecord>> ListExecutionTasksAsync(long executionId, CancellationToken cancellationToken) =>
        (await dbContext.UserTasks.Include(task => task.RolePolicy).AsNoTracking()
            .Where(t => t.MultiInstanceExecutionId == executionId)
            .OrderBy(t => t.ItemIndex)
            .ToListAsync(cancellationToken)).Select(entity => ToRecord(entity)).ToList();

    public async Task<AssignmentInheritanceSourceRecord?> GetAssignmentInheritanceSourceAsync(
        long instanceId,
        int? nodeId,
        CancellationToken cancellationToken)
    {
        var query = dbContext.UserTasks.AsNoTracking()
            .Where(task => task.InstanceId == instanceId
                           && task.Status == UserTaskStatuses.Completed
                           && task.CompletedAt != null
                           && task.CompletionKind
                               != NodeExecutionCompletionReasons.AdministrativeAction);
        if (nodeId is not null)
        {
            query = query.Where(task => task.NodeId == nodeId.Value);
        }

        return await query
            .OrderByDescending(task => task.CompletedAt)
            .ThenByDescending(task => task.Id)
            .Select(task => new AssignmentInheritanceSourceRecord(
                task.Id,
                task.NodeId,
                task.Assignee,
                task.CompletedBy,
                task.CompletedActingFor))
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<long, UserTaskWorkSummaryRecord>> GetUserTaskWorkSummariesAsync(
        IReadOnlyCollection<long> instanceIds,
        CancellationToken cancellationToken)
    {
        if (instanceIds.Count == 0)
        {
            return new Dictionary<long, UserTaskWorkSummaryRecord>();
        }

        var ids = instanceIds.Distinct().ToList();
        var aggregates = await dbContext.UserTasks.Include(task => task.RolePolicy).AsNoTracking()
            .Where(task => ids.Contains(task.InstanceId)
                           && (task.Status == UserTaskStatuses.Active
                               || task.Status == UserTaskStatuses.Pending))
            .GroupBy(task => task.InstanceId)
            .Select(group => new
            {
                InstanceId = group.Key,
                IsMultiInstance = group.Any(task => task.MultiInstanceExecutionId != null),
                ActiveCount = group.Count(task => task.Status == UserTaskStatuses.Active),
                PendingCount = group.Count(task => task.Status == UserTaskStatuses.Pending),
                ClaimedCount = group.Count(task => task.Status == UserTaskStatuses.Active && task.ClaimedBy != null),
                AssignedCount = group.Count(task => task.Status == UserTaskStatuses.Active && task.Assignee != null),
                NormalTaskCount = group.Count(task => task.MultiInstanceExecutionId == null),
                MultiInstanceTaskCount = group.Count(task => task.MultiInstanceExecutionId != null)
            })
            .ToListAsync(cancellationToken);

        var soleInstanceIds = aggregates
            .Where(summary => summary.ActiveCount == 1)
            .Select(summary => summary.InstanceId)
            .ToList();
        var soleTasks = soleInstanceIds.Count == 0
            ? new Dictionary<long, (long Id, string? ClaimedBy, string? Assignee)>()
            : await dbContext.UserTasks.Include(task => task.RolePolicy).AsNoTracking()
                .Where(task => soleInstanceIds.Contains(task.InstanceId)
                               && task.Status == UserTaskStatuses.Active)
                .Select(task => new { task.Id, task.InstanceId, task.ClaimedBy, task.Assignee })
                .ToDictionaryAsync(
                    task => task.InstanceId,
                    task => new ValueTuple<long, string?, string?>(
                        task.Id,
                        task.ClaimedBy,
                        task.Assignee),
                    cancellationToken);

        return aggregates.ToDictionary(
            summary => summary.InstanceId,
            summary =>
            {
                soleTasks.TryGetValue(summary.InstanceId, out var sole);
                return new UserTaskWorkSummaryRecord(
                    summary.InstanceId,
                    summary.IsMultiInstance,
                    summary.ActiveCount,
                    summary.PendingCount,
                    summary.ClaimedCount,
                    summary.AssignedCount,
                    sole.Item2,
                    sole.Item3,
                    summary.NormalTaskCount,
                    summary.MultiInstanceTaskCount,
                    sole.Item1 == 0 ? null : sole.Item1);
            });
    }

    public async Task<IReadOnlyDictionary<long, MultiInstanceProgressRecord>> GetMultiInstanceProgressAsync(
        IReadOnlyCollection<long> executionIds,
        CancellationToken cancellationToken)
    {
        if (executionIds.Count == 0)
        {
            return new Dictionary<long, MultiInstanceProgressRecord>();
        }

        var ids = executionIds.Distinct().ToList();
        var executions = await dbContext.MultiInstanceExecutions.Include(execution => execution.RolePolicy).AsNoTracking()
            .Where(execution => execution.ActivityKind == "userTask" && ids.Contains(execution.Id))
            .Select(execution => new
            {
                Execution = execution,
                ActiveCount = execution.UserTasks.Count(task => task.Status == UserTaskStatuses.Active),
                PendingCount = execution.UserTasks.Count(task => task.Status == UserTaskStatuses.Pending),
                CancelledCount = execution.UserTasks.Count(task => task.Status == UserTaskStatuses.Cancelled)
            })
            .ToListAsync(cancellationToken);
        var flowCounts = await dbContext.MultiInstanceFlowCounts.AsNoTracking()
            .Where(count => ids.Contains(count.ExecutionId))
            .OrderBy(count => count.FlowId)
            .ToListAsync(cancellationToken);
        var countsByExecution = flowCounts
            .GroupBy(count => count.ExecutionId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyDictionary<int, int>)group.ToDictionary(
                    count => count.FlowId,
                    count => count.CompletedCount));

        return executions.ToDictionary(
            item => item.Execution.Id,
            item => new MultiInstanceProgressRecord(
                ToRecord(item.Execution),
                item.ActiveCount,
                item.PendingCount,
                item.CancelledCount,
                countsByExecution.GetValueOrDefault(item.Execution.Id)
                    ?? new Dictionary<int, int>()));
    }

    public async Task<IReadOnlyDictionary<long, MultiInstanceActorStateRecord>> GetMultiInstanceActorStatesAsync(
        IReadOnlyCollection<long> executionIds,
        string actor,
        CancellationToken cancellationToken)
    {
        if (executionIds.Count == 0)
        {
            return new Dictionary<long, MultiInstanceActorStateRecord>();
        }

        var ids = executionIds.Distinct().ToArray();
        var normalizedActor = actor.ToLowerInvariant();
        var rows = await dbContext.UserTasks.AsNoTracking()
            .Where(task => task.MultiInstanceExecutionId != null
                           && ids.Contains(task.MultiInstanceExecutionId.Value)
                           && ((task.Status == UserTaskStatuses.Completed
                                && task.CompletedBy != null
                                && (task.CompletedActingFor ?? task.CompletedBy).ToLower() == normalizedActor)
                               || (task.Status == UserTaskStatuses.Active
                                   && ((task.Assignee != null && task.Assignee.ToLower() == normalizedActor)
                                       || (task.ClaimedBy != null && task.ClaimedBy.ToLower() == normalizedActor)))))
            .Select(task => new
            {
                ExecutionId = task.MultiInstanceExecutionId!.Value,
                task.Id,
                task.ItemIndex,
                task.Status
            })
            .ToListAsync(cancellationToken);

        return rows
            .GroupBy(row => row.ExecutionId)
            .ToDictionary(
                group => group.Key,
                group => new MultiInstanceActorStateRecord(
                    group.Any(row => row.Status == UserTaskStatuses.Completed),
                    group.Where(row => row.Status == UserTaskStatuses.Active)
                        .OrderBy(row => row.ItemIndex)
                        .Select(row => (long?)row.Id)
                        .FirstOrDefault()));
    }

    public Task<bool> HasCompletedMultiInstanceItemAsync(
        long executionId,
        string completedBy,
        CancellationToken cancellationToken)
    {
        var normalizedUser = completedBy.ToLowerInvariant();
        return dbContext.UserTasks.AsNoTracking().AnyAsync(
            task => task.MultiInstanceExecutionId == executionId
                    && task.Status == UserTaskStatuses.Completed
                    && task.CompletedBy != null
                    && (task.CompletedActingFor ?? task.CompletedBy).ToLower() == normalizedUser,
            cancellationToken);
    }

    public Task<long?> GetClaimedMultiInstanceItemIdAsync(
        long executionId,
        string claimedBy,
        CancellationToken cancellationToken)
    {
        var normalizedUser = claimedBy.ToLowerInvariant();
        return dbContext.UserTasks.AsNoTracking()
            .Where(task => task.MultiInstanceExecutionId == executionId
                           && task.Status == UserTaskStatuses.Active
                           && task.ClaimedBy != null
                           && task.ClaimedBy.ToLower() == normalizedUser)
            .OrderBy(task => task.ItemIndex)
            .Select(task => (long?)task.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public Task<long?> GetOwnedMultiInstanceItemIdAsync(
        long executionId,
        string owner,
        CancellationToken cancellationToken)
    {
        var normalizedUser = owner.ToLowerInvariant();
        return dbContext.UserTasks.AsNoTracking()
            .Where(task => task.MultiInstanceExecutionId == executionId
                           && task.Status == UserTaskStatuses.Active
                           && ((task.Assignee != null && task.Assignee.ToLower() == normalizedUser)
                               || (task.ClaimedBy != null && task.ClaimedBy.ToLower() == normalizedUser)))
            .OrderBy(task => task.ItemIndex)
            .Select(task => (long?)task.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<int, int>> ListMultiInstanceFlowCountsAsync(
        long executionId,
        CancellationToken cancellationToken) =>
        await dbContext.MultiInstanceFlowCounts
            .Where(c => c.ExecutionId == executionId)
            .ToDictionaryAsync(c => c.FlowId, c => c.CompletedCount, cancellationToken);

    public async Task CompleteMultiInstanceItemAsync(
        long taskId,
        int selectedFlowId,
        string completedBy,
        IReadOnlyList<string> completedByRoles,
        Dictionary<string, System.Text.Json.JsonElement> result,
        CancellationToken cancellationToken,
        string? actingFor = null,
        long? delegationId = null,
        string? completionKind = null,
        string? completionReason = null,
        long? administrativeActionBatchId = null,
        IReadOnlyDictionary<string, string[]>? actorClaims = null)
    {
        var task = dbContext.UserTasks.Local.Single(t => t.Id == taskId);
        var execution = dbContext.MultiInstanceExecutions.Local.Single(e => e.Id == task.MultiInstanceExecutionId);
        var token = dbContext.ExecutionTokens.Local.SingleOrDefault(entity => entity.Id == task.TokenId)
            ?? await dbContext.ExecutionTokens.SingleAsync(entity => entity.Id == task.TokenId, cancellationToken);
        var counter = dbContext.MultiInstanceFlowCounts.Local.SingleOrDefault(c =>
                c.ExecutionId == execution.Id && c.FlowId == selectedFlowId)
            ?? await dbContext.MultiInstanceFlowCounts.SingleOrDefaultAsync(c =>
                c.ExecutionId == execution.Id && c.FlowId == selectedFlowId,
                cancellationToken);
        if (counter is null
            && string.Equals(
                completionKind,
                NodeExecutionCompletionReasons.AdministrativeAction,
                StringComparison.Ordinal))
        {
            counter = new MultiInstanceFlowCountEntity
            {
                ExecutionId = execution.Id,
                FlowId = selectedFlowId
            };
            dbContext.MultiInstanceFlowCounts.Add(counter);
        }
        var now = DateTimeOffset.UtcNow;
        task.Status = UserTaskStatuses.Completed;
        task.SelectedFlowId = selectedFlowId;
        task.ResultJson = JsonMapping.ToJsonDocument(result);
        task.CompletedBy = completedBy;
        task.CompletedByRoles = completedByRoles.ToList();
        task.CompletedActingFor = actingFor;
        task.CompletionDelegationId = delegationId;
        task.CompletionKind = completionKind;
        task.CompletionReason = completionReason;
        task.AdministrativeActionBatchId = administrativeActionBatchId;
        task.CompletedAt = now;
        task.UpdatedAt = now;
        execution.CompletedCount++;
        execution.UpdatedAt = now;
        if (counter is not null) counter.CompletedCount++;
        await CompleteUserTaskNodeExecutionAsync(
            task,
            new NodeExecutionCompletionRecord(
                NodeExecutionRecordStatuses.Completed,
                completionKind ?? NodeExecutionCompletionReasons.MultiInstanceItem,
                selectedFlowId,
                null,
                token.GatewayBranchId,
                new NodeExecutionActorRecord(completedBy, completedByRoles)
                {
                    AuditClaims = actorClaims,
                    ActingFor = actingFor,
                    DelegationId = delegationId
                }),
            now,
            cancellationToken);
    }

    public async Task CompleteUserTaskAsync(
        long taskId,
        int selectedFlowId,
        string completedBy,
        IReadOnlyList<string> completedByRoles,
        Dictionary<string, System.Text.Json.JsonElement> result,
        CancellationToken cancellationToken,
        string? actingFor = null,
        long? delegationId = null,
        string? completionKind = null,
        string? completionReason = null,
        long? administrativeActionBatchId = null,
        IReadOnlyDictionary<string, string[]>? actorClaims = null)
    {
        var task = dbContext.UserTasks.Local.SingleOrDefault(entity => entity.Id == taskId)
            ?? await dbContext.UserTasks.SingleAsync(entity => entity.Id == taskId, cancellationToken);
        var token = dbContext.ExecutionTokens.Local.SingleOrDefault(entity => entity.Id == task.TokenId)
            ?? await dbContext.ExecutionTokens.SingleAsync(entity => entity.Id == task.TokenId, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        task.Status = UserTaskStatuses.Completed;
        task.SelectedFlowId = selectedFlowId;
        task.ResultJson = JsonMapping.ToJsonDocument(result);
        task.CompletedBy = completedBy;
        task.CompletedByRoles = completedByRoles.ToList();
        task.CompletedActingFor = actingFor;
        task.CompletionDelegationId = delegationId;
        task.CompletionKind = completionKind;
        task.CompletionReason = completionReason;
        task.AdministrativeActionBatchId = administrativeActionBatchId;
        task.CompletedAt = now;
        task.UpdatedAt = now;
        await CompleteUserTaskNodeExecutionAsync(
            task,
            new NodeExecutionCompletionRecord(
                NodeExecutionRecordStatuses.Completed,
                completionKind ?? NodeExecutionCompletionReasons.UserAction,
                selectedFlowId,
                selectedFlowId,
                token.GatewayBranchId,
                new NodeExecutionActorRecord(completedBy, completedByRoles)
                {
                    AuditClaims = actorClaims,
                    ActingFor = actingFor,
                    DelegationId = delegationId
                }),
            now,
            cancellationToken);
    }

    public async Task CompleteAdministrativeActionBatchItemAsync(
        long batchItemId,
        long batchId,
        long instanceId,
        string positionKind,
        long positionId,
        long tokenId,
        Guid tokenActivationId,
        long workflowDefinitionId,
        int sourceNodeId,
        int flowId,
        int affectedTaskCount,
        JsonElement? result,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken)
    {
        var item = await dbContext.AdministrativeActionBatchItems
            .FromSqlInterpolated($"""
                SELECT *
                FROM flowbit.administrative_action_batch_items
                WHERE "Id" = {batchItemId}
                FOR UPDATE
                """)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new WorkflowConflictException(
                "The administrative action batch item no longer exists.");
        if (item.Status != AdministrativeActionBatchItemStatuses.Queued)
        {
            throw new WorkflowConflictException(
                "The administrative action batch item is no longer queued for execution.");
        }
        var storedPositionId = item.PositionKind
            == AdministrativeActionPositionKinds.UserTask
                ? item.UserTaskId
                : item.MultiInstanceExecutionId;
        if (item.InstanceId != instanceId
            || item.BatchId != batchId
            || item.PositionKind != positionKind
            || storedPositionId != positionId
            || item.TokenId != tokenId
            || item.TokenActivationId != tokenActivationId
            || item.WorkflowDefinitionId != workflowDefinitionId
            || item.SourceNodeId != sourceNodeId
            || item.FlowId != flowId
            || item.AffectedTaskCount != affectedTaskCount)
        {
            throw new WorkflowConflictException(
                "The administrative action does not match the batch item's frozen position, token activation, workflow, flow, and affected-task count.");
        }

        item.Status = AdministrativeActionBatchItemStatuses.Succeeded;
        item.ResultJson = result is null
            ? null
            : JsonMapping.ToJsonDocument(result.Value);
        item.ErrorCode = null;
        item.ErrorDescription = null;
        item.UpdatedAt = completedAt;
        item.StartedAt ??= completedAt;
        item.CompletedAt = completedAt;
    }

    public async Task ActivateNextMultiInstanceItemAsync(
        long executionId,
        NodeExecutionActorRecord actor,
        CancellationToken cancellationToken)
    {
        var task = await dbContext.UserTasks
            .Where(t => t.MultiInstanceExecutionId == executionId && t.Status == UserTaskStatuses.Pending)
            .OrderBy(t => t.ItemIndex)
            .FirstOrDefaultAsync(cancellationToken);
        if (task is not null)
        {
            var now = DateTimeOffset.UtcNow;
            task.Status = UserTaskStatuses.Active;
            task.UpdatedAt = now;
            var nodeExecution = dbContext.NodeExecutions.Local
                .SingleOrDefault(entity => entity.UserTaskId == task.Id)
                ?? await dbContext.NodeExecutions.SingleAsync(
                    entity => entity.UserTaskId == task.Id,
                    cancellationToken);
            if (nodeExecution.Status != NodeExecutionStatuses.Pending)
            {
                throw new InvalidOperationException(
                    $"Node execution #{nodeExecution.Id} for user task #{task.Id} is not pending.");
            }
            nodeExecution.Status = NodeExecutionStatuses.Active;
            nodeExecution.StartedAt = now;
            nodeExecution.UpdatedAt = now;
            nodeExecution.TriggeredBy = actor.User;
            nodeExecution.TriggeredByRolesJson = JsonMapping.ToJsonDocument(actor.Roles);
            nodeExecution.TriggeredByClaimsJson = JsonMapping.ToJsonDocument(actor.AuditClaims);
            nodeExecution.TriggeredActingFor = actor.ActingFor;
            nodeExecution.TriggeredDelegationId = actor.DelegationId;
        }
    }

    public async Task CloseMultiInstanceAsync(
        long executionId,
        int winningFlowId,
        string completionReason,
        NodeExecutionActorRecord actor,
        CancellationToken cancellationToken,
        string? cancelledTaskCompletionKind = null,
        string? administrativeReason = null,
        long? administrativeActionBatchId = null)
    {
        var execution = dbContext.MultiInstanceExecutions.Local.Single(e => e.Id == executionId);
        var now = DateTimeOffset.UtcNow;
        var ownsTransaction = dbContext.Database.CurrentTransaction is null;
        await using var ownedTransaction = ownsTransaction
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        try
        {
            // The winning item can already be completed in the change tracker
            // while its database row is still active. Excluding locally closed
            // rows preserves that completion without flushing the whole fan-out.
            var locallyClosedTaskIds = dbContext.UserTasks.Local
                .Where(task =>
                    task.Id > 0
                    && task.MultiInstanceExecutionId == executionId
                    && task.Status is not (UserTaskStatuses.Active or UserTaskStatuses.Pending))
                .Select(task => task.Id)
                .Distinct()
                .ToArray();
            var nodeCompletionReason = ToNodeExecutionCompletionReason(completionReason);
            var cancelledTaskIds = await CancelMultiInstanceTasksSetBasedAsync(
                executionId,
                tokenIds: [],
                locallyClosedTaskIds,
                nodeCompletionReason,
                actor,
                now,
                cancellationToken,
                cancelledTaskCompletionKind,
                administrativeReason,
                administrativeActionBatchId);
            AcceptBulkCancelledMultiInstanceTasks(
                cancelledTaskIds,
                nodeCompletionReason,
                actor,
                now,
                cancelledTaskCompletionKind,
                administrativeReason,
                administrativeActionBatchId);

            execution.CancelledCount += cancelledTaskIds.Count;
            execution.WinningFlowId = winningFlowId;
            execution.CompletionReason = completionReason;
            execution.Status = completionReason == "interrupt"
                ? MultiInstanceExecutionStatuses.Interrupted
                : MultiInstanceExecutionStatuses.Completed;
            execution.CompletedAt = now;
            execution.UpdatedAt = now;
            if (ownedTransaction is not null)
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                await ownedTransaction.CommitAsync(cancellationToken);
            }
        }
        catch
        {
            if (ownedTransaction is not null)
            {
                await ownedTransaction.RollbackAsync(cancellationToken);
                dbContext.ChangeTracker.Clear();
            }
            throw;
        }
    }

    private async Task<IReadOnlyList<long>> CancelMultiInstanceTasksSetBasedAsync(
        long? executionId,
        IReadOnlyCollection<long> tokenIds,
        IReadOnlyCollection<long> excludedTaskIds,
        string nodeExecutionCompletionReason,
        NodeExecutionActorRecord actor,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        string? completionKind = null,
        string? administrativeReason = null,
        long? administrativeActionBatchId = null)
    {
        var transaction = (NpgsqlTransaction)(dbContext.Database.CurrentTransaction
            ?? throw new InvalidOperationException(
                "Multi-instance cancellation requires a database transaction."))
            .GetDbTransaction();
        var connection = transaction.Connection
            ?? throw new InvalidOperationException(
                "The multi-instance transaction has no PostgreSQL connection.");
        await using var command = new NpgsqlCommand(
            """
            WITH remaining AS MATERIALIZED
            (
                SELECT task."Id"
                FROM flowbit.user_tasks AS task
                WHERE task."MultiInstanceExecutionId" IS NOT NULL
                  AND task."Status" IN ('active', 'pending')
                  AND
                  (
                      (@execution_id > 0
                       AND task."MultiInstanceExecutionId" = @execution_id)
                      OR
                      (@execution_id = 0
                       AND task."TokenId" = ANY(@token_ids))
                  )
                  AND NOT (task."Id" = ANY(@excluded_task_ids))
                ORDER BY task."Id"
                FOR UPDATE
            ),
            cancelled_tasks AS
            (
                UPDATE flowbit.user_tasks AS task
                SET "Status" = 'cancelled',
                    "SelectedFlowId" = NULL,
                    "ResultJson" = NULL,
                    "CompletedBy" = NULL,
                    "CompletedByRoles" = NULL,
                    "CompletionKind" = @task_completion_kind,
                    "CompletionReason" = @administrative_reason,
                    "AdministrativeActionBatchId" = @administrative_batch_id,
                    "CompletedAt" = @now,
                    "UpdatedAt" = @now
                FROM remaining
                WHERE task."Id" = remaining."Id"
                RETURNING task."Id"
            ),
            cancelled_executions AS
            (
                UPDATE flowbit.node_executions AS node_execution
                SET "Status" = 'cancelled',
                    "CompletionReason" = @completion_reason,
                    "SelectedFlowId" = NULL,
                    "ExitedViaFlowId" = NULL,
                    "ExitGatewayBranchId" = node_execution."EntryGatewayBranchId",
                    "CompletedBy" = @completed_by,
                    "CompletedByRolesJson" = @completed_by_roles,
                    "CompletedByClaimsJson" = @completed_by_claims,
                    "CompletedActingFor" = @completed_acting_for,
                    "CompletedDelegationId" = @completed_delegation_id,
                    "ErrorCode" = NULL,
                    "ErrorDescription" = NULL,
                    "CompletedAt" = @now,
                    "UpdatedAt" = @now
                FROM cancelled_tasks
                WHERE node_execution."UserTaskId" = cancelled_tasks."Id"
                  AND node_execution."Status" IN ('active', 'pending')
                RETURNING node_execution."Id"
            )
            SELECT
                COALESCE(
                    (SELECT array_agg("Id" ORDER BY "Id") FROM cancelled_tasks),
                    ARRAY[]::bigint[]),
                (SELECT count(*) FROM cancelled_executions)
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("execution_id", executionId ?? 0L);
        command.Parameters.AddWithValue("token_ids", tokenIds.Distinct().ToArray());
        command.Parameters.AddWithValue(
            "excluded_task_ids",
            excludedTaskIds.Distinct().ToArray());
        command.Parameters.AddWithValue(
            "completion_reason",
            nodeExecutionCompletionReason);
        command.Parameters.Add(new NpgsqlParameter("completed_by", NpgsqlDbType.Text)
        {
            Value = (object?)actor.User ?? DBNull.Value
        });
        command.Parameters.Add(new NpgsqlParameter(
            "completed_by_roles",
            NpgsqlDbType.Jsonb)
        {
            Value = JsonSerializer.Serialize(actor.Roles)
        });
        command.Parameters.Add(new NpgsqlParameter("completed_by_claims", NpgsqlDbType.Jsonb)
        {
            Value = actor.AuditClaims is null ? DBNull.Value : JsonSerializer.Serialize(actor.AuditClaims)
        });
        command.Parameters.Add(new NpgsqlParameter(
            "completed_acting_for",
            NpgsqlDbType.Text)
        {
            Value = (object?)actor.ActingFor ?? DBNull.Value
        });
        command.Parameters.Add(new NpgsqlParameter(
            "completed_delegation_id",
            NpgsqlDbType.Bigint)
        {
            Value = (object?)actor.DelegationId ?? DBNull.Value
        });
        command.Parameters.Add(new NpgsqlParameter(
            "task_completion_kind",
            NpgsqlDbType.Text)
        {
            Value = (object?)completionKind ?? DBNull.Value
        });
        command.Parameters.Add(new NpgsqlParameter(
            "administrative_reason",
            NpgsqlDbType.Text)
        {
            Value = (object?)administrativeReason ?? DBNull.Value
        });
        command.Parameters.Add(new NpgsqlParameter(
            "administrative_batch_id",
            NpgsqlDbType.Bigint)
        {
            Value = (object?)administrativeActionBatchId ?? DBNull.Value
        });
        command.Parameters.AddWithValue("now", now);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return [];
        }
        return reader.GetFieldValue<long[]>(0);
    }

    private void AcceptBulkCancelledMultiInstanceTasks(
        IReadOnlyCollection<long> taskIds,
        string completionReason,
        NodeExecutionActorRecord actor,
        DateTimeOffset now,
        string? completionKind = null,
        string? administrativeReason = null,
        long? administrativeActionBatchId = null)
    {
        if (taskIds.Count == 0)
        {
            return;
        }

        var ids = taskIds.ToHashSet();
        foreach (var task in dbContext.UserTasks.Local
                     .Where(task => ids.Contains(task.Id))
                     .ToArray())
        {
            CompleteTask(task, true, now);
            task.CompletionKind = completionKind;
            task.CompletionReason = administrativeReason;
            task.AdministrativeActionBatchId = administrativeActionBatchId;
            var entry = dbContext.Entry(task);
            entry.OriginalValues.SetValues(entry.CurrentValues);
            entry.State = EntityState.Unchanged;
        }

        var completion = new NodeExecutionCompletionRecord(
            NodeExecutionRecordStatuses.Cancelled,
            completionReason,
            null,
            null,
            null,
            actor);
        foreach (var nodeExecution in dbContext.NodeExecutions.Local.Where(
                         execution =>
                             execution.UserTaskId is long userTaskId
                             && ids.Contains(userTaskId))
                     .ToArray())
        {
            CompleteNodeExecution(nodeExecution, completion, now);
            var entry = dbContext.Entry(nodeExecution);
            entry.OriginalValues.SetValues(entry.CurrentValues);
            entry.State = EntityState.Unchanged;
        }
    }

    private static string ToNodeExecutionCompletionReason(string completionReason) =>
        completionReason switch
        {
            "condition" or "all" => NodeExecutionCompletionReasons.MultiInstanceCompleted,
            "interrupt" => NodeExecutionCompletionReasons.MultiInstanceInterrupt,
            "instanceCancel" => NodeExecutionCompletionReasons.InstanceCancelled,
            NodeExecutionCompletionReasons.InstanceCancelled => NodeExecutionCompletionReasons.InstanceCancelled,
            NodeExecutionCompletionReasons.GatewayScopeCancelled =>
                NodeExecutionCompletionReasons.GatewayScopeCancelled,
            NodeExecutionCompletionReasons.TerminateEnd => NodeExecutionCompletionReasons.TerminateEnd,
            NodeExecutionCompletionReasons.ErrorEnd => NodeExecutionCompletionReasons.ErrorEnd,
            _ => throw new InvalidOperationException(
                $"Unknown multi-instance completion reason '{completionReason}'.")
        };

    public async Task<DateTimeOffset> UpdateUserTaskClaimAsync(long taskId, string? claimedBy, CancellationToken cancellationToken)
    {
        var task = dbContext.UserTasks.Local.SingleOrDefault(t => t.Id == taskId)
            ?? await dbContext.UserTasks.SingleAsync(t => t.Id == taskId, cancellationToken);
        var clockValue = DateTimeOffset.UtcNow;
        var now = new DateTimeOffset(clockValue.Ticks - clockValue.Ticks % 10, clockValue.Offset);
        task.ClaimedBy = claimedBy;
        task.UpdatedAt = now;
        await TouchUserTaskNodeExecutionAsync(task.Id, now, cancellationToken);
        return now;
    }

    public async Task<DateTimeOffset> UpdateUserTaskAssignmentAsync(
        long taskId,
        string? assignee,
        bool requiresClaim,
        CancellationToken cancellationToken)
    {
        var task = dbContext.UserTasks.Local.SingleOrDefault(entity => entity.Id == taskId)
            ?? await dbContext.UserTasks.SingleAsync(entity => entity.Id == taskId, cancellationToken);
        var clockValue = DateTimeOffset.UtcNow;
        var now = new DateTimeOffset(clockValue.Ticks - clockValue.Ticks % 10, clockValue.Offset);
        task.Assignee = assignee;
        task.ClaimedBy = null;
        task.RequiresClaim = requiresClaim;
        task.UpdatedAt = now;
        await TouchUserTaskNodeExecutionAsync(task.Id, now, cancellationToken);
        return now;
    }

    public async Task<DateTimeOffset> TouchInstanceAsync(long id, CancellationToken cancellationToken)
    {
        var instance = dbContext.WorkflowInstances.Local.SingleOrDefault(i => i.Id == id)
            ?? await dbContext.WorkflowInstances.SingleAsync(i => i.Id == id, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        instance.UpdatedAt = now;
        return now;
    }

    public async Task<IReadOnlyList<WorkflowInstanceVersionChangeRecord>> ListVersionChangesAsync(
        long instanceId,
        CancellationToken cancellationToken)
    {
        var entities = await dbContext.WorkflowInstanceVersionChanges.AsNoTracking()
            .Where(change => change.InstanceId == instanceId)
            .OrderBy(change => change.ChangedAt)
            .ThenBy(change => change.Id)
            .ToListAsync(cancellationToken);
        return entities.Select(ToRecord).ToList();
    }

    public Task<WorkflowInstanceVersionChangeRecord> ChangeInstanceWorkflowVersionAsync(
        long instanceId,
        long expectedSourceWorkflowDefinitionId,
        DateTimeOffset expectedUpdatedAt,
        long targetWorkflowDefinitionId,
        WorkflowModel targetDefinition,
        NodeExecutionActorRecord actor,
        string reason,
        CancellationToken cancellationToken) =>
        ChangeInstanceWorkflowVersionCoreAsync(
            instanceId,
            expectedSourceWorkflowDefinitionId,
            expectedUpdatedAt,
            targetWorkflowDefinitionId,
            targetDefinition,
            actor,
            reason,
            batchId: null,
            batchItemId: null,
            cancellationToken);

    public Task<WorkflowInstanceVersionChangeRecord> ChangeInstanceWorkflowVersionForBatchAsync(
        long instanceId,
        long expectedSourceWorkflowDefinitionId,
        DateTimeOffset expectedUpdatedAt,
        long targetWorkflowDefinitionId,
        WorkflowModel targetDefinition,
        NodeExecutionActorRecord actor,
        string reason,
        long batchId,
        long batchItemId,
        CancellationToken cancellationToken)
    {
        if (batchId <= 0 || batchItemId <= 0)
        {
            throw new WorkflowDomainException(
                "BatchId and BatchItemId must be greater than zero.");
        }

        return ChangeInstanceWorkflowVersionCoreAsync(
            instanceId,
            expectedSourceWorkflowDefinitionId,
            expectedUpdatedAt,
            targetWorkflowDefinitionId,
            targetDefinition,
            actor,
            reason,
            batchId,
            batchItemId,
            cancellationToken);
    }

    private async Task<WorkflowInstanceVersionChangeRecord> ChangeInstanceWorkflowVersionCoreAsync(
        long instanceId,
        long expectedSourceWorkflowDefinitionId,
        DateTimeOffset expectedUpdatedAt,
        long targetWorkflowDefinitionId,
        WorkflowModel targetDefinition,
        NodeExecutionActorRecord actor,
        string reason,
        long? batchId,
        long? batchItemId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(targetDefinition);
        ArgumentNullException.ThrowIfNull(actor);

        reason = reason?.Trim() ?? string.Empty;
        if (reason.Length == 0 || reason.EnumerateRunes().Count() > 1000)
        {
            throw new WorkflowDomainException(
                "A workflow version-change reason between 1 and 1,000 Unicode characters is required.");
        }

        var instance = dbContext.WorkflowInstances.Local.SingleOrDefault(entity => entity.Id == instanceId)
            ?? await dbContext.WorkflowInstances
                .FromSqlInterpolated(
                    $"SELECT * FROM flowbit.workflow_instances WHERE \"Id\" = {instanceId} FOR UPDATE")
                .SingleOrDefaultAsync(cancellationToken)
            ?? throw new WorkflowConflictException("The workflow instance no longer exists.");

        if (targetWorkflowDefinitionId == instance.WorkflowDefinitionId)
        {
            throw new WorkflowDomainException("The target workflow version is already assigned to the instance.");
        }
        if (instance.Status != WorkflowInstanceStatuses.Running)
        {
            throw new WorkflowConflictException("Only a running workflow instance can change version.");
        }
        if (instance.WorkflowDefinitionId != expectedSourceWorkflowDefinitionId
            || instance.UpdatedAt != expectedUpdatedAt)
        {
            throw new WorkflowConflictException(
                "The workflow instance changed after the version preview; refresh and try again.");
        }

        WorkflowInstanceVersionChangeBatchItemEntity? batchItem = null;
        if (batchItemId is long concreteBatchItemId
            && batchId is long concreteBatchId)
        {
            batchItem = dbContext.Set<WorkflowInstanceVersionChangeBatchItemEntity>()
                    .Local.SingleOrDefault(item => item.Id == concreteBatchItemId)
                ?? await dbContext.Set<WorkflowInstanceVersionChangeBatchItemEntity>()
                    .FromSqlInterpolated(
                        $"SELECT * FROM flowbit.workflow_instance_version_change_batch_items WHERE \"Id\" = {concreteBatchItemId} FOR UPDATE")
                    .SingleOrDefaultAsync(cancellationToken)
                ?? throw new WorkflowConflictException(
                    "The instance version-change batch item no longer exists.");
            var batch = await dbContext.Set<WorkflowInstanceVersionChangeBatchEntity>()
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    entity => entity.Id == concreteBatchId,
                    cancellationToken)
                ?? throw new WorkflowConflictException(
                    "The instance version-change batch no longer exists.");
            if (batchItem.BatchId != concreteBatchId
                || batchItem.InstanceId != instanceId
                || batchItem.CapturedSourceWorkflowDefinitionId
                    != expectedSourceWorkflowDefinitionId
                || batchItem.CapturedInstanceUpdatedAt != expectedUpdatedAt
                || batch.SourceWorkflowDefinitionId
                    != expectedSourceWorkflowDefinitionId
                || batch.TargetWorkflowDefinitionId != targetWorkflowDefinitionId)
            {
                throw new WorkflowConflictException(
                    "The batch item does not match the frozen version-change request.");
            }
            if (batchItem.Status != InstanceVersionChangeBatchItemStatuses.Queued)
            {
                throw new WorkflowConflictException(
                    $"Only a queued version-change batch item can execute; item #{batchItem.Id} is '{batchItem.Status}'.");
            }
            if (batch.Status is not (
                    InstanceVersionChangeBatchStatuses.Running
                    or InstanceVersionChangeBatchStatuses.Cancelled))
            {
                throw new WorkflowConflictException(
                    $"Version-change batch #{batch.Id} is not executable while '{batch.Status}'.");
            }
            if (batch.Status == InstanceVersionChangeBatchStatuses.Cancelled
                && batchItem.StartedAt is null)
            {
                throw new WorkflowConflictException(
                    "The unstarted version-change batch item was cancelled.");
            }
        }

        var target = await dbContext.WorkflowDefinitions
            .SingleOrDefaultAsync(
                definition => definition.Id == targetWorkflowDefinitionId,
                cancellationToken);
        if (target is null || !target.IsPublished)
        {
            throw new WorkflowConflictException("The target workflow version is no longer published.");
        }
        if (!string.Equals(target.WorkflowKey, instance.WorkflowKey, StringComparison.Ordinal))
        {
            throw new WorkflowDomainException(
                "The target workflow version must belong to the instance workflow family.");
        }

        var targetNodes = targetDefinition.FlowNodes.ToDictionary(node => node.Id);
        FlowNodeModel RequireTargetNode(int nodeId)
        {
            if (targetNodes.TryGetValue(nodeId, out var node))
            {
                return node;
            }
            throw new WorkflowConflictException(
                $"Active runtime state references node {nodeId}, which is absent from the target version.");
        }

        var activeTokens = await dbContext.ExecutionTokens
            .Where(token => token.InstanceId == instanceId && token.Status == ExecutionTokenStatuses.Active)
            .OrderBy(token => token.Id)
            .ToListAsync(cancellationToken);
        foreach (var token in activeTokens)
        {
            var node = RequireTargetNode(token.NodeId);
            token.NodeName = node.Name;
            token.NodeExternalId = node.ExternalId;
            token.NodeType = node.Type;
        }

        var openTasks = await dbContext.UserTasks
            .Where(task =>
                task.InstanceId == instanceId
                && (task.Status == UserTaskStatuses.Active
                    || task.Status == UserTaskStatuses.Pending))
            .OrderBy(task => task.Id)
            .ToListAsync(cancellationToken);
        foreach (var task in openTasks)
        {
            var node = RequireTargetNode(task.NodeId);
            task.NodeName = node.Name;
            task.NodeExternalId = node.ExternalId;
        }

        var openNodeExecutions = await dbContext.NodeExecutions
            .Where(execution =>
                execution.InstanceId == instanceId
                && (execution.Status == NodeExecutionStatuses.Active
                    || execution.Status == NodeExecutionStatuses.Pending))
            .OrderBy(execution => execution.Id)
            .ToListAsync(cancellationToken);
        foreach (var execution in openNodeExecutions)
        {
            var node = RequireTargetNode(execution.NodeId);
            execution.WorkflowDefinitionId = targetWorkflowDefinitionId;
            execution.NodeName = node.Name;
            execution.NodeExternalId = node.ExternalId;
            execution.NodeType = node.Type;
            if (!BpmnFlowNodeTypes.IsUserTask(node.Type))
                execution.NodeRolesJson = JsonMapping.ToJsonDocument(node.Roles);
        }

        var openJobs = await dbContext.WorkflowJobs
            .Where(job =>
                job.InstanceId == instanceId
                && (job.Status == WorkflowJobStatuses.Queued
                    || job.Status == WorkflowJobStatuses.Running
                    || job.Status == WorkflowJobStatuses.ResultReady
                    || job.Status == WorkflowJobStatuses.Retry
                    || job.Status == WorkflowJobStatuses.Incident))
            .OrderBy(job => job.Id)
            .ToListAsync(cancellationToken);
        foreach (var job in openJobs)
        {
            var node = RequireTargetNode(job.NodeId);
            job.WorkflowDefinitionId = targetWorkflowDefinitionId;
            job.NodeName = node.Name;
            job.NodeType = node.Type;
        }

        var openIncidents = await dbContext.WorkflowIncidents
            .Where(incident =>
                incident.InstanceId == instanceId
                && incident.Status == WorkflowIncidentStatuses.Open)
            .OrderBy(incident => incident.Id)
            .ToListAsync(cancellationToken);
        foreach (var incident in openIncidents)
        {
            var node = RequireTargetNode(incident.NodeId);
            incident.WorkflowDefinitionId = targetWorkflowDefinitionId;
            incident.NodeName = node.Name;
        }

        var openTimers = await dbContext.TimerSubscriptions
            .Where(subscription =>
                subscription.InstanceId == instanceId
                && (subscription.Status == TimerSubscriptionStatuses.Active
                    || subscription.Status == TimerSubscriptionStatuses.Paused))
            .OrderBy(subscription => subscription.Id)
            .ToListAsync(cancellationToken);
        foreach (var timer in openTimers)
        {
            var node = RequireTargetNode(timer.TimerNodeId);
            timer.WorkflowDefinitionId = targetWorkflowDefinitionId;
            timer.TimerNodeName = node.Name;
        }

        var openConditionalBoundaries = await dbContext.ConditionalBoundarySubscriptions
            .Where(subscription =>
                subscription.InstanceId == instanceId
                && (subscription.Status == ConditionalBoundarySubscriptionStatuses.Active
                    || subscription.Jobs.Any(job =>
                        job.Status == WorkflowJobStatuses.Queued
                        || job.Status == WorkflowJobStatuses.Running
                        || job.Status == WorkflowJobStatuses.ResultReady
                        || job.Status == WorkflowJobStatuses.Retry
                        || job.Status == WorkflowJobStatuses.Incident)))
            .OrderBy(subscription => subscription.Id)
            .ToListAsync(cancellationToken);
        foreach (var subscription in openConditionalBoundaries)
        {
            var node = RequireTargetNode(subscription.BoundaryNodeId);
            subscription.WorkflowDefinitionId = targetWorkflowDefinitionId;
            subscription.BoundaryNodeName = node.Name;
        }

        // A pending signal delivery names its subscription by id and reads the node
        // from the instance's current definition, so it needs no change here.
        var openSignalSubscriptions = await dbContext.SignalSubscriptions
            .Where(subscription =>
                subscription.InstanceId == instanceId
                && subscription.Status == SignalSubscriptionStatuses.Active)
            .OrderBy(subscription => subscription.Id)
            .ToListAsync(cancellationToken);
        foreach (var subscription in openSignalSubscriptions)
        {
            var node = RequireTargetNode(subscription.SignalNodeId);
            subscription.WorkflowDefinitionId = targetWorkflowDefinitionId;
            subscription.SignalNodeName = node.Name;
        }

        var clockValue = DateTimeOffset.UtcNow;
        var now = new DateTimeOffset(
            clockValue.Ticks - clockValue.Ticks % 10,
            clockValue.Offset);
        var normalizedRoles = actor.Roles
            .Where(role => !string.IsNullOrWhiteSpace(role))
            .Select(role => role.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(role => role, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var audit = new WorkflowInstanceVersionChangeEntity
        {
            InstanceId = instanceId,
            SourceWorkflowDefinitionId = instance.WorkflowDefinitionId,
            TargetWorkflowDefinitionId = targetWorkflowDefinitionId,
            BatchId = batchId,
            BatchItemId = batchItemId,
            ChangedBy = string.IsNullOrWhiteSpace(actor.User) ? null : actor.User!.Trim(),
            ChangedByRolesJson = JsonMapping.ToJsonDocument((IReadOnlyList<string>)normalizedRoles),
            Reason = reason,
            ChangedAt = now
        };
        dbContext.WorkflowInstanceVersionChanges.Add(audit);
        instance.WorkflowDefinitionId = targetWorkflowDefinitionId;
        instance.UpdatedAt = now;

        if (batchItem is not null)
        {
            batchItem.Status = InstanceVersionChangeBatchItemStatuses.Succeeded;
            batchItem.ErrorCode = null;
            batchItem.ErrorDescription = null;
            batchItem.UpdatedAt = now;
            batchItem.CompletedAt = now;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        if (batchItem is not null)
        {
            batchItem.ResultJson = JsonSerializer.SerializeToDocument(
                new
                {
                    versionChangeAuditId = audit.Id,
                    sourceWorkflowId = audit.SourceWorkflowDefinitionId,
                    targetWorkflowId = audit.TargetWorkflowDefinitionId,
                    changedAt = audit.ChangedAt
                },
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        return ToRecord(audit);
    }

    public Task AddVariableAsync(
        long instanceId,
        string variableName,
        int? sourceActionId,
        string? setBy,
        System.Text.Json.JsonElement value,
        CancellationToken cancellationToken,
        long? nodeExecutionId = null,
        string? actingFor = null,
        long? delegationId = null,
        long? instanceVariableUpdateAuditId = null)
    {
        variableMutationTracker?.Record(instanceId, variableName);
        dbContext.InstanceVariables.Add(new InstanceVariableEntity
        {
            InstanceId = instanceId,
            NodeExecutionId = nodeExecutionId,
            InstanceVariableUpdateAuditId = instanceVariableUpdateAuditId,
            VariableName = variableName,
            SourceActionId = sourceActionId,
            SetBy = setBy,
            ActingFor = actingFor,
            DelegationId = delegationId,
            ValueJson = JsonMapping.ToJsonDocument(value),
            SetAt = DateTimeOffset.UtcNow
        });
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<InstanceVariableRecord>> ListVariablesAsync(
        long instanceId,
        CancellationToken cancellationToken)
    {
        var entities = await dbContext.InstanceVariables.AsNoTracking()
            .Where(v => v.InstanceId == instanceId)
            .OrderBy(v => v.Id)
            .ToListAsync(cancellationToken);
        return entities.Select(ToRecord).ToList();
    }

    public async Task AddHistoryAsync(
        long instanceId,
        int? actionId,
        int fromStepId,
        int toStepId,
        string? performedBy,
        Dictionary<string, System.Text.Json.JsonElement>? payload,
        string? note,
        CancellationToken cancellationToken,
        string? actingFor = null,
        long? delegationId = null,
        IReadOnlyDictionary<string, string[]>? actorClaims = null)
    {
        var workflowDefinitionId = await GetCurrentWorkflowDefinitionIdAsync(instanceId, cancellationToken);
        dbContext.InstanceHistory.Add(new InstanceHistoryEntity
        {
            InstanceId = instanceId,
            WorkflowDefinitionId = workflowDefinitionId,
            ActionId = actionId,
            FromStepId = fromStepId,
            ToStepId = toStepId,
            PerformedBy = performedBy,
            ActorClaimsJson = JsonMapping.ToJsonDocument(actorClaims),
            ActingFor = actingFor,
            DelegationId = delegationId,
            Payload = JsonMapping.ToJsonDocument(payload),
            Note = note,
            PerformedAt = DateTimeOffset.UtcNow
        });
    }

    public async Task AddMultiInstanceHistoryAsync(
        long instanceId,
        long tokenId,
        long? userTaskId,
        long executionId,
        int? itemIndex,
        int actionId,
        int fromStepId,
        int toStepId,
        string? performedBy,
        Dictionary<string, System.Text.Json.JsonElement>? payload,
        string note,
        CancellationToken cancellationToken,
        string? actingFor = null,
        long? delegationId = null,
        string? reason = null,
        long? administrativeActionBatchId = null,
        IReadOnlyList<SharedVariableWriteCorrelationDto>? sharedVariableWrites = null,
        IReadOnlyDictionary<string, string[]>? actorClaims = null)
    {
        var workflowDefinitionId = await GetCurrentWorkflowDefinitionIdAsync(instanceId, cancellationToken);
        dbContext.InstanceHistory.Add(new InstanceHistoryEntity
        {
            InstanceId = instanceId,
            WorkflowDefinitionId = workflowDefinitionId,
            TokenId = tokenId,
            UserTaskId = userTaskId,
            MultiInstanceExecutionId = executionId,
            ItemIndex = itemIndex,
            ActionId = actionId,
            FromStepId = fromStepId,
            ToStepId = toStepId,
            PerformedBy = performedBy,
            ActorClaimsJson = JsonMapping.ToJsonDocument(actorClaims),
            ActingFor = actingFor,
            DelegationId = delegationId,
            Payload = JsonMapping.ToJsonDocument(payload),
            SharedVariableWritesJson = JsonMapping.ToJsonDocument(sharedVariableWrites),
            Note = note,
            Reason = reason,
            AdministrativeActionBatchId = administrativeActionBatchId,
            PerformedAt = DateTimeOffset.UtcNow
        });
    }

    public async Task AddTokenHistoryAsync(
        long instanceId,
        long tokenId,
        int? actionId,
        int fromStepId,
        int toStepId,
        string? performedBy,
        Dictionary<string, JsonElement>? payload,
        string? note,
        CancellationToken cancellationToken,
        string? actingFor = null,
        long? delegationId = null,
        string? reason = null,
        long? administrativeActionBatchId = null,
        IReadOnlyDictionary<string, string[]>? actorClaims = null)
    {
        var workflowDefinitionId = await GetCurrentWorkflowDefinitionIdAsync(instanceId, cancellationToken);
        dbContext.InstanceHistory.Add(new InstanceHistoryEntity
        {
            InstanceId = instanceId,
            WorkflowDefinitionId = workflowDefinitionId,
            TokenId = tokenId,
            ActionId = actionId,
            FromStepId = fromStepId,
            ToStepId = toStepId,
            PerformedBy = performedBy,
            ActorClaimsJson = JsonMapping.ToJsonDocument(actorClaims),
            ActingFor = actingFor,
            DelegationId = delegationId,
            Payload = JsonMapping.ToJsonDocument(payload),
            Note = note,
            Reason = reason,
            AdministrativeActionBatchId = administrativeActionBatchId,
            PerformedAt = DateTimeOffset.UtcNow
        });
    }

    public async Task AddUserTaskActionHistoryAsync(
        long instanceId,
        long tokenId,
        long userTaskId,
        int actionId,
        int fromStepId,
        int toStepId,
        string performedBy,
        Dictionary<string, System.Text.Json.JsonElement> payload,
        CancellationToken cancellationToken,
        string? actingFor = null,
        long? delegationId = null,
        string? note = null,
        string? reason = null,
        long? administrativeActionBatchId = null,
        IReadOnlyList<SharedVariableWriteCorrelationDto>? sharedVariableWrites = null,
        IReadOnlyDictionary<string, string[]>? actorClaims = null)
    {
        var workflowDefinitionId = await GetCurrentWorkflowDefinitionIdAsync(instanceId, cancellationToken);
        dbContext.InstanceHistory.Add(new InstanceHistoryEntity
        {
            InstanceId = instanceId,
            WorkflowDefinitionId = workflowDefinitionId,
            TokenId = tokenId,
            UserTaskId = userTaskId,
            ActionId = actionId,
            FromStepId = fromStepId,
            ToStepId = toStepId,
            PerformedBy = performedBy,
            ActorClaimsJson = JsonMapping.ToJsonDocument(actorClaims),
            ActingFor = actingFor,
            DelegationId = delegationId,
            Payload = JsonMapping.ToJsonDocument(payload),
            SharedVariableWritesJson = JsonMapping.ToJsonDocument(sharedVariableWrites),
            Note = note,
            Reason = reason,
            AdministrativeActionBatchId = administrativeActionBatchId,
            PerformedAt = DateTimeOffset.UtcNow
        });
    }

    public async Task AddUserTaskHistoryAsync(
        long instanceId,
        long tokenId,
        long userTaskId,
        long? multiInstanceExecutionId,
        int? itemIndex,
        int nodeId,
        string performedBy,
        Dictionary<string, System.Text.Json.JsonElement> payload,
        string note,
        CancellationToken cancellationToken,
        string? actingFor = null,
        long? delegationId = null,
        IReadOnlyDictionary<string, string[]>? actorClaims = null)
    {
        var workflowDefinitionId = await GetCurrentWorkflowDefinitionIdAsync(instanceId, cancellationToken);
        dbContext.InstanceHistory.Add(new InstanceHistoryEntity
        {
            InstanceId = instanceId,
            WorkflowDefinitionId = workflowDefinitionId,
            TokenId = tokenId,
            UserTaskId = userTaskId,
            MultiInstanceExecutionId = multiInstanceExecutionId,
            ItemIndex = itemIndex,
            ActionId = null,
            FromStepId = nodeId,
            ToStepId = nodeId,
            PerformedBy = performedBy,
            ActorClaimsJson = JsonMapping.ToJsonDocument(actorClaims),
            ActingFor = actingFor,
            DelegationId = delegationId,
            Payload = JsonMapping.ToJsonDocument(payload),
            Note = note,
            PerformedAt = DateTimeOffset.UtcNow
        });
    }

    public async Task<IReadOnlyList<InstanceHistoryRecord>> ListHistoryAsync(
        long instanceId,
        CancellationToken cancellationToken)
    {
        var entities = await dbContext.InstanceHistory.AsNoTracking()
            .Where(h => h.InstanceId == instanceId)
            .OrderBy(h => h.PerformedAt)
            .ThenBy(h => h.Id)
            .ToListAsync(cancellationToken);
        return entities.Select(ToRecord).ToList();
    }

    public async Task<IReadOnlyList<InstanceVariableVersionRecord>> LoadLatestVariableVersionsAsync(
        long instanceId,
        CancellationToken cancellationToken)
    {
        var entities = await dbContext.InstanceVariableCurrentValues
            .AsNoTracking()
            .Where(variable => variable.InstanceId == instanceId)
            .ToListAsync(cancellationToken);
        return entities
            .GroupBy(
                variable => variable.VariableName,
                StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderByDescending(variable => variable.SourceVariableId)
                .ThenBy(variable => variable.VariableName, StringComparer.Ordinal)
                .First())
            .OrderBy(variable => variable.VariableName, StringComparer.OrdinalIgnoreCase)
            .Select(variable => new InstanceVariableVersionRecord(
                variable.VariableName,
                variable.ValueJson.RootElement.Clone(),
                variable.SourceVariableId))
            .ToArray();
    }

    public Task<long?> GetLatestNodeEntryHistoryIdAsync(
        long instanceId,
        int nodeId,
        CancellationToken cancellationToken) =>
        dbContext.InstanceHistory.AsNoTracking()
            .Where(history => history.InstanceId == instanceId && history.ToStepId == nodeId)
            .OrderByDescending(history => history.Id)
            .Select(history => (long?)history.Id)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<long?> GetLatestTokenNodeEntryHistoryIdAsync(
        long instanceId,
        long tokenId,
        int nodeId,
        CancellationToken cancellationToken) =>
        dbContext.InstanceHistory.AsNoTracking()
            .Where(history => history.InstanceId == instanceId
                              && history.TokenId == tokenId
                              && history.ToStepId == nodeId)
            .OrderByDescending(history => history.Id)
            .Select(history => (long?)history.Id)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<MessageDeliveryReceiptRecord?> GetMessageDeliveryReceiptAsync(
        long instanceId,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var entity = await dbContext.MessageDeliveryReceipts.AsNoTracking()
            .SingleOrDefaultAsync(
                receipt => receipt.InstanceId == instanceId
                           && receipt.IdempotencyKey == idempotencyKey,
                cancellationToken);
        return entity is null ? null : ToRecord(entity);
    }

    public Task AddMessageDeliveryReceiptAsync(
        MessageDeliveryReceiptRecord receipt,
        CancellationToken cancellationToken)
    {
        dbContext.MessageDeliveryReceipts.Add(new MessageDeliveryReceiptEntity
        {
            InstanceId = receipt.InstanceId,
            IdempotencyKey = receipt.IdempotencyKey,
            WaitHistoryId = receipt.WaitHistoryId,
            SourceNodeId = receipt.SourceNodeId,
            CorrelationHeaderName = receipt.CorrelationHeaderName,
            ProofVersion = receipt.ProofVersion,
            CredentialProofSalt = receipt.CredentialProofSalt.ToArray(),
            CredentialProofHash = receipt.CredentialProofHash.ToArray(),
            EnvelopeProofSalt = receipt.EnvelopeProofSalt.ToArray(),
            EnvelopeProofHash = receipt.EnvelopeProofHash.ToArray(),
            CreatedAt = receipt.CreatedAt
        });
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyDictionary<int, SequenceFlowSummaryRecord>> ListSequenceFlowSummariesAsync(
        long instanceId,
        CancellationToken cancellationToken)
    {
        await dbContext.SequenceFlowSummaries
            .Where(summary => summary.InstanceId == instanceId)
            .ToListAsync(cancellationToken);
        loadedSequenceFlowSummaryInstances.Add(instanceId);

        // Read through Local so summaries staged earlier in the caller's transaction
        // are visible even before SaveChanges assigns their database ids.
        return dbContext.SequenceFlowSummaries.Local
            .Where(summary => summary.InstanceId == instanceId)
            .ToDictionary(summary => summary.SequenceFlowId, ToRecord);
    }

    public async Task<IReadOnlyList<ObservedSequenceFlowRecord>> ListObservedSequenceFlowsAsync(
        long instanceId,
        CancellationToken cancellationToken)
    {
        var observed = (await dbContext.SequenceFlowOccurrences.AsNoTracking()
                .Where(occurrence => occurrence.InstanceId == instanceId)
                .Select(occurrence => new ObservedSequenceFlowRecord(
                    occurrence.SequenceFlowId,
                    occurrence.SourceNodeId,
                    occurrence.TargetNodeId))
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();

        var executionFlowIds = await dbContext.NodeExecutions.AsNoTracking()
            .Where(execution => execution.InstanceId == instanceId)
            .Select(execution => new
            {
                execution.WorkflowDefinitionId,
                execution.EnteredViaFlowId,
                execution.SelectedFlowId,
                execution.ExitedViaFlowId
            })
            .ToListAsync(cancellationToken);
        var historyFlowIds = await dbContext.InstanceHistory.AsNoTracking()
            .Where(history => history.InstanceId == instanceId && history.ActionId != null)
            .Select(history => new
            {
                history.WorkflowDefinitionId,
                FlowId = history.ActionId!.Value
            })
            .ToListAsync(cancellationToken);

        var flowIdsByDefinition = new Dictionary<long, HashSet<int>>();
        foreach (var execution in executionFlowIds)
        {
            var ids = GetOrAddFlowIdSet(flowIdsByDefinition, execution.WorkflowDefinitionId);
            AddFlowId(ids, execution.EnteredViaFlowId);
            AddFlowId(ids, execution.SelectedFlowId);
            AddFlowId(ids, execution.ExitedViaFlowId);
        }
        foreach (var history in historyFlowIds)
        {
            GetOrAddFlowIdSet(flowIdsByDefinition, history.WorkflowDefinitionId).Add(history.FlowId);
        }

        if (flowIdsByDefinition.Count > 0)
        {
            var definitionIds = flowIdsByDefinition.Keys.ToArray();
            var definitions = await dbContext.WorkflowDefinitions.AsNoTracking()
                .Where(definition => definitionIds.Contains(definition.Id))
                .Select(definition => new { definition.Id, definition.Definition })
                .ToListAsync(cancellationToken);
            foreach (var definition in definitions)
            {
                var ids = flowIdsByDefinition[definition.Id];
                foreach (var flow in definition.Definition.SequenceFlows.Where(flow => ids.Contains(flow.Id)))
                {
                    observed.Add(new ObservedSequenceFlowRecord(flow.Id, flow.SourceRef, flow.TargetRef));
                }
            }
        }

        return observed
            .OrderBy(flow => flow.FlowId)
            .ThenBy(flow => flow.SourceNodeId)
            .ThenBy(flow => flow.TargetNodeId)
            .ToList();
    }

    private static HashSet<int> GetOrAddFlowIdSet(
        Dictionary<long, HashSet<int>> flowIdsByDefinition,
        long workflowDefinitionId)
    {
        if (!flowIdsByDefinition.TryGetValue(workflowDefinitionId, out var ids))
        {
            ids = [];
            flowIdsByDefinition.Add(workflowDefinitionId, ids);
        }
        return ids;
    }

    private static void AddFlowId(HashSet<int> ids, int? flowId)
    {
        if (flowId is int id)
        {
            ids.Add(id);
        }
    }

    public async Task<SequenceFlowSummaryRecord> AppendSequenceFlowOccurrenceAsync(
        SequenceFlowOccurrenceWriteRecord occurrence,
        CancellationToken cancellationToken)
    {
        if (!occurrence.IsAction && !occurrence.IsTraversal)
        {
            throw new ArgumentException(
                "A sequence-flow occurrence must be an action, a traversal, or both.",
                nameof(occurrence));
        }

        var workflowDefinitionId = await GetCurrentWorkflowDefinitionIdAsync(
            occurrence.InstanceId,
            cancellationToken);
        dbContext.SequenceFlowOccurrences.Add(new SequenceFlowOccurrenceEntity
        {
            InstanceId = occurrence.InstanceId,
            WorkflowDefinitionId = workflowDefinitionId,
            SequenceFlowId = occurrence.SequenceFlowId,
            SourceNodeId = occurrence.SourceNodeId,
            TargetNodeId = occurrence.TargetNodeId,
            TokenId = occurrence.TokenId,
            UserTaskId = occurrence.UserTaskId,
            MultiInstanceExecutionId = occurrence.MultiInstanceExecutionId,
            ItemIndex = occurrence.ItemIndex,
            Kind = occurrence.Kind,
            IsAction = occurrence.IsAction,
            IsTraversal = occurrence.IsTraversal,
            User = occurrence.User,
            UserRoles = occurrence.UserRoles.ToList(),
            ActingFor = occurrence.ActingFor,
            DelegationId = occurrence.DelegationId,
            ValuesJson = JsonMapping.ToJsonDocument(occurrence.Values),
            SharedVariableWritesJson = JsonMapping.ToJsonDocument(occurrence.SharedVariableWrites),
            AdministrativeActionJson = JsonMapping.ToJsonDocument(occurrence.AdministrativeAction),
            OccurredAt = occurrence.OccurredAt
        });

        var summary = dbContext.SequenceFlowSummaries.Local.SingleOrDefault(candidate =>
            candidate.InstanceId == occurrence.InstanceId
            && candidate.SequenceFlowId == occurrence.SequenceFlowId);
        if (summary is null && !loadedSequenceFlowSummaryInstances.Contains(occurrence.InstanceId))
        {
            summary = await dbContext.SequenceFlowSummaries.SingleOrDefaultAsync(candidate =>
                candidate.InstanceId == occurrence.InstanceId
                && candidate.SequenceFlowId == occurrence.SequenceFlowId, cancellationToken);
        }
        if (summary is null)
        {
            summary = new SequenceFlowSummaryEntity
            {
                InstanceId = occurrence.InstanceId,
                SequenceFlowId = occurrence.SequenceFlowId
            };
            dbContext.SequenceFlowSummaries.Add(summary);
        }

        if (occurrence.IsAction)
        {
            summary.ActionCount = checked(summary.ActionCount + 1);
            summary.LastActionUser = occurrence.User;
            summary.LastActionUserRoles = occurrence.UserRoles.ToList();
            summary.LastActionActingFor = occurrence.ActingFor;
            summary.LastActionDelegationId = occurrence.DelegationId;
            summary.LastActionOccurredAt = occurrence.OccurredAt;
            summary.LastActionKind = occurrence.Kind;
            summary.LastActionValuesJson = JsonMapping.ToJsonDocument(occurrence.Values);
            summary.LastActionSharedVariableWritesJson =
                JsonMapping.ToJsonDocument(occurrence.SharedVariableWrites);
            summary.LastActionAdministrativeActionJson =
                JsonMapping.ToJsonDocument(occurrence.AdministrativeAction);
        }

        if (occurrence.IsTraversal)
        {
            summary.TraversalCount = checked(summary.TraversalCount + 1);
            summary.LastTraversalUser = occurrence.User;
            summary.LastTraversalUserRoles = occurrence.UserRoles.ToList();
            summary.LastTraversalActingFor = occurrence.ActingFor;
            summary.LastTraversalDelegationId = occurrence.DelegationId;
            summary.LastTraversalOccurredAt = occurrence.OccurredAt;
            summary.LastTraversalKind = occurrence.Kind;
            summary.LastTraversalValuesJson = JsonMapping.ToJsonDocument(occurrence.Values);
            summary.LastTraversalSharedVariableWritesJson =
                JsonMapping.ToJsonDocument(occurrence.SharedVariableWrites);
            summary.LastTraversalAdministrativeActionJson =
                JsonMapping.ToJsonDocument(occurrence.AdministrativeAction);
        }

        return ToRecord(summary);
    }

    public async Task<IdempotencyReservationRecord> ReserveIdempotencyKeyAsync(
        string workflowKey,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var inserted = await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO flowbit.workflow_idempotency_claims
                ("WorkflowKey", "IdempotencyKey", "InstanceId", "CreatedAt")
            VALUES ({workflowKey}, {idempotencyKey}, NULL, now())
            ON CONFLICT ("WorkflowKey", "IdempotencyKey") DO NOTHING
            """, cancellationToken);

        var claim = await dbContext.WorkflowIdempotencyClaims
            .FromSqlInterpolated($"SELECT * FROM flowbit.workflow_idempotency_claims WHERE \"WorkflowKey\" = {workflowKey} AND \"IdempotencyKey\" = {idempotencyKey} FOR UPDATE")
            .SingleAsync(cancellationToken);
        if (inserted == 0)
        {
            return new IdempotencyReservationRecord(
                false,
                claim.InstanceId ?? throw new InvalidOperationException("A committed idempotency claim has no instance."));
        }

        return new IdempotencyReservationRecord(true, null);
    }

    public async Task BindIdempotencyKeyAsync(
        string workflowKey,
        string idempotencyKey,
        long instanceId,
        CancellationToken cancellationToken)
    {
        var claim = dbContext.WorkflowIdempotencyClaims.Local.SingleOrDefault(candidate =>
                        candidate.WorkflowKey == workflowKey && candidate.IdempotencyKey == idempotencyKey)
                    ?? await dbContext.WorkflowIdempotencyClaims.SingleAsync(candidate =>
                        candidate.WorkflowKey == workflowKey && candidate.IdempotencyKey == idempotencyKey,
                        cancellationToken);
        claim.InstanceId = instanceId;
    }

    public async Task<BusinessKeyReservationRecord> ReserveBusinessKeyAsync(
        string workflowKey,
        string businessKey,
        string uniqueness,
        CancellationToken cancellationToken)
    {
        var permanent = uniqueness == BusinessKeyUniqueness.All;
        var inserted = await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO flowbit.workflow_business_key_claims
                ("WorkflowKey", "BusinessKey", "IsPermanent", "ActiveInstanceId", "LastInstanceId")
            VALUES ({workflowKey}, {businessKey}, {permanent}, NULL, NULL)
            ON CONFLICT ("WorkflowKey", "BusinessKey") DO NOTHING
            """, cancellationToken);

        var claim = await dbContext.WorkflowBusinessKeyClaims
            .FromSqlInterpolated($"SELECT * FROM flowbit.workflow_business_key_claims WHERE \"WorkflowKey\" = {workflowKey} AND \"BusinessKey\" = {businessKey} FOR UPDATE")
            .SingleAsync(cancellationToken);

        if (inserted == 0
            && (permanent || claim.IsPermanent || claim.ActiveInstanceId is not null))
        {
            return new BusinessKeyReservationRecord(false, claim.ActiveInstanceId ?? claim.LastInstanceId);
        }

        return new BusinessKeyReservationRecord(true, null);
    }

    public async Task BindBusinessKeyAsync(
        string workflowKey,
        string businessKey,
        long instanceId,
        CancellationToken cancellationToken)
    {
        var claim = dbContext.WorkflowBusinessKeyClaims.Local.SingleOrDefault(c =>
                        c.WorkflowKey == workflowKey && c.BusinessKey == businessKey)
                    ?? await dbContext.WorkflowBusinessKeyClaims.SingleAsync(c =>
                        c.WorkflowKey == workflowKey && c.BusinessKey == businessKey, cancellationToken);
        claim.ActiveInstanceId = instanceId;
        claim.LastInstanceId = instanceId;
    }

    public async Task<BusinessKeyReacquisitionRecord>
        AssessBusinessKeyReacquisitionAsync(
        long instanceId,
        CancellationToken cancellationToken)
    {
        var instance = await dbContext.WorkflowInstances.AsNoTracking()
            .SingleAsync(candidate => candidate.Id == instanceId, cancellationToken);
        if (instance.BusinessKey is null)
        {
            return new BusinessKeyReacquisitionRecord(true, null);
        }

        var claim = await dbContext.WorkflowBusinessKeyClaims.AsNoTracking()
            .SingleOrDefaultAsync(candidate =>
                    candidate.WorkflowKey == instance.WorkflowKey
                    && candidate.BusinessKey == instance.BusinessKey,
                cancellationToken);
        return AssessBusinessKeyReacquisition(instanceId, claim);
    }

    public async Task<BusinessKeyReacquisitionRecord> ReacquireBusinessKeyAsync(
        long instanceId,
        CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "Business-key reacquisition requires an instance transaction.");
        }

        // Always issue the locking read, even when the entity is already tracked,
        // so this method independently preserves the instance -> claim lock order.
        var instance = await dbContext.WorkflowInstances
            .FromSqlInterpolated($"SELECT * FROM flowbit.workflow_instances WHERE \"Id\" = {instanceId} FOR UPDATE")
            .SingleAsync(cancellationToken);
        if (instance.BusinessKey is null)
        {
            return new BusinessKeyReacquisitionRecord(true, null);
        }

        var claim = await dbContext.WorkflowBusinessKeyClaims
            .FromSqlInterpolated($"SELECT * FROM flowbit.workflow_business_key_claims WHERE \"WorkflowKey\" = {instance.WorkflowKey} AND \"BusinessKey\" = {instance.BusinessKey} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (claim is null)
        {
            return new BusinessKeyReacquisitionRecord(
                false,
                null,
                ClaimMissing: true);
        }
        var assessment = AssessBusinessKeyReacquisition(instanceId, claim);
        if (!assessment.Acquired)
        {
            return assessment;
        }

        claim.ActiveInstanceId = instanceId;
        claim.LastInstanceId = instanceId;
        return new BusinessKeyReacquisitionRecord(true, null);
    }

    private static BusinessKeyReacquisitionRecord AssessBusinessKeyReacquisition(
        long instanceId,
        WorkflowBusinessKeyClaimEntity? claim)
    {
        if (claim is null)
        {
            return new BusinessKeyReacquisitionRecord(false, null, ClaimMissing: true);
        }
        if (claim.ActiveInstanceId is long activeInstanceId
            && activeInstanceId != instanceId)
        {
            return new BusinessKeyReacquisitionRecord(false, activeInstanceId);
        }

        // A permanent claim belongs to its original instance for the lifetime of
        // the workflow family. Reactivation may restore that owner, but it must
        // never transfer permanent ownership to a different historical row.
        if (claim.IsPermanent
            && claim.LastInstanceId is long lastInstanceId
            && lastInstanceId != instanceId)
        {
            return new BusinessKeyReacquisitionRecord(false, lastInstanceId);
        }

        return new BusinessKeyReacquisitionRecord(true, null);
    }

    private async Task<long> GetCurrentWorkflowDefinitionIdAsync(
        long instanceId,
        CancellationToken cancellationToken)
    {
        var tracked = dbContext.WorkflowInstances.Local.SingleOrDefault(instance => instance.Id == instanceId);
        if (tracked is not null)
        {
            return tracked.WorkflowDefinitionId;
        }

        return await dbContext.WorkflowInstances.AsNoTracking()
            .Where(instance => instance.Id == instanceId)
            .Select(instance => instance.WorkflowDefinitionId)
            .SingleAsync(cancellationToken);
    }

    private async Task ReleaseBusinessKeyClaimAsync(
        WorkflowInstanceEntity instance,
        string status,
        CancellationToken cancellationToken)
    {
        if (status == WorkflowInstanceStatuses.Running || instance.BusinessKey is null)
        {
            return;
        }

        var claim = dbContext.WorkflowBusinessKeyClaims.Local.SingleOrDefault(c =>
            c.WorkflowKey == instance.WorkflowKey && c.BusinessKey == instance.BusinessKey);
        claim ??= await dbContext.WorkflowBusinessKeyClaims
            .FromSqlInterpolated($"SELECT * FROM flowbit.workflow_business_key_claims WHERE \"WorkflowKey\" = {instance.WorkflowKey} AND \"BusinessKey\" = {instance.BusinessKey} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (claim?.ActiveInstanceId == instance.Id)
        {
            claim.ActiveInstanceId = null;
        }
    }

    private static WorkflowInstanceRecord ToRecord(
        WorkflowInstanceEntity entity,
        ExecutionTokenEntity token,
        UserTaskEntity? task) =>
        new(
            entity.Id,
            entity.WorkflowDefinitionId,
            entity.WorkflowKey,
            entity.IdempotencyKey,
            entity.BusinessKey,
            entity.BusinessKeyUniqueness,
            token.Id,
            token.NodeId,
            task?.Id,
            entity.Status,
            task?.ClaimedBy,
            entity.StartedBy,
            entity.CreatedAt,
            entity.UpdatedAt,
            token.FaultCode,
            token.FaultDescription,
            token.CurrentNodeExecutionId,
            entity.FinishedAt,
            entity.HistoryPrunedAt,
            entity.LastReactivationTokenId,
            entity.CallRootInstanceId,
            entity.CallDepth);

    private static WorkflowInstanceVersionChangeRecord ToRecord(
        WorkflowInstanceVersionChangeEntity entity) =>
        new(
            entity.Id,
            entity.InstanceId,
            entity.SourceWorkflowDefinitionId,
            entity.TargetWorkflowDefinitionId,
            entity.ChangedBy,
            JsonMapping.ToStringList(entity.ChangedByRolesJson) ?? [],
            entity.Reason,
            entity.ChangedAt,
            entity.BatchId,
            entity.BatchItemId);

    private async Task<ExecutionTokenEntity?> GetRepresentativeTokenEntityAsync(
        long instanceId,
        string instanceStatus,
        CancellationToken cancellationToken)
    {
        IQueryable<ExecutionTokenEntity> tokenQuery = dbContext.ExecutionTokens
            .AsNoTracking()
            .Where(token =>
                token.InstanceId == instanceId
                && token.Status != ExecutionTokenStatuses.Merged);
        tokenQuery = instanceStatus switch
        {
            WorkflowInstanceStatuses.Running => tokenQuery
                .Where(token => token.Status == ExecutionTokenStatuses.Active)
                .OrderBy(token => token.Id),
            WorkflowInstanceStatuses.Faulted => tokenQuery
                .Where(token => token.Status == ExecutionTokenStatuses.Faulted)
                .OrderByDescending(token => token.UpdatedAt)
                .ThenByDescending(token => token.Id),
            WorkflowInstanceStatuses.Completed => tokenQuery
                .Where(token => token.Status == ExecutionTokenStatuses.Completed)
                .OrderByDescending(token => token.UpdatedAt)
                .ThenByDescending(token =>
                    token.TerminationReason
                    == ExecutionTokenTerminationReasons.TerminateEnd)
                .ThenByDescending(token => token.Id),
            WorkflowInstanceStatuses.Cancelled => tokenQuery
                .Where(token => token.Status == ExecutionTokenStatuses.Cancelled)
                .OrderByDescending(token => token.UpdatedAt)
                .ThenByDescending(token => token.Id),
            _ => tokenQuery
                .OrderByDescending(token => token.UpdatedAt)
                .ThenByDescending(token => token.Id)
        };

        return await tokenQuery.FirstOrDefaultAsync(cancellationToken)
               ?? await dbContext.ExecutionTokens.AsNoTracking()
                   .Where(token => token.InstanceId == instanceId)
                   .OrderByDescending(token => token.UpdatedAt)
                   .ThenByDescending(token => token.Id)
                   .FirstOrDefaultAsync(cancellationToken);
    }

    private static ExecutionTokenEntity? SelectRepresentativeToken(
        string instanceStatus,
        IReadOnlyList<ExecutionTokenEntity> tokens)
    {
        var visible = tokens
            .Where(token => token.Status != ExecutionTokenStatuses.Merged)
            .ToList();
        var fallback = visible
            .OrderByDescending(token => token.UpdatedAt)
            .ThenByDescending(token => token.Id)
            .FirstOrDefault()
            ?? tokens.OrderByDescending(token => token.Id).FirstOrDefault();

        return instanceStatus switch
        {
            WorkflowInstanceStatuses.Running =>
                visible.Where(token => token.Status == ExecutionTokenStatuses.Active)
                    .OrderBy(token => token.Id)
                    .FirstOrDefault()
                ?? fallback,
            WorkflowInstanceStatuses.Faulted =>
                visible.Where(token => token.Status == ExecutionTokenStatuses.Faulted)
                    .OrderByDescending(token => token.UpdatedAt)
                    .ThenByDescending(token => token.Id)
                    .FirstOrDefault()
                ?? fallback,
            WorkflowInstanceStatuses.Completed =>
                visible.Where(token => token.Status == ExecutionTokenStatuses.Completed)
                    .OrderByDescending(token => token.UpdatedAt)
                    .ThenByDescending(token =>
                        token.TerminationReason == ExecutionTokenTerminationReasons.TerminateEnd)
                    .ThenByDescending(token => token.Id)
                    .FirstOrDefault()
                ?? fallback,
            WorkflowInstanceStatuses.Cancelled =>
                visible.Where(token => token.Status == ExecutionTokenStatuses.Cancelled)
                    .OrderByDescending(token => token.UpdatedAt)
                    .ThenByDescending(token => token.Id)
                    .FirstOrDefault()
                ?? fallback,
            _ => fallback
        };
    }

    private static ExecutionTokenRecord ToRecord(ExecutionTokenEntity entity) =>
        new(
            entity.Id,
            entity.InstanceId,
            entity.NodeId,
            entity.NodeName,
            entity.NodeExternalId,
            entity.NodeType,
            entity.FaultCode,
            entity.FaultDescription,
            entity.Status,
            entity.GatewayBranchId,
            entity.ArrivedViaFlowId,
            entity.ComplexGatewayStateId,
            entity.ComplexGatewayCycle,
            entity.ComplexDrainStateIds,
            entity.TerminationReason,
            entity.CreatedAt,
            entity.UpdatedAt,
            entity.CurrentNodeExecutionId,
            entity.ActivationId,
            entity.WaitState,
            entity.WaitingJobId,
            entity.WaitingTimerSubscriptionId,
            entity.AutomaticActivationCount)
        {
            AutomaticActivationStateIds = entity.AutomaticActivationStateIds,
            WaitingMultiInstanceExecutionId = entity.WaitingMultiInstanceExecutionId
        };

    private static GatewayExecutionRecord ToRecord(GatewayExecutionEntity entity) =>
        new(
            entity.Id,
            entity.InstanceId,
            entity.GatewayNodeId,
            entity.GatewayType,
            entity.Direction,
            entity.Phase,
            entity.Cycle,
            entity.SelectedFlowIds,
            entity.ParentBranchId,
            entity.Status,
            entity.CompletionReason,
            entity.InterruptingNodeId,
            entity.InterruptingTokenId,
            entity.CreatedAt,
            entity.UpdatedAt,
            entity.CompletedAt);

    private static ComplexGatewayStateRecord ToRecord(ComplexGatewayStateEntity entity) =>
        new(
            entity.Id,
            entity.InstanceId,
            entity.GatewayNodeId,
            entity.Phase,
            entity.Cycle,
            entity.ContributingFlowIds,
            entity.RemainingFlowIds,
            entity.ActivationDrainStateIds,
            entity.DrainingTokenIds,
            entity.ActiveExecutionId,
            entity.CreatedAt,
            entity.UpdatedAt,
            entity.AutomaticActivationCount);

    private static GatewayBranchRecord ToRecord(GatewayBranchEntity entity) =>
        new(
            entity.Id,
            entity.ExecutionId,
            entity.OriginatingFlowId,
            entity.Ordinal,
            entity.Status,
            entity.CreatedAt,
            entity.UpdatedAt,
            entity.CompletedAt);

    private static MultiInstanceExecutionRecord ToRecord(MultiInstanceExecutionEntity entity) =>
        new(entity.Id, entity.InstanceId, entity.TokenId, entity.NodeId, entity.Mode, entity.Source,
            entity.OnePerActor, entity.ResultVariable, entity.Status, entity.TotalCount, entity.CompletedCount,
            entity.CancelledCount, entity.WinningFlowId, entity.CompletionReason, entity.CreatedAt,
            entity.UpdatedAt, entity.CompletedAt)
        {
            RolePolicyId = entity.RolePolicyId,
            RolePolicy = entity.RolePolicy is null ? null : ToRecord(entity.RolePolicy)
        };

    private static UserTaskRecord ToRecord(UserTaskEntity entity, long? nodeExecutionId = null) =>
        new UserTaskRecord(entity.Id, entity.InstanceId, entity.TokenId, entity.NodeId, entity.NodeName,
            entity.NodeExternalId, entity.Roles, entity.RequiresClaim, entity.RequiresAssignment, entity.Status,
            entity.ClaimedBy, entity.MultiInstanceExecutionId, entity.ItemIndex,
            entity.ItemValueJson?.RootElement.Clone(), entity.Assignee, entity.SelectedFlowId,
            JsonMapping.ToDictionary(entity.ResultJson), entity.CompletedBy, entity.CompletedByRoles,
            entity.CreatedAt,
            entity.UpdatedAt, entity.CompletedAt, nodeExecutionId ?? entity.NodeExecution?.Id)
        {
            RolePolicyId = entity.RolePolicyId,
            RolePolicy = entity.RolePolicy is null ? null : ToRecord(entity.RolePolicy),
            CompletedActingFor = entity.CompletedActingFor,
            CompletionDelegationId = entity.CompletionDelegationId,
            CompletionKind = entity.CompletionKind,
            CompletionReason = entity.CompletionReason,
            AdministrativeActionBatchId = entity.AdministrativeActionBatchId,
            DueAt = entity.DueAt,
            Priority = entity.Priority,
            HasInboxVisibilityCondition = entity.InboxVisibilityConditionId is not null
        };

    private static NodeExecutionRecord ToRecord(NodeExecutionEntity entity) =>
        new(
            entity.Id,
            entity.InstanceId,
            entity.WorkflowDefinitionId,
            entity.ExecutionTokenId,
            entity.UserTaskId,
            entity.MultiInstanceExecutionId,
            entity.ItemIndex,
            entity.NodeId,
            entity.NodeName,
            entity.NodeExternalId,
            entity.NodeType,
            entity.ExecutionKind,
            entity.Status,
            entity.CompletionReason,
            entity.EntryGatewayBranchId,
            entity.ExitGatewayBranchId,
            entity.EnteredViaFlowId,
            entity.SelectedFlowId,
            entity.ExitedViaFlowId,
            JsonMapping.ToStringList(entity.NodeRolesJson),
            entity.TriggeredBy,
            JsonMapping.ToStringList(entity.TriggeredByRolesJson),
            entity.CompletedBy,
            JsonMapping.ToStringList(entity.CompletedByRolesJson),
            entity.ErrorCode,
            entity.ErrorDescription,
            entity.CreatedAt,
            entity.StartedAt,
            entity.UpdatedAt,
            entity.CompletedAt,
            entity.IsCutoverSeeded)
        {
            TriggeredByClaims = JsonMapping.ToActorClaims(entity.TriggeredByClaimsJson),
            CompletedByClaims = JsonMapping.ToActorClaims(entity.CompletedByClaimsJson),
            TriggeredActingFor = entity.TriggeredActingFor,
            TriggeredDelegationId = entity.TriggeredDelegationId,
            CompletedActingFor = entity.CompletedActingFor,
            CompletedDelegationId = entity.CompletedDelegationId
        };

    private static bool IsAutomaticMultiInstance(CurrentNodeSnapshot node) =>
        node.IsMultiInstance && node.Type is BpmnFlowNodeTypes.ServiceTask or BpmnFlowNodeTypes.ScriptTask or BpmnFlowNodeTypes.CallActivity;

    private static NodeExecutionEntity NewNodeExecution(
        WorkflowInstanceEntity instance,
        ExecutionTokenEntity token,
        CurrentNodeSnapshot node,
        string executionKind,
        string status,
        long? entryGatewayBranchId,
        int? enteredViaFlowId,
        NodeExecutionActorRecord triggeredBy,
        DateTimeOffset now,
        UserTaskEntity? userTask = null,
        MultiInstanceExecutionEntity? multiInstanceExecution = null,
        int? itemIndex = null) =>
        new()
        {
            Instance = instance,
            WorkflowDefinitionId = instance.WorkflowDefinitionId,
            ExecutionToken = token,
            UserTask = userTask,
            MultiInstanceExecution = multiInstanceExecution,
            ItemIndex = itemIndex,
            NodeId = node.Id,
            NodeName = node.Name,
            NodeExternalId = node.ExternalId,
            NodeType = node.Type,
            ExecutionKind = executionKind,
            Status = status,
            EntryGatewayBranchId = entryGatewayBranchId,
            EnteredViaFlowId = enteredViaFlowId,
            NodeRolesJson = JsonMapping.ToJsonDocument((node.RolePolicy?.Roles ?? node.Roles).ToList()),
            TriggeredBy = triggeredBy.User,
            TriggeredByRolesJson = JsonMapping.ToJsonDocument(triggeredBy.Roles),
            TriggeredByClaimsJson = JsonMapping.ToJsonDocument(triggeredBy.AuditClaims),
            TriggeredActingFor = triggeredBy.ActingFor,
            TriggeredDelegationId = triggeredBy.DelegationId,
            CreatedAt = now,
            StartedAt = status == NodeExecutionStatuses.Pending ? null : now,
            UpdatedAt = now
        };

    private async Task CompleteCurrentNodeExecutionAsync(
        ExecutionTokenEntity token,
        NodeExecutionCompletionRecord completion,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var nodeExecution = token.CurrentNodeExecution;
        if (nodeExecution is null && token.CurrentNodeExecutionId is long nodeExecutionId)
        {
            nodeExecution = dbContext.NodeExecutions.Local
                .SingleOrDefault(entity => entity.Id == nodeExecutionId)
                ?? await dbContext.NodeExecutions.SingleAsync(
                    entity => entity.Id == nodeExecutionId,
                    cancellationToken);
        }
        if (nodeExecution is null)
        {
            token.CurrentNodeExecutionId = null;
            token.CurrentNodeExecution = null;
            return;
        }

        CompleteNodeExecution(nodeExecution, completion, now);
        token.CurrentNodeExecutionId = null;
        token.CurrentNodeExecution = null;
    }

    private async Task CompleteUserTaskNodeExecutionAsync(
        UserTaskEntity task,
        NodeExecutionCompletionRecord completion,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var nodeExecution = task.NodeExecution
            ?? dbContext.NodeExecutions.Local.SingleOrDefault(entity => entity.UserTaskId == task.Id)
            ?? await dbContext.NodeExecutions.SingleOrDefaultAsync(
                entity => entity.UserTaskId == task.Id,
                cancellationToken);
        if (nodeExecution is null)
        {
            return;
        }

        if (task.MultiInstanceExecutionId is not null
            && nodeExecution.Status == NodeExecutionStatuses.Pending
            && completion.Status == NodeExecutionRecordStatuses.Completed
            && completion.CompletionReason == NodeExecutionCompletionReasons.AdministrativeAction)
        {
            // Complete-all may process a sequential child before its normal
            // activation. Its administrative visit starts and ends now; a
            // cancelled pending child must still remain unstarted.
            nodeExecution.StartedAt = now;
            nodeExecution.TriggeredBy = completion.Actor.User;
            nodeExecution.TriggeredByRolesJson = JsonMapping.ToJsonDocument(completion.Actor.Roles);
            nodeExecution.TriggeredByClaimsJson = JsonMapping.ToJsonDocument(completion.Actor.AuditClaims);
            nodeExecution.TriggeredActingFor = completion.Actor.ActingFor;
            nodeExecution.TriggeredDelegationId = completion.Actor.DelegationId;
        }
        CompleteNodeExecution(nodeExecution, completion, now);
        var token = dbContext.ExecutionTokens.Local.SingleOrDefault(entity => entity.Id == task.TokenId)
            ?? await dbContext.ExecutionTokens.SingleAsync(entity => entity.Id == task.TokenId, cancellationToken);
        if (token.CurrentNodeExecutionId == nodeExecution.Id
            || ReferenceEquals(token.CurrentNodeExecution, nodeExecution))
        {
            token.CurrentNodeExecutionId = null;
            token.CurrentNodeExecution = null;
        }
    }

    private async Task TouchUserTaskNodeExecutionAsync(
        long userTaskId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var nodeExecution = dbContext.NodeExecutions.Local
            .SingleOrDefault(entity => entity.UserTaskId == userTaskId)
            ?? await dbContext.NodeExecutions.SingleOrDefaultAsync(
                entity => entity.UserTaskId == userTaskId,
                cancellationToken);
        if (nodeExecution is not null)
        {
            nodeExecution.UpdatedAt = now;
        }
    }

    private static void CompleteNodeExecution(
        NodeExecutionEntity nodeExecution,
        NodeExecutionCompletionRecord completion,
        DateTimeOffset now)
    {
        if (nodeExecution.Status is not (NodeExecutionStatuses.Pending or NodeExecutionStatuses.Active))
        {
            return;
        }

        nodeExecution.Status = completion.Status;
        nodeExecution.CompletionReason = completion.CompletionReason;
        nodeExecution.SelectedFlowId = completion.SelectedFlowId;
        nodeExecution.ExitedViaFlowId = completion.ExitedViaFlowId;
        nodeExecution.ExitGatewayBranchId = completion.HasExitGatewayBranchSnapshot
            ? completion.ExitGatewayBranchId
            : completion.ExitGatewayBranchId ?? nodeExecution.EntryGatewayBranchId;
        nodeExecution.CompletedBy = completion.Actor.User;
        nodeExecution.CompletedByRolesJson = JsonMapping.ToJsonDocument(completion.Actor.Roles);
        nodeExecution.CompletedByClaimsJson = JsonMapping.ToJsonDocument(completion.Actor.AuditClaims);
        nodeExecution.CompletedActingFor = completion.Actor.ActingFor;
        nodeExecution.CompletedDelegationId = completion.Actor.DelegationId;
        nodeExecution.ErrorCode = completion.ErrorCode;
        nodeExecution.ErrorDescription = LimitNodeExecutionErrorDescription(
            completion.ErrorDescription);
        nodeExecution.CompletedAt = now;
        nodeExecution.UpdatedAt = now;
    }

    private static string? LimitNodeExecutionErrorDescription(string? description) =>
        string.IsNullOrEmpty(description)
            ? description
            : UnicodeText.Limit(description, ErrorEndConstraints.MaxDescriptionLength);

    private static ExecutionTokenEntity NewToken(
        WorkflowInstanceEntity instance,
        CurrentNodeSnapshot node,
        DateTimeOffset now,
        int automaticActivationCount = 0,
        IReadOnlyCollection<long>? automaticActivationStateIds = null) =>
        new()
        {
            Instance = instance,
            NodeId = node.Id,
            NodeName = node.Name,
            NodeExternalId = node.ExternalId,
            NodeType = node.Type,
            FaultCode = node.FaultCode,
            FaultDescription = node.FaultDescription,
            AutomaticActivationCount = automaticActivationCount,
            AutomaticActivationStateIds = NormalizeAutomaticActivationStateIds(
                automaticActivationStateIds),
            Status = ExecutionTokenStatuses.Active,
            CreatedAt = now,
            UpdatedAt = now
        };

    private static long[] NormalizeAutomaticActivationStateIds(
        IReadOnlyCollection<long>? automaticActivationStateIds)
    {
        if (automaticActivationStateIds is null || automaticActivationStateIds.Count == 0)
        {
            return [];
        }
        if (automaticActivationStateIds.Any(id => id <= 0))
        {
            throw new ArgumentOutOfRangeException(
                nameof(automaticActivationStateIds),
                "Automatic-activation state ids must be positive.");
        }
        return automaticActivationStateIds
            .Distinct()
            .OrderBy(id => id)
            .ToArray();
    }

    private static UserTaskEntity NewUserTask(
        WorkflowInstanceEntity instance,
        ExecutionTokenEntity token,
        CurrentNodeSnapshot node,
        DateTimeOffset now,
        string? claimedBy = null,
        string status = UserTaskStatuses.Active) =>
        new()
        {
            Instance = instance,
            Token = token,
            NodeId = node.Id,
            NodeName = node.Name,
            NodeExternalId = node.ExternalId,
            Roles = (node.RolePolicy?.Roles ?? node.Roles).ToList(),
            RequiresClaim = node.Assignee is null && node.RequiresClaim,
            RequiresAssignment = node.RequiresAssignment,
            Status = status,
            ClaimedBy = claimedBy,
            Assignee = node.Assignee,
            DueAt = ResolveDueAt(node, now),
            Priority = node.Priority,
            CreatedAt = now,
            UpdatedAt = now
        };

    // A fixed instant or a plain duration added to the work item's creation time. A working duration is resolved
    // through its business calendar by ResolveWorkingDueAtAsync.
    private static DateTimeOffset? ResolveDueAt(CurrentNodeSnapshot node, DateTimeOffset createdAt) =>
        node.DueDate is { Working: null } due ? due.ResolveAt(createdAt) : null;

    private async Task<DateTimeOffset?> ResolveWorkingDueAtAsync(
        long instanceId,
        CurrentNodeSnapshot node,
        DateTimeOffset createdAt,
        CancellationToken cancellationToken) =>
        node.DueDate?.Working is null || businessCalendars is null
            ? null
            : await businessCalendars.ResolveDueAtAsync(node.DueDate, createdAt, instanceId, node.Id, cancellationToken);

    private static void CompleteTask(UserTaskEntity? task, bool cancelled, DateTimeOffset now)
    {
        if (task is null)
        {
            return;
        }

        task.Status = cancelled ? UserTaskStatuses.Cancelled : UserTaskStatuses.Completed;
        if (cancelled)
        {
            task.SelectedFlowId = null;
            task.ResultJson = null;
            task.CompletedBy = null;
            task.CompletedByRoles = null;
        }
        task.CompletedAt = now;
        task.UpdatedAt = now;
    }

    private static string ToTokenStatus(string instanceStatus) => instanceStatus switch
    {
        WorkflowInstanceStatuses.Running => ExecutionTokenStatuses.Active,
        WorkflowInstanceStatuses.Completed => ExecutionTokenStatuses.Completed,
        WorkflowInstanceStatuses.Faulted => ExecutionTokenStatuses.Faulted,
        WorkflowInstanceStatuses.Cancelled => ExecutionTokenStatuses.Cancelled,
        _ => throw new InvalidOperationException($"Unknown workflow instance status '{instanceStatus}'.")
    };

    private static InstanceVariableRecord ToRecord(InstanceVariableEntity entity) =>
        new(
            entity.Id,
            entity.InstanceId,
            entity.VariableName,
            entity.SourceActionId,
            entity.SetBy,
            entity.ValueJson.RootElement.Clone(),
            entity.SetAt,
            entity.NodeExecutionId,
            entity.ActingFor,
            entity.DelegationId,
            entity.InstanceVariableUpdateAuditId);

    private static InstanceHistoryRecord ToRecord(InstanceHistoryEntity entity) =>
        new(
            entity.Id,
            entity.InstanceId,
            entity.TokenId,
            entity.UserTaskId,
            entity.MultiInstanceExecutionId,
            entity.ItemIndex,
            entity.ActionId,
            entity.FromStepId,
            entity.ToStepId,
            entity.PerformedBy,
            JsonMapping.ToDictionary(entity.Payload),
            entity.Note,
            entity.PerformedAt,
            entity.ActingFor,
            entity.DelegationId)
        {
            ActorClaims = JsonMapping.ToActorClaims(entity.ActorClaimsJson),
            AdministrativeActionBatchId = entity.AdministrativeActionBatchId,
            Reason = entity.Reason,
            SharedVariableWrites = JsonMapping.ToSharedVariableWrites(
                entity.SharedVariableWritesJson)
        };

    private static MessageDeliveryReceiptRecord ToRecord(MessageDeliveryReceiptEntity entity) =>
        new(
            entity.InstanceId,
            entity.IdempotencyKey,
            entity.WaitHistoryId,
            entity.SourceNodeId,
            entity.CorrelationHeaderName,
            entity.ProofVersion,
            entity.CredentialProofSalt.ToArray(),
            entity.CredentialProofHash.ToArray(),
            entity.EnvelopeProofSalt.ToArray(),
            entity.EnvelopeProofHash.ToArray(),
            entity.CreatedAt);

    private static SequenceFlowSummaryRecord ToRecord(SequenceFlowSummaryEntity entity) =>
        new(
            entity.InstanceId,
            entity.SequenceFlowId,
            entity.ActionCount,
            ToEvidence(
                entity.LastActionUser,
                entity.LastActionUserRoles,
                entity.LastActionOccurredAt,
                entity.LastActionKind,
                entity.LastActionValuesJson,
                entity.LastActionSharedVariableWritesJson,
                entity.LastActionActingFor,
                entity.LastActionDelegationId,
                entity.LastActionAdministrativeActionJson),
            entity.TraversalCount,
            ToEvidence(
                entity.LastTraversalUser,
                entity.LastTraversalUserRoles,
                entity.LastTraversalOccurredAt,
                entity.LastTraversalKind,
                entity.LastTraversalValuesJson,
                entity.LastTraversalSharedVariableWritesJson,
                entity.LastTraversalActingFor,
                entity.LastTraversalDelegationId,
                entity.LastTraversalAdministrativeActionJson));

    private static SequenceFlowEvidenceRecord? ToEvidence(
        string? user,
        IReadOnlyList<string> userRoles,
        DateTimeOffset? occurredAt,
        string? kind,
        JsonDocument? valuesJson,
        JsonDocument? sharedVariableWritesJson,
        string? actingFor,
        long? delegationId,
        JsonDocument? administrativeActionJson) =>
        occurredAt is null || kind is null
            ? null
            : new SequenceFlowEvidenceRecord(
                user,
                userRoles.ToList(),
                occurredAt.Value,
                kind,
                JsonMapping.ToDictionary(valuesJson),
                actingFor,
                delegationId)
            {
                AdministrativeAction =
                    JsonMapping.ToAdministrativeAction(administrativeActionJson),
                SharedVariableWrites = JsonMapping.ToSharedVariableWrites(
                    sharedVariableWritesJson)
            };
}

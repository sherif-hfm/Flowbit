using System.Text.Json;
using Flowbit.Service.Models;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;

namespace Flowbit.Service.Abstractions;

public interface IWorkflowDefinitionRepository
{
    Task<IReadOnlyList<WorkflowDefinitionRecord>> ListLatestAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<WorkflowDefinitionRecord>> ListVersionsByKeyAsync(string workflowKey, CancellationToken cancellationToken);

    /// <summary>Whether any version of the family exists, without loading one.</summary>
    async Task<bool> ExistsByKeyAsync(string workflowKey, CancellationToken cancellationToken) =>
        (await ListVersionsByKeyAsync(workflowKey, cancellationToken)).Count > 0;

    Task<WorkflowDefinitionRecord?> GetAsync(long id, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<long, WorkflowDefinitionRecord>> GetManyAsync(
        IReadOnlyCollection<long> ids,
        CancellationToken cancellationToken);

    Task<WorkflowDefinitionRecord?> GetPublishedAsync(long id, CancellationToken cancellationToken);

    Task<WorkflowDefinitionRecord?> GetDefaultByWorkflowKeyAsync(string workflowKey, CancellationToken cancellationToken);

    Task LockFamilyForStartAsync(string workflowKey, CancellationToken cancellationToken);

    Task<bool> IsBusinessKeyScopeActiveAsync(string workflowKey, CancellationToken cancellationToken);

    Task<WorkflowDefinitionRecord> AddAsync(
        string name,
        WorkflowModel definition,
        bool isPublished,
        CancellationToken cancellationToken);

    Task<bool> SetPublishedAsync(long id, bool isPublished, CancellationToken cancellationToken);

    Task<bool> SetDefaultAsync(long id, bool isDefault, CancellationToken cancellationToken);

    Task<bool> DeleteAsync(long id, CancellationToken cancellationToken);

    /// <summary>
    /// What deleting a definition would do under the same rules as the command, without
    /// taking the family lock or reserving anything. Null when it does not exist.
    /// </summary>
    Task<WorkflowDefinitionDeletionAssessment?> AssessDeletionAsync(long id, CancellationToken cancellationToken);
}

public interface IWorkflowRuntimeRepository : IWorkflowInstanceQueryRepository
{
    Task<UserTaskRolePolicyRecord?> GetRolePolicyAsync(long id, CancellationToken cancellationToken) =>
        Task.FromResult<UserTaskRolePolicyRecord?>(null);

    Task<IReadOnlyDictionary<long, UserTaskRolePolicyRecord>> GetRolePoliciesAsync(
        IReadOnlyCollection<long> ids, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<long, UserTaskRolePolicyRecord>>(
            new Dictionary<long, UserTaskRolePolicyRecord>());

    Task<UserTaskRolePolicyRecord> ReplaceUserTaskRolePolicyAsync(
        long instanceId, long? taskId, long? executionId,
        ResolvedUserTaskRolePolicy policy, CancellationToken cancellationToken) =>
        throw new NotSupportedException("User-task role policy updates are not supported by this repository.");

    Task<WorkflowInstanceRecord> AddInstanceAsync(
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
        CallChildLinkRecord? callLink = null);

    Task<PagedResult<InboxListItem>> ListInboxAsync(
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
        InboxDueAndPriorityCriteria? dueAndPriority = null);

    Task<PagedResult<ManagedUserTaskRecord>> ListManageableUserTasksAsync(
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
        CancellationToken cancellationToken);

    Task<PagedResult<ManagedUserTaskRecord>> ListManageableUserTasksAsync(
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
        string? status) =>
        ListManageableUserTasksAsync(managerRoles, taskId, instanceId, workflowId, workflowKey,
            businessKey, nodeId, nodeExternalId, owner, ownership, variableFilter, page, pageSize, cancellationToken);

    Task<PagedResult<ManagedUserTaskRecord>> ListDistributableUserTasksAsync(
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
        CancellationToken cancellationToken);

    Task<WorkflowInstanceRecord?> GetInstanceAsync(long id, CancellationToken cancellationToken);

    Task<string?> GetInstanceStatusAsync(long id, CancellationToken cancellationToken);

    Task<IReadOnlyList<WorkflowReactivationTargetVisitRecord>>
        ListReactivationTargetVisitsAsync(
        long instanceId,
        long workflowDefinitionId,
        CancellationToken cancellationToken);

    Task<WorkflowReactivationRuntimeStateRecord> GetReactivationRuntimeStateAsync(
        long instanceId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Locks an instance's runtime rows. For a call descendant it also checks the complete
    /// chain of incoming calls and throws <see cref="Services.WorkflowCallFenceException"/>
    /// when one was cancelled. Only cancellation bypasses that fence, because it is what
    /// finishes the descendant's work.
    /// </summary>
    Task<WorkflowInstanceRecord?> GetInstanceForUpdateAsync(
        long id,
        bool lockActiveUserTask,
        CancellationToken cancellationToken,
        bool bypassCallFence = false);

    /// <summary>
    /// The nearest cancelled call in a descendant's complete ancestry, read without locks,
    /// or null when none is cancelled. An inconsistent ancestry throws
    /// <see cref="Services.WorkflowCallChainException"/>, because nothing can be said about it.
    /// </summary>
    Task<long?> FindCancelledCallAboveAsync(
        long instanceId,
        long rootInstanceId,
        int depth,
        CancellationToken cancellationToken);

    /// <summary>
    /// An instance's call identity, from the tracked row when there is one, so an instance
    /// outside a call tree pays no query in its terminal transaction.
    /// </summary>
    Task<InstanceCallIdentityRecord?> GetCallIdentityAsync(
        long instanceId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Ends a token where it stands, with fault metadata, closing its current visit. It
    /// returns false when the token no longer holds the activation.
    /// </summary>
    Task<bool> FaultExecutionTokenAtNodeAsync(
        long tokenId,
        Guid activationId,
        string faultCode,
        string? faultDescription,
        string terminationReason,
        string completionReason,
        NodeExecutionActorRecord actor,
        CancellationToken cancellationToken);

    Task<ExecutionTokenRecord?> GetExecutionTokenAsync(
        long tokenId,
        bool forUpdate,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ExecutionTokenRecord>> GetExecutionTokensAsync(
        IReadOnlyCollection<long> tokenIds,
        CancellationToken cancellationToken);

    async Task<IReadOnlyList<ExecutionTokenRecord>> GetExecutionTokensForUpdateAsync(
        IReadOnlyCollection<long> tokenIds,
        CancellationToken cancellationToken)
    {
        var result = new List<ExecutionTokenRecord>(tokenIds.Count);
        foreach (var tokenId in tokenIds.Distinct().Order())
        {
            var token = await GetExecutionTokenAsync(
                tokenId,
                forUpdate: true,
                cancellationToken);
            if (token is not null)
            {
                result.Add(token);
            }
        }
        return result;
    }

    Task<IReadOnlyList<ExecutionTokenRecord>> ListExecutionTokensAsync(
        long instanceId,
        string? status,
        CancellationToken cancellationToken);

    async Task<IReadOnlyList<ExecutionTokenRecord>> ListActiveConditionalWaitTokensAsync(
        long instanceId,
        IReadOnlyCollection<int> nodeIds,
        long? onlyTokenId,
        CancellationToken cancellationToken) =>
        (await ListExecutionTokensAsync(
                instanceId,
                ExecutionTokenRecordStatuses.Active,
                cancellationToken))
            .Where(token =>
                nodeIds.Contains(token.NodeId)
                && (onlyTokenId is null || token.Id == onlyTokenId.Value)
                && BpmnFlowNodeTypes.IsConditionalCatch(token.NodeType)
                && token.WaitState is null
                && token.WaitingJobId is null)
            .OrderBy(token => token.Id)
            .ToArray();

    Task<IReadOnlyList<ExecutionTokenRecord>> ListCurrentExecutionTokensAsync(
        long instanceId,
        long representativeTokenId,
        CancellationToken cancellationToken);

    Task<ExecutionTokenRecord> AddExecutionTokenAsync(
        long instanceId,
        CurrentNodeSnapshot node,
        long? gatewayBranchId,
        int? arrivedViaFlowId,
        NodeExecutionActorRecord triggeredBy,
        CancellationToken cancellationToken,
        int automaticActivationCount = 0,
        IReadOnlyCollection<long>? automaticActivationStateIds = null);

    async Task<IReadOnlyList<ExecutionTokenRecord>> AddExecutionTokensAsync(
        long instanceId,
        IReadOnlyList<ExecutionTokenCreateRecord> creates,
        CancellationToken cancellationToken)
    {
        var tokens = new List<ExecutionTokenRecord>(creates.Count);
        foreach (var create in creates)
        {
            tokens.Add(await AddExecutionTokenAsync(
                instanceId,
                create.Node,
                create.GatewayBranchId,
                create.ArrivedViaFlowId,
                create.TriggeredBy,
                cancellationToken,
                create.AutomaticActivationCount,
                create.AutomaticActivationStateIds));
        }
        return tokens;
    }

    Task<IReadOnlyList<ExecutionTokenRecord>> AddGatewayBranchTokensAsync(
        long instanceId,
        CurrentNodeSnapshot gateway,
        long? parentBranchId,
        IReadOnlyList<long> gatewayBranchIds,
        IReadOnlyCollection<long> complexDrainStateIds,
        NodeExecutionActorRecord triggeredBy,
        CancellationToken cancellationToken,
        int automaticActivationCount = 0,
        IReadOnlyCollection<long>? automaticActivationStateIds = null);

    Task UpdateExecutionTokenAsync(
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
        IReadOnlyCollection<long>? automaticActivationStateIds = null);

    /// <summary>
    /// Fences an active token at a durable async/timer wait. The update succeeds
    /// only when the token still owns <paramref name="activationId"/> and is not
    /// already waiting on another job.
    /// </summary>
    Task<bool> SetExecutionTokenWaitAsync(
        long tokenId,
        Guid activationId,
        string waitState,
        long? waitingJobId,
        long? waitingTimerSubscriptionId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Clears an exact durable wait after the owning job has been fenced under
    /// the instance lock. A stale job receives false and must not write state.
    /// </summary>
    Task<bool> ClearExecutionTokenWaitAsync(
        long tokenId,
        Guid activationId,
        string waitState,
        long? waitingJobId,
        long? waitingTimerSubscriptionId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Updates the consecutive automatic-activation count only when the token
    /// still owns the supplied activation fence. A stale worker receives false.
    /// </summary>
    Task<bool> SetExecutionTokenAutomaticActivationCountAsync(
        long tokenId,
        Guid activationId,
        int automaticActivationCount,
        CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the Complex Gateway activation lineage only when the token
    /// still owns the supplied activation fence. A stale worker receives false.
    /// </summary>
    Task<bool> SetExecutionTokenAutomaticActivationStateIdsAsync(
        long tokenId,
        Guid activationId,
        IReadOnlyCollection<long> automaticActivationStateIds,
        CancellationToken cancellationToken);

    /// <summary>
    /// Activates the pending node execution created for asyncBefore and creates
    /// its normal user-task work item when applicable.
    /// </summary>
    Task<ExecutionTokenRecord?> ActivatePendingNodeAsync(
        long tokenId,
        Guid activationId,
        string? claimedBy,
        CancellationToken cancellationToken);

    /// <summary>
    /// Completes the current node execution without moving the token. Used by
    /// asyncAfter before the outgoing traversal is committed by a later job.
    /// </summary>
    Task<bool> CompleteCurrentNodeForWaitAsync(
        long tokenId,
        Guid activationId,
        NodeExecutionCompletionRecord completion,
        CancellationToken cancellationToken);

    Task SetExecutionTokenStatusAsync(
        long tokenId,
        string tokenStatus,
        string? terminationReason,
        NodeExecutionCompletionRecord completion,
        CancellationToken cancellationToken);

    Task SetExecutionTokensStatusAsync(
        IReadOnlyCollection<long> tokenIds,
        string tokenStatus,
        string? terminationReason,
        string completionReason,
        NodeExecutionActorRecord actor,
        CancellationToken cancellationToken);

    Task MergeExecutionTokensAsync(
        IReadOnlyCollection<long> tokenIds,
        long? exitGatewayBranchId,
        string completionReason,
        NodeExecutionActorRecord actor,
        CancellationToken cancellationToken);

    Task SetInstanceStatusAsync(
        long instanceId,
        string status,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records the root token a reactivation created, so the current run stays
    /// identifiable after retention removes the reactivation history entry.
    /// </summary>
    Task SetLastReactivationTokenAsync(
        long instanceId,
        long tokenId,
        CancellationToken cancellationToken);

    Task<GatewayExecutionRecord> AddGatewayExecutionAsync(
        long instanceId,
        int gatewayNodeId,
        string gatewayType,
        string direction,
        string? phase,
        int? cycle,
        long? parentBranchId,
        IReadOnlyList<int> selectedFlowIds,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<GatewayExecutionRecord>> ListGatewayExecutionsAsync(
        long instanceId,
        string? status,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<GatewayExecutionRecord>> ListCurrentGatewayExecutionsAsync(
        long instanceId,
        CancellationToken cancellationToken);

    Task<GatewayExecutionRecord?> GetGatewayExecutionAsync(
        long executionId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<GatewayBranchRecord>> ListGatewayBranchesAsync(
        long executionId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<GatewayBranchRecord>> ListGatewayBranchesForInstanceAsync(
        long instanceId,
        bool activeOnly,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<GatewayBranchRecord>> ListGatewayBranchesForExecutionsAsync(
        IReadOnlyCollection<long> executionIds,
        CancellationToken cancellationToken);

    Task SetGatewayExecutionStatusAsync(
        long executionId,
        string status,
        string completionReason,
        int? interruptingNodeId,
        long? interruptingTokenId,
        CancellationToken cancellationToken);

    Task SetGatewayExecutionsStatusAsync(
        IReadOnlyCollection<long> executionIds,
        string status,
        string completionReason,
        int? interruptingNodeId,
        long? interruptingTokenId,
        CancellationToken cancellationToken);

    Task SetGatewayBranchStatusAsync(
        long branchId,
        string status,
        CancellationToken cancellationToken);

    Task SetGatewayBranchesStatusAsync(
        IReadOnlyCollection<long> branchIds,
        string status,
        CancellationToken cancellationToken);

    Task<ComplexGatewayStateRecord?> GetComplexGatewayStateAsync(
        long instanceId,
        int gatewayNodeId,
        bool forUpdate,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ComplexGatewayStateRecord>> ListComplexGatewayStatesAsync(
        long instanceId,
        CancellationToken cancellationToken);

    Task<ComplexGatewayStateRecord> SaveComplexGatewayStateAsync(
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
        int? automaticActivationCount = null);

    /// <summary>
    /// Atomically reads the maximum automatic-activation count and inherited
    /// Complex Gateway lineage for all instance tokens carrying a state marker,
    /// then removes that marker from every matching token regardless of status.
    /// </summary>
    Task<AutomaticActivationStateConsumptionRecord>
        ConsumeExecutionTokenAutomaticActivationStateAsync(
        long instanceId,
        long complexGatewayStateId,
        int fallbackAutomaticActivationCount,
        CancellationToken cancellationToken);

    Task RegisterTokenAtComplexGatewayAsync(
        long tokenId,
        long? complexGatewayStateId,
        int? complexGatewayCycle,
        CancellationToken cancellationToken);

    Task AddComplexDrainMarkerAsync(
        IReadOnlyCollection<long> tokenIds,
        long complexGatewayStateId,
        CancellationToken cancellationToken);

    Task SetComplexDrainMarkersAsync(
        long tokenId,
        IReadOnlyCollection<long> complexGatewayStateIds,
        CancellationToken cancellationToken);

    Task ClearComplexDrainMarkerAsync(
        long instanceId,
        long complexGatewayStateId,
        CancellationToken cancellationToken);

    Task CancelOpenUserTasksForTokensAsync(
        IReadOnlyCollection<long> tokenIds,
        string completionReason,
        NodeExecutionActorRecord actor,
        CancellationToken cancellationToken,
        string? completionKind = null,
        string? administrativeReason = null,
        long? administrativeActionBatchId = null);

    Task CancelActiveMultiInstancesForTokensAsync(
        IReadOnlyCollection<long> tokenIds,
        string completionReason,
        NodeExecutionActorRecord actor,
        CancellationToken cancellationToken);

    Task<MultiInstanceExecutionRecord> AddMultiInstanceAsync(
        long instanceId,
        long tokenId,
        CurrentNodeSnapshot node,
        MultiInstanceModel configuration,
        IReadOnlyList<JsonElement?> items,
        IReadOnlyList<int> outcomeFlowIds,
        NodeExecutionActorRecord triggeredBy,
        CancellationToken cancellationToken);

    Task<MultiInstanceExecutionRecord?> GetActiveMultiInstanceAsync(
        long tokenId,
        bool forUpdate,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<MultiInstanceExecutionRecord>> ListMultiInstancesAsync(
        long instanceId,
        string? status,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<MultiInstanceExecutionRecord>> ListCurrentMultiInstancesAsync(
        long instanceId,
        CancellationToken cancellationToken);

    Task<MultiInstanceExecutionRecord?> GetMultiInstanceAsync(
        long executionId,
        bool forUpdate,
        CancellationToken cancellationToken);

    Task<UserTaskRecord?> GetUserTaskAsync(long taskId, bool forUpdate, CancellationToken cancellationToken);

    Task<bool> IsUserTaskVisibleAsync(
        long taskId,
        InboxVisibilityEvaluationContext visibilityContext,
        string? actingFor,
        CancellationToken cancellationToken);

    Task<bool> IsUserTaskNodeVisibleAsync(
        long instanceId,
        int nodeId,
        InboxVisibilityEvaluationContext visibilityContext,
        string? actingFor,
        CancellationToken cancellationToken);

    Task<UserTaskRecord?> GetActiveUserTaskAsync(
        long instanceId,
        bool forUpdate,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<UserTaskRecord>> ListUserTasksAsync(
        long instanceId,
        string? status,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<UserTaskRecord>> ListCurrentUserTasksAsync(
        long instanceId,
        CancellationToken cancellationToken);

    Task<PagedResult<UserTaskRecord>> ListUserTasksPageAsync(
        long instanceId,
        string? status,
        InboxVisibilityEvaluationContext visibilityContext,
        bool enforcePersonalAuthorization,
        int page,
        int pageSize,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<UserTaskRecord>> ListExecutionTasksAsync(long executionId, CancellationToken cancellationToken);

    Task<AssignmentInheritanceSourceRecord?> GetAssignmentInheritanceSourceAsync(
        long instanceId,
        int? nodeId,
        CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<long, UserTaskWorkSummaryRecord>> GetUserTaskWorkSummariesAsync(
        IReadOnlyCollection<long> instanceIds,
        CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<long, MultiInstanceProgressRecord>> GetMultiInstanceProgressAsync(
        IReadOnlyCollection<long> executionIds,
        CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<long, MultiInstanceActorStateRecord>> GetMultiInstanceActorStatesAsync(
        IReadOnlyCollection<long> executionIds,
        string actor,
        CancellationToken cancellationToken);

    Task<bool> HasCompletedMultiInstanceItemAsync(
        long executionId,
        string completedBy,
        CancellationToken cancellationToken);

    Task<long?> GetClaimedMultiInstanceItemIdAsync(
        long executionId,
        string claimedBy,
        CancellationToken cancellationToken);

    Task<long?> GetOwnedMultiInstanceItemIdAsync(
        long executionId,
        string owner,
        CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<int, int>> ListMultiInstanceFlowCountsAsync(
        long executionId,
        CancellationToken cancellationToken);

    Task CompleteMultiInstanceItemAsync(
        long taskId,
        int selectedFlowId,
        string completedBy,
        IReadOnlyList<string> completedByRoles,
        Dictionary<string, JsonElement> result,
        CancellationToken cancellationToken,
        string? actingFor = null,
        long? delegationId = null,
        string? completionKind = null,
        string? completionReason = null,
        long? administrativeActionBatchId = null,
        IReadOnlyDictionary<string, string[]>? actorClaims = null);

    Task CompleteUserTaskAsync(
        long taskId,
        int selectedFlowId,
        string completedBy,
        IReadOnlyList<string> completedByRoles,
        Dictionary<string, JsonElement> result,
        CancellationToken cancellationToken,
        string? actingFor = null,
        long? delegationId = null,
        string? completionKind = null,
        string? completionReason = null,
        long? administrativeActionBatchId = null,
        IReadOnlyDictionary<string, string[]>? actorClaims = null);

    Task CompleteAdministrativeActionBatchItemAsync(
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
        CancellationToken cancellationToken);

    Task ActivateNextMultiInstanceItemAsync(
        long executionId,
        NodeExecutionActorRecord actor,
        CancellationToken cancellationToken);

    Task CloseMultiInstanceAsync(
        long executionId,
        int winningFlowId,
        string completionReason,
        NodeExecutionActorRecord actor,
        CancellationToken cancellationToken,
        string? cancelledTaskCompletionKind = null,
        string? administrativeReason = null,
        long? administrativeActionBatchId = null);

    Task<DateTimeOffset> UpdateUserTaskClaimAsync(long taskId, string? claimedBy, CancellationToken cancellationToken);

    Task<DateTimeOffset> UpdateUserTaskAssignmentAsync(
        long taskId,
        string? assignee,
        bool requiresClaim,
        CancellationToken cancellationToken);

    Task<DateTimeOffset> TouchInstanceAsync(long id, CancellationToken cancellationToken);

    Task<IReadOnlyList<WorkflowInstanceVersionChangeRecord>> ListVersionChangesAsync(
        long instanceId,
        CancellationToken cancellationToken);

    Task<WorkflowInstanceVersionChangeRecord> ChangeInstanceWorkflowVersionAsync(
        long instanceId,
        long expectedSourceWorkflowDefinitionId,
        DateTimeOffset expectedUpdatedAt,
        long targetWorkflowDefinitionId,
        WorkflowModel targetDefinition,
        NodeExecutionActorRecord actor,
        string reason,
        CancellationToken cancellationToken);

    Task<WorkflowInstanceVersionChangeRecord> ChangeInstanceWorkflowVersionForBatchAsync(
        long instanceId,
        long expectedSourceWorkflowDefinitionId,
        DateTimeOffset expectedUpdatedAt,
        long targetWorkflowDefinitionId,
        WorkflowModel targetDefinition,
        NodeExecutionActorRecord actor,
        string reason,
        long batchId,
        long batchItemId,
        CancellationToken cancellationToken);

    Task AddVariableAsync(
        long instanceId,
        string variableName,
        int? sourceActionId,
        string? setBy,
        JsonElement value,
        CancellationToken cancellationToken,
        long? nodeExecutionId = null,
        string? actingFor = null,
        long? delegationId = null,
        long? instanceVariableUpdateAuditId = null);

    Task<IReadOnlyList<InstanceVariableRecord>> ListVariablesAsync(
        long instanceId,
        CancellationToken cancellationToken);

    Task AddHistoryAsync(
        long instanceId,
        int? actionId,
        int fromStepId,
        int toStepId,
        string? performedBy,
        Dictionary<string, JsonElement>? payload,
        string? note,
        CancellationToken cancellationToken,
        string? actingFor = null,
        long? delegationId = null,
        IReadOnlyDictionary<string, string[]>? actorClaims = null);

    Task AddTokenHistoryAsync(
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
        IReadOnlyDictionary<string, string[]>? actorClaims = null);

    Task AddMultiInstanceHistoryAsync(
        long instanceId,
        long tokenId,
        long? userTaskId,
        long executionId,
        int? itemIndex,
        int actionId,
        int fromStepId,
        int toStepId,
        string? performedBy,
        Dictionary<string, JsonElement>? payload,
        string note,
        CancellationToken cancellationToken,
        string? actingFor = null,
        long? delegationId = null,
        string? reason = null,
        long? administrativeActionBatchId = null,
        IReadOnlyList<SharedVariableWriteCorrelationDto>? sharedVariableWrites = null,
        IReadOnlyDictionary<string, string[]>? actorClaims = null);

    Task AddUserTaskActionHistoryAsync(
        long instanceId,
        long tokenId,
        long userTaskId,
        int actionId,
        int fromStepId,
        int toStepId,
        string performedBy,
        Dictionary<string, JsonElement> payload,
        CancellationToken cancellationToken,
        string? actingFor = null,
        long? delegationId = null,
        string? note = null,
        string? reason = null,
        long? administrativeActionBatchId = null,
        IReadOnlyList<SharedVariableWriteCorrelationDto>? sharedVariableWrites = null,
        IReadOnlyDictionary<string, string[]>? actorClaims = null);

    Task AddUserTaskHistoryAsync(
        long instanceId,
        long tokenId,
        long userTaskId,
        long? multiInstanceExecutionId,
        int? itemIndex,
        int nodeId,
        string performedBy,
        Dictionary<string, JsonElement> payload,
        string note,
        CancellationToken cancellationToken,
        string? actingFor = null,
        long? delegationId = null,
        IReadOnlyDictionary<string, string[]>? actorClaims = null);

    Task<IReadOnlyList<InstanceHistoryRecord>> ListHistoryAsync(
        long instanceId,
        CancellationToken cancellationToken);

    Task<long?> GetLatestNodeEntryHistoryIdAsync(
        long instanceId,
        int nodeId,
        CancellationToken cancellationToken);

    Task<long?> GetLatestTokenNodeEntryHistoryIdAsync(
        long instanceId,
        long tokenId,
        int nodeId,
        CancellationToken cancellationToken);

    Task<MessageDeliveryReceiptRecord?> GetMessageDeliveryReceiptAsync(
        long instanceId,
        string idempotencyKey,
        CancellationToken cancellationToken);

    Task AddMessageDeliveryReceiptAsync(
        MessageDeliveryReceiptRecord receipt,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<InstanceVariableVersionRecord>> LoadLatestVariableVersionsAsync(
        long instanceId,
        CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<int, SequenceFlowSummaryRecord>> ListSequenceFlowSummariesAsync(
        long instanceId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ObservedSequenceFlowRecord>> ListObservedSequenceFlowsAsync(
        long instanceId,
        CancellationToken cancellationToken);

    Task<SequenceFlowSummaryRecord> AppendSequenceFlowOccurrenceAsync(
        SequenceFlowOccurrenceWriteRecord occurrence,
        CancellationToken cancellationToken);

    Task<IdempotencyReservationRecord> ReserveIdempotencyKeyAsync(
        string workflowKey,
        string idempotencyKey,
        CancellationToken cancellationToken);

    Task BindIdempotencyKeyAsync(
        string workflowKey,
        string idempotencyKey,
        long instanceId,
        CancellationToken cancellationToken);

    Task<BusinessKeyReservationRecord> ReserveBusinessKeyAsync(
        string workflowKey,
        string businessKey,
        string uniqueness,
        CancellationToken cancellationToken);

    Task BindBusinessKeyAsync(
        string workflowKey,
        string businessKey,
        long instanceId,
        CancellationToken cancellationToken);

    Task<BusinessKeyReacquisitionRecord> ReacquireBusinessKeyAsync(
        long instanceId,
        CancellationToken cancellationToken);

    Task<BusinessKeyReacquisitionRecord> AssessBusinessKeyReacquisitionAsync(
        long instanceId,
        CancellationToken cancellationToken);
}

public interface IWorkflowSettingsRepository
{
    Task<IReadOnlyDictionary<string, JsonElement>> LoadAllAsync(CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<string, JsonElement>> LoadAllFreshAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<WorkflowSettingRecord>> ListAsync(CancellationToken cancellationToken);

    Task<WorkflowSettingRecord> CreateAsync(
        string? settingNamespace,
        string name,
        JsonElement value,
        string? description,
        CancellationToken cancellationToken);

    Task<WorkflowSettingRecord?> UpdateAsync(
        long id,
        JsonElement value,
        string? description,
        DateTimeOffset expectedUpdatedAt,
        CancellationToken cancellationToken);

    Task<bool> DeleteByIdAsync(
        long id,
        DateTimeOffset expectedUpdatedAt,
        CancellationToken cancellationToken);
}

public interface IEngineSettingsRepository
{
    Task<EngineSettingRecord?> GetByKeyAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Reads several settings at once, each matched as <see cref="GetByKeyAsync"/> matches it;
    /// a key without a row has no entry. The database repository reads them in one query.
    /// </summary>
    async Task<IReadOnlyDictionary<string, EngineSettingRecord>> GetByKeysAsync(
        IReadOnlyCollection<string> keys,
        CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, EngineSettingRecord>(StringComparer.Ordinal);
        foreach (var key in keys.Distinct(StringComparer.Ordinal))
        {
            if (await GetByKeyAsync(key, cancellationToken) is { } setting)
            {
                found[key] = setting;
            }
        }

        return found;
    }
    Task<IReadOnlyList<EngineSettingRecord>> SearchAsync(string pattern, CancellationToken cancellationToken);
    Task<EngineSettingRecord> SetAsync(string key, string value, string actor, CancellationToken cancellationToken);
    Task<bool> DeleteAsync(string key, string actor, CancellationToken cancellationToken);

    Task<IReadOnlyList<EngineSettingRecord>> ListAsync(CancellationToken cancellationToken) =>
        Task.FromException<IReadOnlyList<EngineSettingRecord>>(
            new NotSupportedException("This repository does not support settings management."));

    Task<EngineSettingRecord?> GetByIdAsync(long id, CancellationToken cancellationToken) =>
        Task.FromException<EngineSettingRecord?>(
            new NotSupportedException("This repository does not support settings management."));

    Task<EngineSettingRecord> CreateAsync(
        string? settingNamespace,
        string key,
        string value,
        string? description,
        string actor,
        CancellationToken cancellationToken) =>
        Task.FromException<EngineSettingRecord>(
            new NotSupportedException("This repository does not support settings management."));

    Task<EngineSettingRecord?> UpdateAsync(
        long id,
        string value,
        string? description,
        DateTimeOffset expectedUpdatedAt,
        string actor,
        CancellationToken cancellationToken) =>
        Task.FromException<EngineSettingRecord?>(
            new NotSupportedException("This repository does not support settings management."));

    Task<bool> DeleteByIdAsync(
        long id,
        DateTimeOffset expectedUpdatedAt,
        string actor,
        CancellationToken cancellationToken) =>
        Task.FromException<bool>(
            new NotSupportedException("This repository does not support settings management."));
}

public interface IWorkflowTransaction : IAsyncDisposable
{
    Task CommitAsync(CancellationToken cancellationToken);
}

public interface IUnitOfWork
{
    Task<IWorkflowTransaction> BeginTransactionAsync(CancellationToken cancellationToken);

    Task SaveChangesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Detaches state left in the unit of work after a rolled-back transaction.
    /// Durable job retry/incident writes must never flush workflow mutations
    /// that belonged to the failed transaction.
    /// </summary>
    void DiscardChanges();

    /// <summary>
    /// Runs <paramref name="callback"/> once the open transaction commits, and never when it
    /// rolls back, so a metric or log line describes only work that exists. Without an open
    /// transaction it runs at once. Use it for observation only, never for writes.
    /// </summary>
    void AfterCommit(Action callback) => callback();

    /// <summary>
    /// Starts a repeatable-read transaction, so that a read made of several statements sees
    /// one snapshot of the database, or returns <see langword="null"/> when a transaction is
    /// already open, which the read then shares. Commit the returned transaction when the read
    /// ends. It writes nothing, takes no lock, and never discards tracked state, so disposing it
    /// uncommitted only ends the snapshot. Without a database the default starts nothing.
    /// </summary>
    Task<IWorkflowTransaction?> BeginSnapshotReadAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IWorkflowTransaction?>(null);
}

/// <summary>
/// The database connection of a scope (PERF-01 phase 5). While it is held, every statement,
/// transaction, and snapshot read of the scope uses one connection, taken from the pool at the
/// scope's first statement, instead of a connection taken and returned around each of them,
/// with the seven statements by which the driver resets a connection each time it is taken. A
/// scope that holds it and never reaches the database takes none. Release it before anything
/// that waits on something other than the database, such as an external call, so that no
/// pooled connection waits on it; the scope then takes a connection again when it next needs
/// one. Holding and releasing are idempotent.
/// </summary>
public interface IScopeConnection
{
    Task HoldAsync(CancellationToken cancellationToken);

    Task ReleaseAsync();
}

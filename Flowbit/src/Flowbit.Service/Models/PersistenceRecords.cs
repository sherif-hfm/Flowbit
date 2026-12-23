using System.Text.Json;
using System.Text.Json.Serialization;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;

namespace Flowbit.Service.Models;

public sealed record WorkflowDefinitionRecord(
    long Id,
    string Name,
    string WorkflowKey,
    int Version,
    WorkflowModel Definition,
    bool IsPublished,
    bool IsDefault,
    DateTimeOffset CreatedAt);

public sealed record WorkflowInstanceRecord(
    long Id,
    long WorkflowDefinitionId,
    string WorkflowKey,
    string? IdempotencyKey,
    string? BusinessKey,
    string? BusinessKeyUniqueness,
    long ActiveTokenId,
    int CurrentStepId,
    long? ActiveUserTaskId,
    string Status,
    string? ClaimedBy,
    string? StartedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? FaultCode = null,
    string? FaultDescription = null,
    long? CurrentNodeExecutionId = null,
    DateTimeOffset? FinishedAt = null,
    DateTimeOffset? HistoryPrunedAt = null,
    long? LastReactivationTokenId = null,
    long? CallRootInstanceId = null,
    int CallDepth = 0);

public sealed record WorkflowInstanceVersionChangeRecord(
    long Id,
    long InstanceId,
    long SourceWorkflowDefinitionId,
    long TargetWorkflowDefinitionId,
    string? ChangedBy,
    IReadOnlyList<string> ChangedByRoles,
    string Reason,
    DateTimeOffset ChangedAt,
    long? BatchId = null,
    long? BatchItemId = null);

public sealed record ResolvedUserTaskRolePolicy(
    IReadOnlyList<string> Roles,
    IReadOnlyDictionary<int, IReadOnlyList<string>> OutgoingFlowRoles);

public sealed record UserTaskRolePolicyRecord(
    long Id,
    long InstanceId,
    long WorkflowDefinitionId,
    int NodeId,
    IReadOnlyList<string> Roles,
    IReadOnlyDictionary<int, IReadOnlyList<string>> OutgoingFlowRoles,
    DateTimeOffset CreatedAt);

// Snapshot copied onto an execution token and, for userTask nodes, its work item.
public sealed record CurrentNodeSnapshot(
    int Id,
    string Name,
    string? ExternalId,
    string Type,
    IReadOnlyList<string> Roles,
    bool RequiresClaim,
    bool RequiresAssignment,
    string? Assignee,
    bool IsMultiInstance = false,
    string? FaultCode = null,
    string? FaultDescription = null,
    bool AsyncBefore = false)
{
    public ResolvedUserTaskRolePolicy? RolePolicy { get; init; }

    /// <summary>
    /// The user task's resolved due value; a duration is counted from the
    /// creation time the repository records for the work item.
    /// </summary>
    public UserTaskDueValue? DueDate { get; init; }

    public int? Priority { get; init; }
}

public sealed record ExecutionTokenCreateRecord(
    CurrentNodeSnapshot Node,
    long? GatewayBranchId,
    int? ArrivedViaFlowId,
    NodeExecutionActorRecord TriggeredBy,
    int AutomaticActivationCount = 0,
    IReadOnlyCollection<long>? AutomaticActivationStateIds = null);

public sealed record ExecutionTokenRecord(
    long Id,
    long InstanceId,
    int NodeId,
    string NodeName,
    string? NodeExternalId,
    string NodeType,
    string? FaultCode,
    string? FaultDescription,
    string Status,
    long? GatewayBranchId,
    int? ArrivedViaFlowId,
    long? ComplexGatewayStateId,
    int? ComplexGatewayCycle,
    IReadOnlyList<long> ComplexDrainStateIds,
    string? TerminationReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    long? CurrentNodeExecutionId = null,
    Guid ActivationId = default,
    string? WaitState = null,
    long? WaitingJobId = null,
    long? WaitingTimerSubscriptionId = null,
    int AutomaticActivationCount = 0)
{
    public IReadOnlyList<long> AutomaticActivationStateIds { get; init; } = [];
    public long? WaitingMultiInstanceExecutionId { get; init; }
}

public sealed record InstanceVariableVersionRecord(
    string Name,
    JsonElement Value,
    long Version);

public sealed record NodeExecutionActorRecord(
    string? User,
    IReadOnlyList<string> Roles)
{
    public IReadOnlyDictionary<string, string[]>? AuditClaims { get; init; }
    public string? ActingFor { get; init; }
    public long? DelegationId { get; init; }
}

public sealed record NodeExecutionCompletionRecord(
    string Status,
    string CompletionReason,
    int? SelectedFlowId,
    int? ExitedViaFlowId,
    long? ExitGatewayBranchId,
    NodeExecutionActorRecord Actor,
    string? ErrorCode = null,
    string? ErrorDescription = null,
    bool HasExitGatewayBranchSnapshot = false);

public sealed record NodeExecutionRecord(
    long Id,
    long InstanceId,
    long WorkflowDefinitionId,
    long ExecutionTokenId,
    long? UserTaskId,
    long? MultiInstanceExecutionId,
    int? ItemIndex,
    int NodeId,
    string NodeName,
    string? NodeExternalId,
    string NodeType,
    string ExecutionKind,
    string Status,
    string? CompletionReason,
    long? EntryGatewayBranchId,
    long? ExitGatewayBranchId,
    int? EnteredViaFlowId,
    int? SelectedFlowId,
    int? ExitedViaFlowId,
    IReadOnlyList<string>? NodeRoles,
    string? TriggeredBy,
    IReadOnlyList<string>? TriggeredByRoles,
    string? CompletedBy,
    IReadOnlyList<string>? CompletedByRoles,
    string? ErrorCode,
    string? ErrorDescription,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt,
    bool IsCutoverSeeded)
{
    public IReadOnlyDictionary<string, string[]>? TriggeredByClaims { get; init; }
    public IReadOnlyDictionary<string, string[]>? CompletedByClaims { get; init; }
    public string? TriggeredActingFor { get; init; }
    public long? TriggeredDelegationId { get; init; }
    public string? CompletedActingFor { get; init; }
    public long? CompletedDelegationId { get; init; }
}

public sealed record WorkflowReactivationTargetVisitRecord(
    long NodeExecutionId,
    long WorkflowDefinitionId,
    long ExecutionTokenId,
    long? UserTaskId,
    long? MultiInstanceExecutionId,
    int NodeId,
    string NodeName,
    string? NodeExternalId,
    string NodeType,
    string ExecutionKind,
    string Status,
    long? EntryGatewayBranchId,
    DateTimeOffset? StartedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt);

public sealed record WorkflowReactivationRuntimeStateRecord(
    long ActiveExecutionTokenCount,
    long OpenUserTaskCount,
    long OpenNodeExecutionCount,
    long ActiveMultiInstanceExecutionCount,
    long ActiveGatewayExecutionCount,
    long ActiveGatewayBranchCount,
    long NonTerminalWorkflowJobCount,
    long OpenIncidentCount,
    long ActiveOrPausedTimerSubscriptionCount,
    long ActiveConditionalBoundarySubscriptionCount,
    IReadOnlyList<long> NonResetComplexGatewayStateIds,
    IReadOnlyList<long> RetainedComplexLineageTokenIds,
    long ActiveSignalSubscriptionCount = 0)
{
    public bool IsClean =>
        ActiveSignalSubscriptionCount == 0
        && ActiveExecutionTokenCount == 0
        && OpenUserTaskCount == 0
        && OpenNodeExecutionCount == 0
        && ActiveMultiInstanceExecutionCount == 0
        && ActiveGatewayExecutionCount == 0
        && ActiveGatewayBranchCount == 0
        && NonTerminalWorkflowJobCount == 0
        && OpenIncidentCount == 0
        && ActiveOrPausedTimerSubscriptionCount == 0
        && ActiveConditionalBoundarySubscriptionCount == 0
        && NonResetComplexGatewayStateIds.Count == 0
        && RetainedComplexLineageTokenIds.Count == 0;
}

public sealed record BusinessKeyReacquisitionRecord(
    bool Acquired,
    long? ConflictingInstanceId,
    bool ClaimMissing = false);

public sealed record GatewayExecutionRecord(
    long Id,
    long InstanceId,
    int GatewayNodeId,
    string GatewayType,
    string Direction,
    string? Phase,
    int? Cycle,
    IReadOnlyList<int> SelectedFlowIds,
    long? ParentBranchId,
    string Status,
    string? CompletionReason,
    int? InterruptingNodeId,
    long? InterruptingTokenId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt);

public sealed record GatewayBranchRecord(
    long Id,
    long ExecutionId,
    int OriginatingFlowId,
    int Ordinal,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt);

public sealed record ComplexGatewayStateRecord(
    long Id,
    long InstanceId,
    int GatewayNodeId,
    string Phase,
    int Cycle,
    IReadOnlyList<int> ContributingFlowIds,
    IReadOnlyList<int> RemainingFlowIds,
    IReadOnlyList<long> ActivationDrainStateIds,
    IReadOnlyList<long> DrainingTokenIds,
    long? ActiveExecutionId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    int AutomaticActivationCount = 0);

public sealed record AutomaticActivationStateConsumptionRecord(
    int MaximumCount,
    IReadOnlyList<long> InheritedStateIds);

public sealed record MultiInstanceExecutionRecord(
    long Id,
    long InstanceId,
    long TokenId,
    int NodeId,
    string Mode,
    string Source,
    bool OnePerActor,
    string ResultVariable,
    string Status,
    int TotalCount,
    int CompletedCount,
    int CancelledCount,
    int? WinningFlowId,
    string? CompletionReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt)
{
    public long? RolePolicyId { get; init; }
    public UserTaskRolePolicyRecord? RolePolicy { get; init; }
}

public sealed record UserTaskRecord(
    long Id,
    long InstanceId,
    long TokenId,
    int NodeId,
    string NodeName,
    string? NodeExternalId,
    IReadOnlyList<string> Roles,
    bool RequiresClaim,
    bool RequiresAssignment,
    string Status,
    string? ClaimedBy,
    long? MultiInstanceExecutionId,
    int? ItemIndex,
    JsonElement? ItemValue,
    string? Assignee,
    int? SelectedFlowId,
    Dictionary<string, JsonElement>? Result,
    string? CompletedBy,
    IReadOnlyList<string>? CompletedByRoles,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt,
    long? NodeExecutionId = null)
{
    public long? RolePolicyId { get; init; }
    public UserTaskRolePolicyRecord? RolePolicy { get; init; }
    public string? CompletedActingFor { get; init; }
    public long? CompletionDelegationId { get; init; }
    public string? CompletionKind { get; init; }
    public string? CompletionReason { get; init; }
    public long? AdministrativeActionBatchId { get; init; }
    public DateTimeOffset? DueAt { get; init; }
    public int? Priority { get; init; }

    /// <summary>
    /// Whether the stored row names an inbox-visibility condition. Null means the reader
    /// did not say, and the task must then be treated as if it may have one.
    /// </summary>
    public bool? HasInboxVisibilityCondition { get; init; }

    /// <summary>
    /// Request-local delegation metadata populated by actor-scoped repository
    /// queries. It is not part of the persisted user-task row.
    /// </summary>
    public string? ActingFor { get; init; }
    public long? DelegationId { get; init; }
}

public sealed record ManagedUserTaskRecord(
    long UserTaskId,
    long InstanceId,
    long TokenId,
    long WorkflowDefinitionId,
    string WorkflowKey,
    string WorkflowName,
    int WorkflowVersion,
    string? BusinessKey,
    int NodeId,
    string NodeName,
    string? NodeExternalId,
    IReadOnlyList<string> NodeRoles,
    bool RequiresClaim,
    bool RequiresAssignment,
    string? ClaimedBy,
    string? Assignee,
    long? MultiInstanceExecutionId,
    int? ItemIndex,
    JsonElement? ItemValue,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyDictionary<string, JsonElement>? Variables)
{
    public string Status { get; init; } = UserTaskRecordStatuses.Active;
    public long? RolePolicyId { get; init; }
    public DateTimeOffset? DueAt { get; init; }
    public int? Priority { get; init; }
}

public sealed record UserTaskWorkSummaryRecord(
    long InstanceId,
    bool IsMultiInstance,
    int ActiveCount,
    int PendingCount,
    int ClaimedCount,
    int AssignedCount,
    string? SoleClaimedBy,
    string? SoleAssignee,
    int NormalTaskCount,
    int MultiInstanceTaskCount,
    long? SoleUserTaskId);

public sealed record MultiInstanceProgressRecord(
    MultiInstanceExecutionRecord Execution,
    int ActiveCount,
    int PendingCount,
    int CancelledCount,
    IReadOnlyDictionary<int, int> FlowCounts);

public sealed record MultiInstanceActorStateRecord(
    bool HasCompleted,
    long? OwnedTaskId);

public sealed record InstanceExecutionPositionRecord(
    long TokenId,
    int NodeId,
    string NodeName,
    string? NodeExternalId,
    string NodeType,
    string Status,
    int? ArrivedViaFlowId,
    string? TerminationReason,
    long? UserTaskId,
    long? MultiInstanceExecutionId,
    Guid? ActivationId,
    string? WaitState,
    long? WaitingJobId,
    long? WaitingTimerSubscriptionId)
{
    /// <summary><c>userTask</c> for human work, the activity type for an automatic body, or null.</summary>
    public string? MultiInstanceActivityKind { get; init; }
}

public sealed record InstanceCompletionProjectionRecord(
    string Kind,
    long TokenId,
    int NodeId,
    string NodeName,
    string? NodeExternalId,
    DateTimeOffset CompletedAt);

// Compatibility projection for the existing instance-oriented API. TokenId and
// UserTaskId keep the persistence boundary ready for task/token-addressed APIs.
public sealed record InstanceListItem(
    long Id,
    long WorkflowId,
    long WorkflowDefinitionId,
    string WorkflowName,
    int WorkflowVersion,
    string? BusinessKey,
    string? BusinessKeyUniqueness,
    long TokenId,
    long? UserTaskId,
    long? MultiInstanceExecutionId,
    int? ItemIndex,
    JsonElement? ItemValue,
    string? Assignee,
    int CurrentNodeId,
    string CurrentNodeName,
    string? CurrentNodeExternalId,
    string CurrentNodeType,
    IReadOnlyList<string> CurrentNodeRoles,
    bool CurrentRequiresClaim,
    bool CurrentRequiresAssignment,
    string Status,
    string? ClaimedBy,
    string? StartedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    UserTaskWorkSummaryRecord? UserTasks,
    IReadOnlyDictionary<string, JsonElement>? Variables,
    MultiInstanceProgressRecord? MultiInstanceProgress = null,
    string? FaultCode = null,
    string? FaultDescription = null,
    IReadOnlyList<InstanceExecutionPositionRecord>? ExecutionPositions = null,
    InstanceCompletionProjectionRecord? Completion = null);

public sealed record BusinessKeyReservationRecord(bool Reserved, long? ExistingInstanceId);

public sealed record IdempotencyReservationRecord(bool Reserved, long? ExistingInstanceId);

public sealed record MessageDeliveryReceiptRecord(
    long InstanceId,
    string IdempotencyKey,
    long WaitHistoryId,
    int SourceNodeId,
    string CorrelationHeaderName,
    short ProofVersion,
    byte[] CredentialProofSalt,
    byte[] CredentialProofHash,
    byte[] EnvelopeProofSalt,
    byte[] EnvelopeProofHash,
    DateTimeOffset CreatedAt);

// Exact-match filter over an instance variable's scalar value (name = value).
public sealed record VariableFilter(string Name, string Value);

public enum SortDirection
{
    Ascending,
    Descending
}

public enum InstanceSortField
{
    Id,
    CreatedAt,
    UpdatedAt
}

public sealed record InstanceSortCriterion(
    InstanceSortField Field,
    SortDirection Direction);

/// <summary>
/// SQL visibility scope for instance-list queries. Global readers can inspect
/// every immutable workflow version; other callers see only versions whose
/// workflow-level assignment roles intersect their normalized roles.
/// </summary>
public sealed record InstanceListAuthorization(
    bool IsGlobalReader,
    IReadOnlyList<string> LowerCallerRoles)
{
    public static InstanceListAuthorization Global { get; } = new(true, []);
}

public enum InboxSortField
{
    UserTaskId,
    InstanceId,
    TaskCreatedAt,
    TaskUpdatedAt,
    InstanceCreatedAt,
    InstanceUpdatedAt,
    DueAt,
    Priority
}

public sealed record InboxSortCriterion(
    InboxSortField Field,
    SortDirection Direction);

/// <summary>
/// Immutable request snapshot used by PostgreSQL when evaluating authored
/// inbox visibility programs. FixedValues contains canonical lower-case
/// scalar sys.*, config.*, setting.*, and allowlisted claim values; row-scoped
/// instance/workflow/node/delegation values are added by the repository.
/// </summary>
public sealed record InboxVisibilityEvaluationContext(
    string User,
    IReadOnlyCollection<string> Roles,
    DateTimeOffset AsOf,
    IReadOnlyDictionary<string, JsonElement> FixedValues);

public sealed record InboxListItem(
    long InstanceId,
    long WorkflowId,
    long WorkflowDefinitionId,
    string WorkflowName,
    int WorkflowVersion,
    string? BusinessKey,
    string? BusinessKeyUniqueness,
    long TokenId,
    long UserTaskId,
    long? MultiInstanceExecutionId,
    int? ItemIndex,
    JsonElement? ItemValue,
    string? Assignee,
    int CurrentNodeId,
    string CurrentNodeName,
    string? CurrentNodeExternalId,
    string CurrentNodeType,
    IReadOnlyList<string> CurrentNodeRoles,
    bool CurrentRequiresClaim,
    bool CurrentRequiresAssignment,
    string Status,
    string? ClaimedBy,
    string? StartedBy,
    DateTimeOffset TaskCreatedAt,
    DateTimeOffset TaskUpdatedAt,
    DateTimeOffset InstanceCreatedAt,
    DateTimeOffset InstanceUpdatedAt,
    IReadOnlyDictionary<string, JsonElement>? Variables,
    MultiInstanceProgressRecord? MultiInstanceProgress = null)
{
    public long? RolePolicyId { get; init; }
    public string? ActingFor { get; init; }
    public long? DelegationId { get; init; }
    public DateTimeOffset? DueAt { get; init; }
    public int? Priority { get; init; }
}

public sealed record AssignmentInheritanceSourceRecord(
    long UserTaskId,
    int NodeId,
    string? Assignee,
    string? CompletedBy,
    string? CompletedActingFor = null);

public sealed record InstanceVariableRecord(
    long Id,
    long InstanceId,
    string VariableName,
    int? SourceActionId,
    string? SetBy,
    JsonElement Value,
    DateTimeOffset SetAt,
    long? NodeExecutionId = null,
    string? ActingFor = null,
    long? DelegationId = null,
    long? InstanceVariableUpdateAuditId = null);

public sealed record InstanceHistoryRecord(
    long Id,
    long InstanceId,
    long? TokenId,
    long? UserTaskId,
    long? MultiInstanceExecutionId,
    int? ItemIndex,
    int? ActionId,
    int FromStepId,
    int ToStepId,
    string? PerformedBy,
    Dictionary<string, JsonElement>? Payload,
    string? Note,
    DateTimeOffset PerformedAt,
    string? ActingFor = null,
    long? DelegationId = null)
{
    public IReadOnlyDictionary<string, string[]>? ActorClaims { get; init; }
    public long? AdministrativeActionBatchId { get; init; }
    public string? Reason { get; init; }
    public IReadOnlyList<SharedVariableWriteCorrelationDto> SharedVariableWrites { get; init; } = [];
}

public sealed record SequenceFlowOccurrenceWriteRecord(
    long InstanceId,
    int SequenceFlowId,
    int SourceNodeId,
    int TargetNodeId,
    long? TokenId,
    long? UserTaskId,
    long? MultiInstanceExecutionId,
    int? ItemIndex,
    string Kind,
    bool IsAction,
    bool IsTraversal,
    string? User,
    IReadOnlyList<string> UserRoles,
    Dictionary<string, JsonElement>? Values,
    DateTimeOffset OccurredAt,
    string? ActingFor = null,
    long? DelegationId = null)
{
    public SequenceFlowAdministrativeActionRecord? AdministrativeAction { get; init; }
    public IReadOnlyList<SharedVariableWriteCorrelationDto> SharedVariableWrites { get; init; } = [];
}

public sealed record SequenceFlowAdministrativeActionRecord(
    [property: JsonPropertyName("batchId")] long BatchId,
    [property: JsonPropertyName("workflowDefinitionId")] long WorkflowDefinitionId,
    [property: JsonPropertyName("actionKind")] string ActionKind,
    [property: JsonPropertyName("flowId")] int FlowId,
    [property: JsonPropertyName("boundaryNodeId")] int? BoundaryNodeId,
    [property: JsonPropertyName("timerSubscriptionId")] long? TimerSubscriptionId,
    [property: JsonPropertyName("multiInstanceMode")] string? MultiInstanceMode,
    [property: JsonPropertyName("reason")] string? Reason);

public sealed record ObservedSequenceFlowRecord(
    int FlowId,
    int SourceNodeId,
    int TargetNodeId);

public sealed record SequenceFlowEvidenceRecord(
    string? User,
    IReadOnlyList<string> UserRoles,
    DateTimeOffset OccurredAt,
    string Kind,
    Dictionary<string, JsonElement>? Values,
    string? ActingFor = null,
    long? DelegationId = null)
{
    public SequenceFlowAdministrativeActionRecord? AdministrativeAction { get; init; }
    public IReadOnlyList<SharedVariableWriteCorrelationDto> SharedVariableWrites { get; init; } = [];
}

public sealed record SequenceFlowSummaryRecord(
    long InstanceId,
    int SequenceFlowId,
    long ActionCount,
    SequenceFlowEvidenceRecord? LastAction,
    long TraversalCount,
    SequenceFlowEvidenceRecord? LastTraversal);

public sealed record EngineSettingRecord(
    long Id,
    string? Namespace,
    string Key,
    string Value,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? Description = null,
    string? CreatedBy = null,
    string? UpdatedBy = null);

public sealed record WorkflowSettingRecord(
    long Id,
    string? Namespace,
    string Name,
    JsonElement Value,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? Description = null);

public static class WorkflowInstanceStatuses
{
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";
    // Terminal status set when an instance enters an errorEndEvent (vs the
    // Completed status set by a plain endEvent). Filterable in the list/inbox.
    public const string Faulted = "faulted";
}

public static class UserTaskRecordStatuses
{
    public const string Pending = "pending";
    public const string Active = "active";
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";
}

public static class MultiInstanceRecordStatuses
{
    public const string Active = "active";
    public const string Completed = "completed";
    public const string Interrupted = "interrupted";
    public const string Cancelled = "cancelled";
}

public static class ExecutionTokenRecordStatuses
{
    public const string Active = "active";
    public const string Completed = "completed";
    public const string Faulted = "faulted";
    public const string Cancelled = "cancelled";
    public const string Merged = "merged";
}

public static class ExecutionTokenWaitStates
{
    public const string AutomaticMultiInstance = "automaticMultiInstance";
    public const string AsyncBefore = "asyncBefore";
    public const string AsyncAfter = "asyncAfter";
    public const string TimerCatch = "timerCatch";
    public const string TimerBoundary = "timerBoundary";
    public const string ConditionalWake = "conditionalWake";

    /// <summary>
    /// A call activity waiting for its callStart job. Once the child exists the token has
    /// no wait state, because no job owns the wait; it rests as a user task does.
    /// </summary>
    public const string CallStart = "callStart";
}

public static class NodeExecutionRecordKinds
{
    public const string Node = "node";
    public const string UserTaskItem = "userTaskItem";
    public const string AutomaticActivityItem = "automaticActivityItem";
}

public static class NodeExecutionRecordStatuses
{
    public const string Pending = "pending";
    public const string Active = "active";
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";
    public const string Faulted = "faulted";
    public const string Merged = "merged";
}

public static class NodeExecutionCompletionReasons
{
    public const string Normal = "normal";
    public const string UserAction = "userAction";
    public const string AdministrativeAction = "administrativeAction";
    public const string MessageDelivery = "messageDelivery";
    public const string MultiInstanceItem = "multiInstanceItem";
    public const string MultiInstanceCompleted = "multiInstanceCompleted";
    public const string MultiInstanceInterrupt = "multiInstanceInterrupt";
    public const string BoundaryCaught = "boundaryCaught";
    public const string NormalEnd = "normalEnd";
    public const string TerminateEnd = "terminateEnd";
    public const string ErrorEnd = "errorEnd";
    public const string InstanceCancelled = "instanceCancelled";
    public const string GatewayScopeCancelled = "gatewayScopeCancelled";
    public const string GatewayJoinMerged = "gatewayJoinMerged";
    public const string ParallelFork = "parallelFork";
    public const string ParallelJoin = "parallelJoin";
    public const string InclusiveSplit = "inclusiveSplit";
    public const string InclusiveMerge = "inclusiveMerge";
    public const string ComplexActivation = "complexActivation";
    public const string ComplexReset = "complexReset";
    public const string ScopedInterrupt = "scopedInterrupt";
    public const string ScopedInterruptSkipped = "scopedInterruptSkipped";
    public const string TimerFired = "timerFired";
    public const string ConditionalTriggered = "conditionalTriggered";
    public const string CallCompleted = "callCompleted";
    public const string CallFailed = "callFailed";
    // A delivered signal: a catch completes, an interrupted host is cancelled, and a
    // boundary completes when its token leaves through the boundary's flow.
    public const string SignalReceived = "signalReceived";
}

public static class InstanceHistoryNotes
{
    public const string AutomaticMultiInstanceStarted = "automaticMultiInstanceStarted";
    public const string AutomaticMultiInstanceFailed = "automaticMultiInstanceFailed";
    public const string AutomaticMultiInstanceCompleted = "automaticMultiInstanceCompleted";
    public const string ConditionalLatched = "conditionalLatched";
    public const string ConditionalTriggered = "conditionalTriggered";
    public const string InstanceReactivated = "instanceReactivated";
    public const string CallQueued = "callQueued";
    public const string CallChildStarted = "callChildStarted";
    public const string CallCompleted = "callCompleted";
    public const string CallFailed = "callFailed";
    public const string CallCancelled = "callCancelled";
    // A token entering a link throw hops to its catch (no sequence flow, no action id),
    // then leaves the catch through the catch's one outgoing flow.
    public const string LinkThrow = "linkThrow";
    public const string LinkCatch = "linkCatch";
    // A broadcast signal moved a token off a signal catch, or through a signal boundary.
    public const string SignalReceived = "signalReceived";
    // A signal throw event threw its signal and its token left through the outgoing flow,
    // or a token entering a signal end event threw its signal (a row from the end event to
    // itself). The row has no action id, so claim and assignment inheritance ignore it.
    public const string SignalThrown = "signalThrown";
    // A broadcast created the instance on a signal start event, and its first token left
    // the start event. It is also the traversal kind of that flow.
    public const string SignalStart = "signalStart";
}

public static class ExecutionTokenTerminationReasons
{
    public const string MultiInstanceFailed = "multiInstanceFailed";
    public const string NormalEnd = "normalEnd";
    public const string TerminateEnd = "terminateEnd";
    public const string ErrorEnd = "errorEnd";
    public const string InstanceCancelled = "instanceCancelled";
    public const string GatewayScopeCancelled = "gatewayScopeCancelled";
    public const string GatewayJoinMerged = "gatewayJoinMerged";
    public const string CallFailed = "callFailed";
}

public static class GatewayExecutionRecordStatuses
{
    public const string Active = "active";
    public const string Joined = "joined";
    public const string Completed = "completed";
    public const string Interrupted = "interrupted";
    public const string Cancelled = "cancelled";
}

public static class GatewayBranchRecordStatuses
{
    public const string Active = "active";
    public const string Merged = "merged";
    public const string Completed = "completed";
    public const string Interrupted = "interrupted";
    public const string Cancelled = "cancelled";
}

public static class GatewayExecutionRecordDirections
{
    public const string Split = "split";
    public const string Merge = "merge";
}

public static class ComplexGatewayStateRecordPhases
{
    public const string WaitingForStart = "waitingForStart";
    public const string WaitingForReset = "waitingForReset";
    public const string InterruptedDraining = "interruptedDraining";
}

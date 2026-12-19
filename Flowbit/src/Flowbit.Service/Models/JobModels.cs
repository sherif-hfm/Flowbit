using System.Text.Json;

namespace Flowbit.Service.Models;

public static class WorkflowJobStatuses
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string ResultReady = "resultReady";
    public const string Retry = "retry";
    public const string Completed = "completed";
    public const string Incident = "incident";
    public const string Cancelled = "cancelled";
    public const string Skipped = "skipped";

    public static readonly IReadOnlySet<string> Terminal =
        new HashSet<string>(StringComparer.Ordinal)
        {
            Completed,
            Cancelled,
            Skipped
        };
}

public static class WorkflowJobClasses
{
    public const string Control = "control";
    public const string Activity = "activity";
}

public static class WorkflowJobKinds
{
    public const string AsyncBefore = "asyncBefore";
    public const string AsyncAfter = "asyncAfter";
    public const string Timer = "timer";
    public const string TimerStart = "timerStart";
    public const string TimerBoundary = "timerBoundary";
    public const string ConditionalWake = "conditionalWake";
    public const string MultiInstanceStart = "multiInstanceStart";
    public const string MultiInstanceItem = "multiInstanceItem";
    public const string MultiInstanceDispatch = "multiInstanceDispatch";
    public const string MultiInstanceComplete = "multiInstanceComplete";

    /// <summary>Creates a call activity's child. It is owned by the parent's waiting token.</summary>
    public const string CallStart = "callStart";

    /// <summary>
    /// Delivers a child's result to its parent. It is a message sent from the child, so
    /// it belongs to the child's rows, and only processing it locks the parent.
    /// </summary>
    public const string CallResume = "callResume";

    /// <summary>
    /// Cancels the child of an abandoned call. It is a message sent from the parent, so
    /// it belongs to the parent's rows, and only processing it locks the child.
    /// </summary>
    public const string CallCancel = "callCancel";
    public const string AdministrativeBatchPrepare = "administrativeBatchPrepare";
    public const string AdministrativeBatchExecute = "administrativeBatchExecute";
    public const string InstanceVersionChangeBatchPrepare = "instanceVersionChangeBatchPrepare";
    public const string InstanceVersionChangeBatchExecute = "instanceVersionChangeBatchExecute";
    public const string InstanceVariableUpdateBatchPrepare = "instanceVariableUpdateBatchPrepare";
    public const string InstanceVariableUpdateBatchExecute = "instanceVariableUpdateBatchExecute";

    /// <summary>
    /// Delivers the pending deliveries of one signal broadcast for one workflow
    /// definition, in pages, one transaction per delivery. It names no instance or token.
    /// </summary>
    public const string SignalBroadcastDeliver = "signalBroadcastDeliver";
}

public static class WorkflowJobFailureHandling
{
    public const string BoundaryFirst = "boundaryFirst";
    public const string RetryFirst = "retryFirst";
}

public static class WorkflowJobAttemptStatuses
{
    public const string Running = "running";
    public const string ResultReady = "resultReady";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string LeaseLost = "leaseLost";
    public const string Cancelled = "cancelled";
}

public static class WorkflowIncidentStatuses
{
    public const string Open = "open";
    public const string Resolved = "resolved";
}

public static class WorkflowIncidentTypes
{
    public const string AutomaticLoopLimit = "automatic_loop_limit";

    /// <summary>
    /// A conflict in a job that still owns its work, such as a write to an archived shared key. Completing the job
    /// would strand its token, so it waits for an operator to correct the cause and retry.
    /// </summary>
    public const string JobConflict = "job_conflict";

    /// <summary>
    /// A timer start whose first due time cannot be computed, for example because its business calendar cannot count
    /// the duration. Its subscription stays paused until the incident is retried.
    /// </summary>
    public const string TimerScheduleFailed = "timer_schedule_failed";
}

public static class TimerSubscriptionStatuses
{
    public const string Active = "active";
    public const string Paused = "paused";
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";
}

public static class ConditionalBoundarySubscriptionStatuses
{
    public const string Active = "active";
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";
}

public static class TimerScheduleKinds
{
    public const string Date = "timeDate";
    public const string Duration = "timeDuration";
    public const string Cycle = "timeCycle";

    /// <summary>
    /// A timer start's cron schedule. It recurs without end: a subscription with this kind is cancelled, never completed,
    /// and the database refuses to complete one.
    /// </summary>
    public const string Cron = "cron";

    /// <summary>Whether a schedule kind fires more than once, so its late occurrences misfire rather than fire.</summary>
    public static bool IsRecurring(string? scheduleKind) =>
        scheduleKind is Cycle or Cron;
}

public sealed record WorkflowJobCreateRecord
{
    public long? InstanceId { get; init; }
    public required long WorkflowDefinitionId { get; init; }
    public required string WorkflowKey { get; init; }
    public long? TokenId { get; init; }
    public long? MultiInstanceExecutionId { get; init; }
    public long? AutomaticMultiInstanceItemId { get; init; }
    public long? MultiInstanceControlGeneration { get; init; }
    public long? UserTaskId { get; init; }
    public long? TimerSubscriptionId { get; init; }
    public long? ConditionalBoundarySubscriptionId { get; init; }
    public long? ConditionalBoundaryOccurrence { get; init; }
    public long? CallInvocationId { get; init; }
    public required Guid ActivationId { get; init; }
    public int AutomaticActivationCount { get; init; }
    public required int NodeId { get; init; }
    public required string NodeName { get; init; }
    public required string NodeType { get; init; }
    public required string Kind { get; init; }
    public required string QueueClass { get; init; }
    public required string Phase { get; init; }
    public required DateTimeOffset DueAt { get; init; }
    public int Priority { get; init; }
    public int MaxAttempts { get; init; } = 4;
    public string FailureHandling { get; init; } = WorkflowJobFailureHandling.BoundaryFirst;
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } =
        [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)];
    public JsonElement? Payload { get; init; }
    public long? SnapshotId { get; init; }
    public DateTimeOffset? ScheduledOccurrenceAt { get; init; }
}

public sealed record WorkflowJobRecord(
    long Id,
    long? InstanceId,
    long WorkflowDefinitionId,
    string WorkflowKey,
    long? TokenId,
    long? MultiInstanceExecutionId,
    long? UserTaskId,
    long? TimerSubscriptionId,
    Guid ActivationId,
    int NodeId,
    string NodeName,
    string NodeType,
    string Kind,
    string QueueClass,
    string Phase,
    string Status,
    int Priority,
    int AttemptCount,
    int MaxAttempts,
    string FailureHandling,
    IReadOnlyList<TimeSpan> RetryDelays,
    DateTimeOffset DueAt,
    DateTimeOffset? ScheduledOccurrenceAt,
    JsonElement? Payload,
    long? SnapshotId,
    string? WorkerId,
    Guid? LeaseToken,
    long LeaseGeneration,
    DateTimeOffset? LeaseExpiresAt,
    DateTimeOffset? HeartbeatAt,
    JsonElement? Result,
    JsonElement? Error,
    string? LastFailureCode,
    string? LastFailureDescription,
    DateTimeOffset? ResultReadyAt,
    long? IncidentId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    int AutomaticActivationCount = 0,
    long? ConditionalBoundarySubscriptionId = null,
    long? ConditionalBoundaryOccurrence = null,
    long? CallInvocationId = null,
    long? AutomaticMultiInstanceItemId = null,
    long? MultiInstanceControlGeneration = null,
    bool PublicationFenceRefreshRequested = false);

/// <summary>
/// One lease round. <see cref="MaxSignalShareCount"/> bounds the share jobs of split signal
/// broadcasts (EVENT-04G) the round may lease, inside <see cref="MaxActivityCount"/>; the
/// default leaves them unbounded, as before the split existed.
/// <see cref="ActivityFirstCount"/> is how many activity jobs the round takes before any control
/// job (PERF-01 phase 4): a Worker passes what it guarantees to activity jobs minus the activity
/// jobs it runs. It counts inside <see cref="MaxActivityCount"/>, and share jobs count toward it.
/// The default of 0 keeps control jobs first, which every caller that processes one job at a time
/// relies on.
/// </summary>
public sealed record WorkflowJobLeaseRequest(
    string WorkerId,
    int MaxCount,
    int MaxActivityCount,
    int MaxPerInstance,
    TimeSpan LeaseDuration,
    int MaxSignalShareCount = int.MaxValue,
    int ActivityFirstCount = 0);

public sealed record WorkflowJobLeaseRecord(
    WorkflowJobRecord Job,
    Guid LeaseToken,
    long LeaseGeneration,
    int AttemptNumber);

public sealed record WorkflowJobFence(
    long JobId,
    string WorkerId,
    Guid LeaseToken,
    long LeaseGeneration);

public sealed record WorkflowJobStageRecord(
    JsonElement? Invocation,
    IReadOnlyDictionary<string, JsonElement> Variables,
    IReadOnlyDictionary<string, long> OutputVariableVersions,
    JsonElement? FlowInfo,
    DateTimeOffset EvaluationTime,
    IReadOnlyDictionary<string, long>? SharedVariableRevisions = null,
    IReadOnlyDictionary<string, long>? SharedOutputValueVersions = null);

public sealed record WorkflowJobResultRecord(
    JsonElement? Result,
    JsonElement? Error,
    string? FailureCode,
    string? FailureDescription);

public sealed record WorkflowJobSnapshotRecord(
    long Id,
    string Kind,
    JsonElement? Invocation,
    IReadOnlyDictionary<string, JsonElement> Variables,
    IReadOnlyDictionary<string, long> OutputVariableVersions,
    JsonElement? FlowInfo,
    DateTimeOffset EvaluationTime,
    int SizeBytes,
    DateTimeOffset CreatedAt,
    IReadOnlyDictionary<string, long>? SharedVariableRevisions = null,
    IReadOnlyDictionary<string, long>? SharedOutputValueVersions = null);

public sealed record WorkflowJobAttemptRecord(
    long Id,
    long JobId,
    int AttemptNumber,
    string Status,
    string? WorkerId,
    long LeaseGeneration,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    string? FailureCode,
    string? FailureDescription);

public sealed record WorkflowIncidentRecord(
    long Id,
    long JobId,
    long? InstanceId,
    long WorkflowDefinitionId,
    string WorkflowKey,
    int NodeId,
    string NodeName,
    string Type,
    string Status,
    string Summary,
    string? Details,
    string? ResolvedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ResolvedAt,
    long? CallTargetInstanceId = null,
    long? AutomaticMultiInstanceItemId = null);

public sealed record WorkflowJobQueueStatisticsRecord(
    long RunnableDepth,
    DateTimeOffset? OldestRunnableDueAt,
    long TimerControlRunnableCount,
    long ActiveLeaseCount,
    long OpenIncidentCount,
    DateTimeOffset ObservedAt);

public sealed record WorkflowInstanceJobSummaryRecord(
    long InstanceId,
    long OpenCount,
    long QueuedCount,
    long RunningCount,
    long IncidentCount,
    DateTimeOffset? NearestDueAt);

public sealed record WorkflowJobQuery
{
    public long? InstanceId { get; init; }
    public long? WorkflowDefinitionId { get; init; }
    public string? WorkflowKey { get; init; }
    public long? TokenId { get; init; }
    public IReadOnlyList<string> Statuses { get; init; } = [];
    public IReadOnlyList<string> Kinds { get; init; } = [];
    public DateTimeOffset? DueFrom { get; init; }
    public DateTimeOffset? DueTo { get; init; }
    public string? Cursor { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
}

public sealed record WorkflowIncidentQuery
{
    public long? InstanceId { get; init; }
    public long? WorkflowDefinitionId { get; init; }
    public string? WorkflowKey { get; init; }
    public IReadOnlyList<string> Statuses { get; init; } = [];
    public IReadOnlyList<string> Types { get; init; } = [];
    public string? Cursor { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
}

public sealed record TimerSubscriptionCreateRecord
{
    public long? InstanceId { get; init; }
    public required long WorkflowDefinitionId { get; init; }
    public required string WorkflowKey { get; init; }
    public long? TokenId { get; init; }
    public required Guid ActivationId { get; init; }
    public required int TimerNodeId { get; init; }
    public required string TimerNodeName { get; init; }
    public int? AttachedToNodeId { get; init; }
    public required string ScheduleKind { get; init; }
    public required string ScheduleExpression { get; init; }

    /// <summary>The business calendar a duration was counted in; null for wall-clock schedules.</summary>
    public string? ScheduleCalendar { get; init; }

    /// <summary>The IANA time zone a cron schedule runs in; null for every other schedule kind.</summary>
    public string? ScheduleTimeZone { get; init; }

    public required bool CancelActivity { get; init; }
    public required DateTimeOffset NextDueAt { get; init; }
    public long Occurrence { get; init; }
}

public sealed record TimerSubscriptionRecord(
    long Id,
    long? InstanceId,
    long WorkflowDefinitionId,
    string WorkflowKey,
    long? TokenId,
    Guid ActivationId,
    int TimerNodeId,
    string TimerNodeName,
    int? AttachedToNodeId,
    string ScheduleKind,
    string ScheduleExpression,
    bool CancelActivity,
    string Status,
    DateTimeOffset NextDueAt,
    long Occurrence,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt)
{
    /// <summary>The business calendar a duration was counted in; null for wall-clock schedules.</summary>
    public string? ScheduleCalendar { get; init; }

    /// <summary>The IANA time zone a cron schedule runs in; null for every other schedule kind.</summary>
    public string? ScheduleTimeZone { get; init; }
}

public sealed record ConditionalBoundarySubscriptionCreateRecord
{
    public required long InstanceId { get; init; }
    public required long WorkflowDefinitionId { get; init; }
    public required string WorkflowKey { get; init; }
    public required long HostTokenId { get; init; }
    public required Guid HostActivationId { get; init; }
    public required int BoundaryNodeId { get; init; }
    public required string BoundaryNodeName { get; init; }
    public required int AttachedToNodeId { get; init; }
    public required int OutgoingFlowId { get; init; }
    public required string Condition { get; init; }
    public required string DeliveryMode { get; init; }
    public required bool CancelActivity { get; init; }
}

public sealed record ConditionalBoundarySubscriptionStateUpdateRecord(
    long SubscriptionId,
    bool ExpectedConditionTrue,
    long ExpectedOccurrence,
    bool ConditionTrue,
    long NextOccurrence,
    bool Complete);

public sealed record ConditionalBoundarySubscriptionRecord(
    long Id,
    long InstanceId,
    long WorkflowDefinitionId,
    string WorkflowKey,
    long HostTokenId,
    Guid HostActivationId,
    int BoundaryNodeId,
    string BoundaryNodeName,
    int AttachedToNodeId,
    int OutgoingFlowId,
    string Condition,
    string DeliveryMode,
    bool CancelActivity,
    bool IsConditionTrue,
    long Occurrence,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt);

public sealed record WorkflowJobCleanupResult(
    int JobsDeleted,
    int AttemptsDeleted,
    int SnapshotsDeleted,
    int IncidentsDeleted);

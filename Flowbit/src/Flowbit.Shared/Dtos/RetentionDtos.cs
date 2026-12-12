namespace Flowbit.Shared.Dtos;

public static class RetentionCategories
{
    public const string WorkflowHistory = "workflowHistory";
    public const string VariableHistory = "variableHistory";
    public const string NodeActivity = "nodeActivity";
    public const string AdministrativeAudits = "administrativeAudits";
    public const string SharedVariableHistory = "sharedVariableHistory";
    public const string CompletedJobs = "completedJobs";
    public const string ResolvedIncidents = "resolvedIncidents";
    public const string WebhookDeliveries = "webhookDeliveries";
    public const string LifecycleEvents = "lifecycleEvents";
    public const string SignalBroadcasts = "signalBroadcasts";
    public static readonly string[] All = [WorkflowHistory, VariableHistory, NodeActivity,
        AdministrativeAudits, SharedVariableHistory, CompletedJobs, ResolvedIncidents,
        WebhookDeliveries, LifecycleEvents, SignalBroadcasts];

    /// <summary>The history categories, which keep their records forever until a period is set.</summary>
    public static readonly string[] History = [WorkflowHistory, VariableHistory, NodeActivity,
        AdministrativeAudits, SharedVariableHistory];

    /// <summary>
    /// True while every history category keeps forever, so the database grows with every finished
    /// instance. The Retention page and the Worker's startup log say so.
    /// </summary>
    public static bool KeepsAllHistoryForever(IEnumerable<RetentionPolicyDto> policies) =>
        !policies.Any(policy => History.Contains(policy.Category, StringComparer.Ordinal) && policy.RetentionDays is not null);
}

/// <summary>A deployment-wide retention policy for one category.</summary>
/// <param name="Category">The category, one of <see cref="RetentionCategories.All"/>.</param>
/// <param name="RetentionDays">Whole days after which records become eligible; null keeps them forever.</param>
/// <param name="Revision">The policy's revision, which an update must name.</param>
/// <param name="UpdatedAt">When the policy last changed.</param>
/// <param name="UpdatedBy">Who last changed it; null for defaults.</param>
/// <param name="IsInitialized">False until the Worker has set an operational default.</param>
/// <param name="ProcessedThrough">For the four instance history categories, the finish time up to which retention has dealt with finished instances: history of instances finished before it is removed, except what stays protected. Null before the category's first scan, and for the other categories.</param>
public sealed record RetentionPolicyDto(string Category, int? RetentionDays, long Revision,
    DateTimeOffset UpdatedAt, string? UpdatedBy, bool IsInitialized, DateTimeOffset? ProcessedThrough = null);

public sealed record UpdateRetentionPolicyRequest(int? RetentionDays, long ExpectedRevision);

public sealed record PreviewRetentionRequest(string Category, int? RetentionDays);

public sealed record RetentionTablePreviewDto(string Table, long EligibleCount, long ProtectedCount);

public sealed record RetentionPreviewDto(string Category, DateTimeOffset? Cutoff,
    IReadOnlyList<RetentionTablePreviewDto> Tables, bool IsLowerBound, DateTimeOffset ObservedAt);

public sealed record RetentionCategoryProgressDto(string Category, DateTimeOffset? Cutoff,
    long PolicyRevision, string Status, long DeletedRows, long ProtectedRows,
    string? Message);

public sealed record RetentionRunDto(Guid Id, string Status, DateTimeOffset RequestedAt,
    string? RequestedBy, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt,
    string? Message, IReadOnlyList<RetentionCategoryProgressDto> Categories);

public sealed record RetentionStatusDto(IReadOnlyList<RetentionPolicyDto> Policies,
    RetentionRunDto? CurrentRun, RetentionRunDto? LastRun, DateTimeOffset? NextScheduledAt,
    DateTimeOffset? WorkerLastSeenAt);

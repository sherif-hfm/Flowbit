using Flowbit.Shared.Dtos;

namespace Flowbit.Service.Abstractions;

public sealed record RetentionExecutionOptions
{
    public string WorkerId { get; init; } = Environment.MachineName;
    public int BatchSize { get; init; } = 250;
    public int MaxRunnableJobs { get; init; } = 100;
    public int MaxQueueLagSeconds { get; init; } = 30;
    public int StatementTimeoutSeconds { get; init; } = 5;
    public int LockTimeoutMilliseconds { get; init; } = 500;

    /// <summary>
    /// The database work time after which a category's turn in a run ends; a run that ends with a
    /// category at its turn makes the next run due at once.
    /// </summary>
    public int CategoryTurnMilliseconds { get; init; } = 30_000;

    /// <summary>Ends a category's turn after this many batches as well. For tests; null in hosts.</summary>
    public int? MaxCategoryBatches { get; init; }
}

public sealed record RetentionTickResult(bool HasActiveRun, bool DidWork, bool IsPaused,
    long DeletedRows = 0, string? Message = null)
{
    public string? Category { get; init; }
    public IReadOnlyDictionary<string, long> DeletedByTable { get; init; } = new Dictionary<string, long>();

    /// <summary>
    /// How long the tick took, database work included. The Worker waits at least three times as
    /// long before the next batch, so retention uses at most a quarter of one session and slows
    /// down when the database does.
    /// </summary>
    public long WorkMilliseconds { get; init; }
}

public interface IRetentionRepository
{
    Task<RetentionStatusDto> GetAsync(CancellationToken cancellationToken);
    Task<RetentionPolicyDto> UpdatePolicyAsync(string category, UpdateRetentionPolicyRequest request,
        string actor, CancellationToken cancellationToken);
    Task<RetentionPreviewDto> PreviewAsync(PreviewRetentionRequest request, CancellationToken cancellationToken);
    Task<RetentionRunDto> RequestRunAsync(string actor, CancellationToken cancellationToken);
    Task InitializeAsync(int completedJobDays, int resolvedIncidentDays, CancellationToken cancellationToken);
    Task<RetentionTickResult> ProcessBatchAsync(RetentionExecutionOptions options, CancellationToken cancellationToken);
}

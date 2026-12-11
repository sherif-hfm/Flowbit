namespace Flowbit.Service.Services;

/// <summary>
/// A search ran past <see cref="Abstractions.WorkflowSearchOptions.TimeoutSeconds"/> in
/// PostgreSQL and was cancelled (PERF-01). The API answers <c>400</c> with <see cref="Code"/>.
/// </summary>
/// <remarks>
/// The message names only the limit, never a filter value, so it can be returned and logged.
/// </remarks>
public sealed class WorkflowSearchTooBroadException(int timeoutSeconds, Exception? innerException = null)
    : Exception(
        $"The search did not finish within {timeoutSeconds} second{(timeoutSeconds == 1 ? "" : "s")}. "
        + "Narrow it with more filters or a shorter time range, or try again.",
        innerException)
{
    /// <summary>The stable code of the <c>400</c> response.</summary>
    public const string Code = "search_too_broad";

    public int TimeoutSeconds { get; } = timeoutSeconds;
}

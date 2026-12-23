using Flowbit.Service.Models;
using Flowbit.Shared.Models;

namespace Flowbit.Service.Services;

/// <summary>
/// Statements the engine leaves out because a definition, node, or task cannot need them
/// (<see cref="DefinitionRuntimeFacts"/>), and the checked mode that runs each one after
/// all and fails when it would have had work.
/// </summary>
public sealed partial class WorkflowEngineService
{
    private bool VerifySkips => diagnosticsOptions?.VerifySkips == true;

    private static DefinitionRuntimeFacts FactsFor(
        WorkflowInstanceRecord instance,
        WorkflowModel definition) =>
        DefinitionRuntimeFactsCache.Get(instance.WorkflowDefinitionId, definition);

    /// <summary>
    /// Ends the waits a token owns at the node it leaves: its timer subscriptions and
    /// their jobs, and its conditional-boundary and signal subscriptions. A statement is
    /// left out when no such row can exist: the node is no timer and hosts no timer
    /// boundary, or the definition has no conditional boundary or no signal wait. The
    /// statements that run keep their order.
    /// </summary>
    private async Task CancelAttachedBoundaryWaitsAsync(
        WorkflowInstanceRecord instance,
        WorkflowModel definition,
        long tokenId,
        FlowNodeModel leftNode,
        CancellationToken cancellationToken)
    {
        var facts = FactsFor(instance, definition);
        long[] tokenIds = [tokenId];
        var ownsTimers = facts.MayOwnTimers(leftNode.Id);
        if (ownsTimers || VerifySkips)
        {
            RequireNothingSkipped(
                ownsTimers,
                await timerSubscriptions.CancelByTokenIdsAsync(instance.Id, tokenIds, cancellationToken),
                "timer subscription",
                instance,
                tokenId,
                leftNode);
        }

        if (conditionalBoundarySubscriptions is not null
            && (facts.HasConditionalBoundaries || VerifySkips))
        {
            RequireNothingSkipped(
                facts.HasConditionalBoundaries,
                await conditionalBoundarySubscriptions.CancelByTokenIdsAsync(
                    instance.Id,
                    tokenIds,
                    cancellationToken),
                "conditional-boundary subscription",
                instance,
                tokenId,
                leftNode);
        }

        if (signalSubscriptions is not null && (facts.HasSignalWaits || VerifySkips))
        {
            RequireNothingSkipped(
                facts.HasSignalWaits,
                await signalSubscriptions.CancelByTokenIdsAsync(instance.Id, tokenIds, cancellationToken),
                "signal subscription",
                instance,
                tokenId,
                leftNode);
        }

        if (ownsTimers || VerifySkips)
        {
            RequireNothingSkipped(
                ownsTimers,
                await jobs.CancelTimerJobsByTokenIdsAsync(
                    instance.Id,
                    tokenIds,
                    _processingJobId,
                    "hostCompleted",
                    cancellationToken),
                "timer job",
                instance,
                tokenId,
                leftNode);
        }
    }

    /// <summary>
    /// With <paramref name="expected"/> the statement ran for its own sake. Without it the
    /// statement ran only to check a skip, and a row it changed is a row the skip would
    /// have left behind.
    /// </summary>
    private static void RequireNothingSkipped(
        bool expected,
        int changedRows,
        string kind,
        WorkflowInstanceRecord instance,
        long tokenId,
        FlowNodeModel leftNode)
    {
        if (expected)
        {
            return;
        }

        if (changedRows != 0)
        {
            throw SkipVerification.Refuted(
                $"Skipped cancellation would have changed {changedRows} {kind} row(s): instance #{instance.Id}, "
                + $"definition #{instance.WorkflowDefinitionId}, token #{tokenId}, leaving node #{leftNode.Id} "
                + $"({leftNode.Type}).");
        }
        SkipVerification.Held();
    }

    /// <summary>
    /// Reports a read that was left out and, in the checked mode, was run after all:
    /// <paramref name="wouldHaveWorked"/> says its result would have led to work.
    /// </summary>
    private static void RequireNoSkippedWork(
        bool wouldHaveWorked,
        string read,
        WorkflowInstanceRecord instance)
    {
        if (wouldHaveWorked)
        {
            throw SkipVerification.Refuted(
                $"Skipped read of {read} would have led to work: instance #{instance.Id}, "
                + $"definition #{instance.WorkflowDefinitionId}.");
        }
        SkipVerification.Held();
    }
}

/// <summary>
/// Counts the skips the checked mode verified in this process and keeps what it refuted,
/// so a test run can show that the mode was on and what it found. Nothing reads it in
/// production.
/// </summary>
internal static class SkipVerification
{
    private const int KeptMessages = 50;
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> Messages = new();
    private static long _verified;
    private static long _violations;

    public static long Verified => Interlocked.Read(ref _verified);

    public static long Violations => Interlocked.Read(ref _violations);

    /// <summary>The first refuted skips, at most <see cref="KeptMessages"/>.</summary>
    public static IReadOnlyList<string> Refutations => Messages.ToArray();

    /// <summary>A skipped statement ran and had nothing to do.</summary>
    public static void Held() => Interlocked.Increment(ref _verified);

    /// <summary>A skipped statement ran and would have had work; the caller throws the result.</summary>
    public static SkippedStatementException Refuted(string message)
    {
        Interlocked.Increment(ref _verified);
        Interlocked.Increment(ref _violations);
        if (Messages.Count < KeptMessages)
        {
            Messages.Enqueue(message);
        }
        return new SkippedStatementException(message);
    }
}

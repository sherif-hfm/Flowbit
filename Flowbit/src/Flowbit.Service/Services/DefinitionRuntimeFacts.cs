using System.Collections.Concurrent;
using Flowbit.Shared.Models;

namespace Flowbit.Service.Services;

/// <summary>
/// What one immutable definition can never need while it runs, so the engine can leave
/// out a statement that has nothing to do (PERF-01 phase 5).
/// <para>
/// A fact is true when at least one node could need the statement. Each is built from the
/// same node test the engine applies to the rows the statement returns, so a fact that is
/// false means the statement's result could not have led to work. Two facts rely on stored
/// rows instead: a definition without a conditional boundary owns no conditional-boundary
/// subscription, and a token on a node that is not a timer and hosts no timer boundary
/// owns no timer subscription or timer job. The version-change rules for open
/// subscriptions keep both true, and <see cref="WorkflowDiagnosticsOptions.VerifySkips"/>
/// checks every skip.
/// </para>
/// </summary>
internal sealed class DefinitionRuntimeFacts
{
    private readonly HashSet<int> _timerOwners;

    public DefinitionRuntimeFacts(WorkflowModel definition)
    {
        var outgoingCounts = new Dictionary<int, int>();
        foreach (var flow in definition.SequenceFlows)
        {
            outgoingCounts[flow.SourceRef] = outgoingCounts.GetValueOrDefault(flow.SourceRef) + 1;
        }

        _timerOwners = [];
        foreach (var node in definition.FlowNodes)
        {
            HasClaimInheritance |= InheritsClaim(node);
            HasAssignmentInheritance |= InheritsAssignment(node);
            HasMultiInstanceUserTasks |= IsMultiInstanceUserTask(node);
            HasInclusiveMerges |= BpmnFlowNodeTypes.IsInclusiveGateway(node.Type)
                                  && outgoingCounts.GetValueOrDefault(node.Id) == 1;
            HasConditionalBoundaries |= BpmnFlowNodeTypes.IsConditionalBoundary(node.Type);
            if (BpmnFlowNodeTypes.IsTimer(node.Type))
            {
                // A timer event owns its own subscription, and a timer boundary also
                // marks its host, whose token owns the boundary's subscription.
                _timerOwners.Add(node.Id);
                if (BpmnFlowNodeTypes.IsTimerBoundary(node.Type) && node.AttachedToRef is int hostId)
                {
                    _timerOwners.Add(hostId);
                }
            }
        }

        HasSignalWaits = SignalEventRules.HasSignalWaits(definition);
    }

    /// <summary>Some user task inherits its claim, so routing may have a task to claim.</summary>
    public bool HasClaimInheritance { get; }

    /// <summary>Some user task inherits its assignee, so routing may have a task to assign.</summary>
    public bool HasAssignmentInheritance { get; }

    /// <summary>Some user task is multi-instance, so a token may rest on one to initialize.</summary>
    public bool HasMultiInstanceUserTasks { get; }

    /// <summary>Some inclusive gateway merges, so a token may wait at one for release.</summary>
    public bool HasInclusiveMerges { get; }

    /// <summary>The definition has a conditional boundary, so a token may own its subscription.</summary>
    public bool HasConditionalBoundaries { get; }

    /// <summary>The definition has a signal catch or boundary; see <see cref="SignalEventRules.HasSignalWaits"/>.</summary>
    public bool HasSignalWaits { get; }

    /// <summary>
    /// Whether a token on this node may own a timer subscription and its job: the node is a
    /// timer event, or a timer boundary is attached to it.
    /// </summary>
    public bool MayOwnTimers(int nodeId) => _timerOwners.Contains(nodeId);

    /// <summary>The node test of claim inheritance; the task's own state is checked beside it.</summary>
    public static bool InheritsClaim(FlowNodeModel node) =>
        BpmnFlowNodeTypes.IsUserTask(node.Type)
        && node.ClaimMode != ClaimModes.Fresh
        && !node.RequiresAssignment
        && node.MultiInstance is null;

    /// <summary>The node test of assignment inheritance; the task's own state is checked beside it.</summary>
    public static bool InheritsAssignment(FlowNodeModel node) =>
        BpmnFlowNodeTypes.IsUserTask(node.Type)
        && node.RequiresAssignment
        && node.AssignmentMode != AssignmentModes.Fresh
        && node.MultiInstance is null;

    public static bool IsMultiInstanceUserTask(FlowNodeModel node) =>
        BpmnFlowNodeTypes.IsUserTask(node.Type) && node.MultiInstance is not null;
}

/// <summary>
/// Caches <see cref="DefinitionRuntimeFacts"/> by immutable workflow definition id, beside
/// <see cref="GatewayTopologyCache"/> and with the same bounds.
/// </summary>
internal static class DefinitionRuntimeFactsCache
{
    private const int MaximumEntries = 256;
    private static readonly TimeSpan EntryLifetime = TimeSpan.FromMinutes(30);
    private static readonly ConcurrentDictionary<long, CacheEntry> Entries = new();

    public static DefinitionRuntimeFacts Get(long definitionId, WorkflowModel definition)
    {
        var now = DateTimeOffset.UtcNow;
        var entry = Entries.AddOrUpdate(
            definitionId,
            _ => new CacheEntry(new DefinitionRuntimeFacts(definition), now),
            (_, existing) => now - existing.LastAccess <= EntryLifetime
                ? existing with { LastAccess = now }
                : new CacheEntry(new DefinitionRuntimeFacts(definition), now));
        if (Entries.Count > MaximumEntries)
        {
            // Sort a snapshot; see GatewayTopologyCache, which evicts the same way.
            foreach (var stale in Entries
                         .ToArray()
                         .OrderBy(pair => pair.Value.LastAccess)
                         .Take(Entries.Count - MaximumEntries))
            {
                Entries.TryRemove(stale.Key, out _);
            }
        }
        return entry.Facts;
    }

    private sealed record CacheEntry(DefinitionRuntimeFacts Facts, DateTimeOffset LastAccess);
}

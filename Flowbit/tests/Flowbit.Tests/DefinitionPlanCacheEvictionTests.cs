using Flowbit.Service.Services;
using Flowbit.Shared.Models;
using Xunit;

namespace Flowbit.Tests;

/// <summary>
/// The per-definition caches that evict their oldest entries by sorting must survive
/// concurrent evictions. Sorting the live dictionary read its count and then copied fewer
/// entries when another thread removed some in between, leaving empty pairs whose null
/// value threw while an instance started. The ids are negative, so no real definition's
/// entry is replaced; the flood only evicts other entries, which are rebuilt on demand.
/// </summary>
public sealed class DefinitionPlanCacheEvictionTests
{
    private const int Workers = 8;
    private const int CallsPerWorker = 4_000;

    [Fact]
    public Task GatewayTopologyCacheEvictsUnderConcurrentReadsWithoutFailing() =>
        FloodAsync(-1_000_000_000L, id => GatewayTopologyCache.Get(id, Definition()));

    [Fact]
    public Task TimerExpressionPlanCacheEvictsUnderConcurrentReadsWithoutFailing() =>
        FloodAsync(-2_000_000_000L, id => TimerExpressionPlanCache.Get(id, Definition()));

    [Fact]
    public Task DefinitionRuntimeFactsCacheEvictsUnderConcurrentReadsWithoutFailing() =>
        FloodAsync(-3_000_000_000L, id => DefinitionRuntimeFactsCache.Get(id, Definition()));

    private static async Task FloodAsync(long firstId, Action<long> get)
    {
        using var start = new ManualResetEventSlim(false);
        var workers = Enumerable.Range(0, Workers)
            .Select(worker => Task.Factory.StartNew(
                () =>
                {
                    start.Wait();
                    for (var call = 0; call < CallsPerWorker; call++)
                    {
                        get(firstId - ((long)worker * CallsPerWorker) - call);
                    }
                },
                TaskCreationOptions.LongRunning))
            .ToArray();
        start.Set();
        await Task.WhenAll(workers);
    }

    private static WorkflowModel Definition() => new()
    {
        Id = "cache-eviction",
        Name = "Cache eviction",
        InitialEventId = 1,
        FlowNodes =
        [
            new FlowNodeModel { Id = 1, Name = "Start", Type = BpmnFlowNodeTypes.StartEvent },
            new FlowNodeModel { Id = 2, Name = "Done", Type = BpmnFlowNodeTypes.EndEvent }
        ],
        SequenceFlows = [new SequenceFlowModel { Id = 101, SourceRef = 1, TargetRef = 2 }]
    };
}

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Flowbit.Infrastructure.Entities;
using Flowbit.Infrastructure.Repositories;
using Flowbit.Service.Models;
using Flowbit.Service.Services;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;
using Xunit;
using Xunit.Abstractions;

namespace Flowbit.Tests;

/// <summary>
/// The node-execution page of PERF-01 phase 2: a page taken from the sorted set of all matches must
/// hold the same rows in the same order as a page taken by walking the index of the order, which is
/// what the search did before and still does past the threshold. The threshold is forced each way.
/// </summary>
[Collection(PostgresApiCollection.Name)]
public sealed class NodeExecutionPageComparisonTests(PostgresApiFixture fixture, ITestOutputHelper output)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task TheSortedSetPageAndTheIndexWalkPageReturnTheSameRows()
    {
        await using var database = await ComparisonDatabase.CreateAsync(fixture.ConnectionString, "visits");
        var seed = await SeedAsync(database);

        var comparisons = 0;
        var mismatches = new List<string>();
        foreach (var (filterName, filter) in Filters(seed))
        {
            foreach (var (sortName, sort) in Sorts())
            {
                foreach (var (page, pageSize) in new[] { (1, 7), (4, 7), (1, 1), (9, 1), (1, 50), (200, 50) })
                {
                    comparisons++;
                    var query = filter with { Sort = sort, Page = page, PageSize = pageSize };
                    var walked = await SearchAsync(database, query, threshold: 0);
                    var sorted = await SearchAsync(database, query, threshold: long.MaxValue);
                    if (walked.TotalCount != sorted.TotalCount || !walked.Ids.SequenceEqual(sorted.Ids))
                    {
                        mismatches.Add(
                            $"{filterName} / {sortName} page {page}x{pageSize}: walked {walked.TotalCount} " +
                            $"[{string.Join(", ", walked.Ids)}], sorted {sorted.TotalCount} [{string.Join(", ", sorted.Ids)}]");
                    }
                }
            }
        }

        output.WriteLine($"{comparisons} comparisons over {seed.VisitCount} visits.");
        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches.Take(20)));
    }

    private static async Task<(long TotalCount, IReadOnlyList<long> Ids)> SearchAsync(
        ComparisonDatabase database,
        NodeExecutionQuery query,
        long threshold)
    {
        await using var db = database.CreateDbContext();
        var repository = new NodeExecutionQueryRepository(db) { SortedPageThreshold = threshold };
        var page = await repository.SearchAsync(
            query,
            query.WorkflowKey == "ne-hidden"
                ? new NodeExecutionAuthorization(false, ["reader"])
                : new NodeExecutionAuthorization(true, []),
            CancellationToken.None);
        return (page.TotalCount, page.Items.Select(item => item.Id).ToList());
    }

    private static IEnumerable<(string Name, NodeExecutionQuery Query)> Filters(Seed seed)
    {
        var none = new NodeExecutionQuery
        {
            NodeTypes = [],
            Statuses = [],
            InstanceStatuses = [],
            CompletionReasons = [],
            Sort = [],
            Page = 1,
            PageSize = 50
        };
        yield return ("no filter", none);
        yield return ("completed", none with { Statuses = [NodeExecutionStatuses.Completed] });
        yield return ("active or pending", none with { Statuses = [NodeExecutionStatuses.Active, NodeExecutionStatuses.Pending] });
        // A window whose visits lie together, as copied history's do: the walk passes the rest first.
        yield return ("completed in a window", none with
        {
            Statuses = [NodeExecutionStatuses.Completed],
            CompletedFrom = Now.AddDays(-30),
            CompletedTo = Now.AddDays(-25)
        });
        yield return ("started from", none with { StartedFrom = Now.AddDays(-5) });
        yield return ("node type and reason", none with
        {
            NodeTypes = ["userTask"],
            CompletionReasons = ["normal", "userAction"]
        });
        yield return ("instance status", none with { InstanceStatuses = ["completed"] });
        yield return ("duration", none with { MinDurationMilliseconds = 60_000, MaxDurationMilliseconds = 3_600_000 });
        yield return ("instance", none with { InstanceId = seed.SomeInstanceId });
        yield return ("variable", none with { VariableFilter = Variables("""{ "amount": { "$gte": 300 } }""") });
        // A reader who sees one version through its taskAssignmentRoles, not every version.
        yield return ("visibility", none with { WorkflowKey = "ne-hidden" });
    }

    private static IEnumerable<(string Name, IReadOnlyList<NodeExecutionSortCriterion> Sort)> Sorts()
    {
        // The service appends the id when a sort lacks it, so every sort here ends with it too.
        yield return ("default", []);
        foreach (var field in Enum.GetValues<NodeExecutionSortField>().Where(field => field != NodeExecutionSortField.Id))
        {
            foreach (var direction in Enum.GetValues<SortDirection>())
            {
                yield return ($"{field} {direction}",
                [
                    new NodeExecutionSortCriterion(field, direction),
                    new NodeExecutionSortCriterion(NodeExecutionSortField.Id, direction)
                ]);
            }
        }

        yield return ("completed, started, id",
        [
            new NodeExecutionSortCriterion(NodeExecutionSortField.CompletedAt, SortDirection.Ascending),
            new NodeExecutionSortCriterion(NodeExecutionSortField.StartedAt, SortDirection.Descending),
            new NodeExecutionSortCriterion(NodeExecutionSortField.Id, SortDirection.Ascending)
        ]);
        yield return ("instance, duration, node, id",
        [
            new NodeExecutionSortCriterion(NodeExecutionSortField.InstanceId, SortDirection.Descending),
            new NodeExecutionSortCriterion(NodeExecutionSortField.Duration, SortDirection.Ascending),
            new NodeExecutionSortCriterion(NodeExecutionSortField.NodeId, SortDirection.Ascending),
            new NodeExecutionSortCriterion(NodeExecutionSortField.Id, SortDirection.Descending)
        ]);
    }

    private static VariableFilterExpression? Variables(string json)
    {
        using var document = JsonDocument.Parse(json);
        return VariableFilterParser.Parse(document.RootElement.Clone());
    }

    private static async Task<Seed> SeedAsync(ComparisonDatabase database)
    {
        var random = new Random(20261211);
        await using var db = database.CreateDbContext();
        var definitions = new[]
        {
            new WorkflowDefinitionEntity
            {
                Name = "Visits", WorkflowKey = "ne-open", Version = 1, IsPublished = true,
                Definition = new WorkflowModel { Id = "ne-open", Name = "Visits" }
            },
            new WorkflowDefinitionEntity
            {
                Name = "Hidden visits", WorkflowKey = "ne-hidden", Version = 1, IsPublished = true,
                Definition = new WorkflowModel { Id = "ne-hidden", Name = "Hidden visits", TaskAssignmentRoles = ["Reader"] }
            },
            new WorkflowDefinitionEntity
            {
                Name = "Hidden visits", WorkflowKey = "ne-hidden", Version = 2, IsPublished = true,
                Definition = new WorkflowModel { Id = "ne-hidden", Name = "Hidden visits", TaskAssignmentRoles = ["Other"] }
            }
        };
        db.WorkflowDefinitions.AddRange(definitions);
        await db.SaveChangesAsync();

        var visitCount = 0;
        long someInstanceId = 0;
        var nodeTypes = new[] { "userTask", "serviceTask", "exclusiveGateway", "startEvent" };
        for (var instanceIndex = 0; instanceIndex < 40; instanceIndex++)
        {
            var definition = definitions[instanceIndex % definitions.Length];
            var instance = new WorkflowInstanceEntity
            {
                WorkflowDefinitionId = definition.Id,
                WorkflowKey = definition.WorkflowKey,
                Status = instanceIndex % 3 == 0 ? "completed" : "running",
                CreatedAt = Now.AddDays(-40),
                UpdatedAt = Now.AddDays(-1)
            };
            db.WorkflowInstances.Add(instance);
            await db.SaveChangesAsync();
            someInstanceId = someInstanceId == 0 ? instance.Id : someInstanceId;
            var token = new ExecutionTokenEntity
            {
                InstanceId = instance.Id, NodeId = 1, NodeName = "Node 1", NodeType = "userTask",
                Status = ExecutionTokenStatuses.Active
            };
            db.ExecutionTokens.Add(token);
            await db.SaveChangesAsync();
            db.InstanceVariables.Add(new InstanceVariableEntity
            {
                InstanceId = instance.Id,
                VariableName = "amount",
                ValueJson = JsonSerializer.SerializeToDocument(instanceIndex * 37 % 600),
                SetBy = "seed",
                SetAt = Now.AddDays(-40)
            });

            for (var visitIndex = 0; visitIndex < 50; visitIndex++)
            {
                // Two thirds of the visits lie in one older stretch, so a time window holds a block of
                // neighbouring rows; times repeat on purpose, so ties fall to the id.
                var created = visitIndex % 3 == 0
                    ? Now.AddDays(-10).AddMinutes(random.Next(14_000) / 10 * 10)
                    : Now.AddDays(-31).AddMinutes(random.Next(8_000) / 10 * 10);
                var status = (random.Next(10)) switch
                {
                    0 => NodeExecutionStatuses.Pending,
                    1 or 2 => NodeExecutionStatuses.Active,
                    3 => NodeExecutionStatuses.Cancelled,
                    4 => NodeExecutionStatuses.Faulted,
                    _ => NodeExecutionStatuses.Completed
                };
                DateTimeOffset? started = status == NodeExecutionStatuses.Pending
                    ? null
                    : created.AddMinutes(random.Next(4) * 5);
                DateTimeOffset? completed = status is NodeExecutionStatuses.Pending or NodeExecutionStatuses.Active
                    ? null
                    : (started ?? created).AddMinutes(random.Next(6) * 30);
                db.NodeExecutions.Add(new NodeExecutionEntity
                {
                    InstanceId = instance.Id,
                    WorkflowDefinitionId = definition.Id,
                    ExecutionTokenId = token.Id,
                    NodeId = 1 + random.Next(5),
                    NodeName = "Node",
                    NodeType = nodeTypes[random.Next(nodeTypes.Length)],
                    ExecutionKind = NodeExecutionKinds.Node,
                    Status = status,
                    CompletionReason = status switch
                    {
                        NodeExecutionStatuses.Completed => random.Next(2) == 0 ? "normal" : "userAction",
                        NodeExecutionStatuses.Cancelled => "instanceCancelled",
                        NodeExecutionStatuses.Faulted => "errorEnd",
                        _ => null
                    },
                    CreatedAt = created,
                    StartedAt = started,
                    CompletedAt = completed,
                    UpdatedAt = completed ?? started ?? created
                });
                visitCount++;
            }

            await db.SaveChangesAsync();
        }

        await db.Database.ExecuteSqlRawAsync("ANALYZE");
        return new Seed(someInstanceId, visitCount);
    }

    private sealed record Seed(long SomeInstanceId, int VisitCount);
}

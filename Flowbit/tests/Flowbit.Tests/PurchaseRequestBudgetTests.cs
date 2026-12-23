using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Flowbit.Infrastructure.Data;
using Flowbit.Service.Services;
using Xunit;
using Xunit.Abstractions;

namespace Flowbit.Tests;

/// <summary>
/// PERF-01 phase 5: the database work of each request of the purchase-request showcase, sent exactly as the
/// lifecycle load test sends it, held to a budget. A change that adds a connection or a round trip to a
/// request fails here. A step that reaches less lowers the budgets to what it reached, in the same commit.
/// </summary>
[Collection(PostgresApiCollection.Name)]
public sealed class PurchaseRequestBudgetTests(PostgresApiFixture fixture, ITestOutputHelper output)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Measured after phase 5's step 4, which holds one connection for each request: 130 connections at 6419f6a,
    // whose counts equal the phase 5 evidence's trace, and 203 with the board vote. Step 3 turned EF's automatic
    // savepoints off, 56 round trips fewer than 538; the start keeps one savepoint for the reminder's timer
    // subscription and one for its job. Step 6 left out the statements with nothing to do, 52 round trips fewer than
    // 482 and 62 fewer than 644: the showcase has no conditional boundary, no signal wait, no inclusive merge, and no
    // inbox-visibility condition, and only its manager's task has a timer boundary. A read is held to its kind's
    // count on its path; each task action has its own budget. "flows.vote" reads a board member's multi-instance
    // item. The totals leave out the load test's two reads of the definition at its start.
    private static readonly IReadOnlyDictionary<string, Budget> PlainBudgets = new Dictionary<string, Budget>
    {
        ["start"] = new(1, 45),
        ["inboxPage"] = new(1, 6),
        ["inboxFind"] = new(1, 6),
        ["flows"] = new(1, 10),
        ["claim"] = new(1, 26),
        ["manageSearch"] = new(1, 8),
        ["assign"] = new(1, 13),
        ["detail"] = new(1, 16),
        ["approve"] = new(1, 70),
        ["budget"] = new(1, 52),
        ["supplier"] = new(1, 68),
        ["order"] = new(1, 44)
    };

    private static readonly Budget PlainTotal = new(21, 430);

    private static readonly IReadOnlyDictionary<string, Budget> BoardBudgets = new Dictionary<string, Budget>
    {
        ["start"] = new(1, 45),
        ["inboxPage"] = new(1, 6),
        ["inboxFind"] = new(1, 6),
        ["flows"] = new(1, 10),
        ["flows.vote"] = new(1, 13),
        ["claim"] = new(1, 26),
        ["manageSearch"] = new(1, 8),
        ["assign"] = new(1, 13),
        ["detail"] = new(1, 18),
        ["approve"] = new(1, 65),
        ["vote.first"] = new(1, 34),
        ["vote.second"] = new(1, 65),
        ["budget"] = new(1, 54),
        ["supplier"] = new(1, 70),
        ["order"] = new(1, 46)
    };

    private static readonly Budget BoardTotal = new(29, 582);

    [Fact]
    public async Task A_plain_purchase_request_stays_within_its_budget()
    {
        await using var run = await BudgetRun.StartAsync(fixture);
        await run.PurchaseAsync(board: false, measure: false);

        var steps = await run.PurchaseAsync(board: false, measure: true);

        Report("plain", steps);
        Assert.Equal(21, steps.Count);
        AssertWithin(steps, PlainBudgets, PlainTotal);
    }

    [Fact]
    public async Task A_purchase_request_with_the_board_vote_stays_within_its_budget()
    {
        await using var run = await BudgetRun.StartAsync(fixture);
        await run.PurchaseAsync(board: true, measure: false);

        var steps = await run.PurchaseAsync(board: true, measure: true);

        Report("board", steps);
        Assert.Equal(29, steps.Count);
        AssertWithin(steps, BoardBudgets, BoardTotal);
    }

    private void Report(string path, IReadOnlyList<Step> steps)
    {
        output.WriteLine($"Purchase request, {path} path, at this build:");
        foreach (var step in steps)
        {
            output.WriteLine($"  {step.Budget,-14} {step.Request,-48} {step.Work}");
        }
        output.WriteLine($"  {"total",-14} {"",-48} {Total(steps)}");
    }

    private static void AssertWithin(
        IReadOnlyList<Step> steps, IReadOnlyDictionary<string, Budget> budgets, Budget total)
    {
        var over = steps
            .Where(step => step.Work.Connections > budgets[step.Budget].Connections
                           || step.Work.RoundTrips > budgets[step.Budget].RoundTrips)
            .Select(step => $"{step.Budget} ({step.Request}): {step.Work}; budget {budgets[step.Budget]}")
            .ToList();
        Assert.True(over.Count == 0, "Requests over their budget:\n" + string.Join('\n', over));

        var all = Total(steps);
        Assert.True(
            all.Connections <= total.Connections && all.RoundTrips <= total.RoundTrips,
            $"The purchase request took {all}; its budget is {total}.");
    }

    private static DatabaseRoundTrips Total(IEnumerable<Step> steps) =>
        steps.Aggregate(default(DatabaseRoundTrips), (sum, step) => sum + step.Work);

    private sealed record Budget(int Connections, int RoundTrips)
    {
        public override string ToString() => $"{Connections} connections, {RoundTrips} round trips";
    }

    private sealed record Step(string Budget, string Request, DatabaseRoundTrips Work);

    private sealed record Actor(string Name, params string[] Roles);

    /// <summary>An API host on the collection's database whose AppDbContext counts its round trips.</summary>
    private sealed class BudgetRun : IAsyncDisposable
    {
        private readonly WebApplicationFactory<Program> factory;
        private readonly HttpClient client;
        private readonly DatabaseRoundTripCounter counter;
        private readonly string tag = Guid.NewGuid().ToString("N")[..8];
        private long workflowId;
        private Ids ids = null!;
        private int next;

        private BudgetRun(WebApplicationFactory<Program> factory, DatabaseRoundTripCounter counter)
        {
            this.factory = factory;
            this.counter = counter;
            client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        }

        public static async Task<BudgetRun> StartAsync(PostgresApiFixture fixture)
        {
            var counter = new DatabaseRoundTripCounter();
            var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.AddDbContext<AppDbContext>((_, options) => options.AddInterceptors(counter.Interceptors));
                // The budgets are a production host's: a run with checked skips on sends every skipped statement.
                services.AddSingleton(new WorkflowDiagnosticsOptions());
            }));
            var run = new BudgetRun(factory, counter);
            await run.PublishAsync();
            return run;
        }

        private async Task PublishAsync()
        {
            var definition = JsonNode.Parse(ExampleWorkflowData.Read("examples/showcases/01-purchase-request-approval.json"))!;
            // A family of its own, so another test's import of the showcase never shares its business keys.
            definition["id"] = $"budget-purchase-{tag}";
            var created = await SendAsync(
                new Actor("budget-admin", "admin"), HttpMethod.Post, "/api/workflows",
                new { definition, publish = true }, HttpStatusCode.Created, suppressAdmin: false);
            workflowId = created!["id"]!.GetValue<long>();
            ids = Ids.Read(created["definition"]!);
        }

        /// <summary>The load test's purchase request with browsing reads on, step by step.</summary>
        public async Task<IReadOnlyList<Step>> PurchaseAsync(bool board, bool measure)
        {
            var n = next++;
            var steps = new List<Step>();
            var requester = new Actor($"budget-requester-{tag}", "Requester");
            var manager = new Actor($"budget-manager-{tag}", "Manager");
            var finance = new Actor($"budget-finance-{tag}", "Finance");
            var lead = new Actor($"budget-lead-{tag}", "ProcurementLead");
            var buyer = new Actor($"budget-buyer-{tag}", "Buyer");

            var started = await MeasureAsync(steps, measure, "start", requester, HttpMethod.Post, "/api/instances", new
            {
                workflowId,
                startEventId = ids.Node("START_PURCHASE_REQUESTED"),
                variables = new Dictionary<string, object>
                {
                    ["requestNumber"] = $"PR-{tag}-{n}",
                    ["title"] = $"Budget test request {n}",
                    ["category"] = "software",
                    ["amount"] = board ? 25000 : 1200,
                    ["managerUser"] = manager.Name
                }
            }, HttpStatusCode.Created);
            var instanceId = started!["id"]!.GetValue<long>();

            await ActAsync(steps, measure, "approve", manager, instanceId,
                ids.Node("TASK_MANAGER_REVIEW"), ids.Flow("FLOW_MANAGER_APPROVE"), new { managerComment = "Looks fine" }, claim: false);
            if (board)
            {
                await ActAsync(steps, measure, "vote.first", new Actor($"budget-board-a-{tag}", "BoardMember"), instanceId,
                    ids.Node("TASK_BOARD_VOTE"), ids.Flow("FLOW_BOARD_APPROVE"), new { voteComment = "Approve" }, claim: false);
                await ActAsync(steps, measure, "vote.second", new Actor($"budget-board-b-{tag}", "BoardMember"), instanceId,
                    ids.Node("TASK_BOARD_VOTE"), ids.Flow("FLOW_BOARD_APPROVE"), new { voteComment = "Approve" }, claim: false);
            }

            await ActAsync(steps, measure, "budget", finance, instanceId,
                ids.Node("TASK_CONFIRM_BUDGET"), ids.Flow("FLOW_BUDGET_CONFIRMED"), new { budgetCode = "IT-2026" }, claim: true);

            var page = await MeasureAsync(steps, measure, "manageSearch", lead, HttpMethod.Post, "/api/user-tasks/manage/search",
                new { instanceId, nodeId = ids.Node("TASK_SELECT_SUPPLIER"), page = 1, pageSize = 10 });
            var item = Assert.Single(page!["items"]!.AsArray())!;
            await MeasureAsync(steps, measure, "assign", lead, HttpMethod.Post, $"/api/user-tasks/{item["userTaskId"]}/assign",
                new { actorId = buyer.Name, expectedUpdatedAt = item["updatedAt"]!.GetValue<string>(), reason = (string?)null });

            await ActAsync(steps, measure, "supplier", buyer, instanceId,
                ids.Node("TASK_SELECT_SUPPLIER"), ids.Flow("FLOW_SUPPLIER_SELECTED"), new { supplierName = "Contoso", quotedAmount = 1000 + n }, claim: false);
            var ack = await ActAsync(steps, measure, "order", buyer, instanceId,
                ids.Node("TASK_PLACE_ORDER"), ids.Flow("FLOW_ORDER_PLACED"), new { purchaseOrderNumber = $"PO-{tag}-{n}" }, claim: false);
            Assert.Equal("completed", ack!["instanceStatus"]!.GetValue<string>(), ignoreCase: true);

            await MeasureAsync(steps, measure, "detail", requester, HttpMethod.Get, $"/api/instances/{instanceId}", null);
            return steps;
        }

        private async Task<JsonNode?> ActAsync(
            List<Step> steps, bool measure, string budget, Actor actor, long instanceId, int nodeId, int flowId,
            object variables, bool claim)
        {
            await MeasureAsync(steps, measure, "inboxPage", actor, HttpMethod.Post, "/api/instances/inbox/search",
                new { page = 1, pageSize = 50 });
            var found = await MeasureAsync(steps, measure, "inboxFind", actor, HttpMethod.Post, "/api/instances/inbox/search",
                new { instanceId, page = 1, pageSize = 50 });
            var task = found!["items"]!.AsArray().First(item => item!["currentNodeId"]!.GetValue<int>() == nodeId)!;
            var taskId = task["userTaskId"]!.GetValue<long>();
            if (claim)
            {
                await MeasureAsync(steps, measure, "claim", actor, HttpMethod.Post, $"/api/user-tasks/{taskId}/claim", null);
            }
            var flows = await MeasureAsync(steps, measure, budget.StartsWith("vote.", StringComparison.Ordinal) ? "flows.vote" : "flows",
                actor, HttpMethod.Get, $"/api/user-tasks/{taskId}/flows", null);
            Assert.Contains(flows!.AsArray(), flow => flow!["id"]!.GetValue<int>() == flowId);
            return await MeasureAsync(steps, measure, budget, actor, HttpMethod.Post,
                $"/api/user-tasks/{taskId}/flows/{flowId}", new { variables });
        }

        private async Task<JsonNode?> MeasureAsync(
            List<Step> steps, bool measure, string budget, Actor actor, HttpMethod method, string path, object? body,
            HttpStatusCode expected = HttpStatusCode.OK)
        {
            counter.Reset();
            var result = await SendAsync(actor, method, path, body, expected);
            if (measure)
            {
                steps.Add(new Step(budget, $"{method} {Template(path)}", counter.Read()));
            }
            return result;
        }

        private async Task<JsonNode?> SendAsync(
            Actor actor, HttpMethod method, string path, object? body, HttpStatusCode expected, bool suppressAdmin = true)
        {
            using var request = new HttpRequestMessage(method, path);
            if (body is not null)
            {
                request.Content = JsonContent.Create(body, options: Json);
            }
            request.Headers.Add("X-Test-User", actor.Name);
            request.Headers.Add("X-Test-Roles", string.Join(',', actor.Roles));
            if (suppressAdmin)
            {
                // The load test's actors hold only their own roles.
                request.Headers.Add("X-Test-Suppress-Admin", "true");
            }
            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == expected, $"{method} {path} as {actor.Name}: {(int)response.StatusCode} {text}");
            return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
        }

        private static string Template(string path) =>
            System.Text.RegularExpressions.Regex.Replace(path, "/[0-9]+", "/{id}");

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await factory.DisposeAsync();
        }
    }

    /// <summary>Node and flow ids of the showcase, found by external id as the load test finds them.</summary>
    private sealed class Ids(Dictionary<string, int> nodes, Dictionary<string, int> flows)
    {
        public static Ids Read(JsonNode definition) => new(
            definition["flowNodes"]!.AsArray().Where(node => node!["externalId"] is not null)
                .ToDictionary(node => node!["externalId"]!.GetValue<string>(), node => node!["id"]!.GetValue<int>()),
            definition["sequenceFlows"]!.AsArray().Where(flow => flow!["externalId"] is not null)
                .ToDictionary(flow => flow!["externalId"]!.GetValue<string>(), flow => flow!["id"]!.GetValue<int>()));

        public int Node(string externalId) => nodes[externalId];

        public int Flow(string externalId) => flows[externalId];
    }
}

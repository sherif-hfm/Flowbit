// Drives business processes from the example catalog through the HTTP API and
// reports throughput, per-request latency, how late timers and signals arrive,
// and, with --database, database growth. See README.md in this folder.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

Options options;
try
{
    options = Options.Parse(args);
}
catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or IndexOutOfRangeException)
{
    Console.Error.WriteLine(ex is IndexOutOfRangeException ? "An option is missing its value." : ex.Message);
    Console.Error.WriteLine("Run with --help for the options.");
    return 2;
}

if (options.Help)
{
    Options.PrintHelp();
    return 0;
}

using var http = new HttpClient(new SocketsHttpHandler
{
    MaxConnectionsPerServer = 1024,
    PooledConnectionLifetime = TimeSpan.FromMinutes(30)
})
{
    Timeout = TimeSpan.FromMinutes(2)
};
var api = new ApiClient(http, options);
var admin = new Actor("lt-admin", ["admin"]);
var signalThrower = new Actor("lt-signal-system", ["admin"]);

if (options.PrintToken)
{
    Console.WriteLine(api.Token(admin));
    return 0;
}

if (options.Setup)
    return await SetupAsync();

LoadStub? stub;
try
{
    stub = options.StubPort is { } stubPort ? await LoadStub.StartAsync(stubPort, options.StubDelayMilliseconds) : null;
}
catch (IOException ex)
{
    return Fail($"--stub: cannot listen on 127.0.0.1:{options.StubPort}: {ex.Message}");
}

await using var stubLifetime = stub;
foreach (var (index, secret) in options.StubSecrets ?? [])
{
    try
    {
        stub!.RegisterSecret(index, secret);
    }
    catch (FormatException)
    {
        return Fail($"--stub-secret: the secret for /hooks/{index} is not a whsec_ value or base64.");
    }
}
if (options.StubOnly)
{
    stub!.ReportEachReceiver = true;
    return await RunStubOnlyAsync(stub);
}
if (options.Probe)
    return await ProbeAsync();
if (options.CheckCopies > 0)
    return await CheckCopiesAsync();
if (options.MiCommit > 0)
    return await RunMultiInstanceCommitsAsync(stub!);
if (options.Ping > 0)
    return await PingDatabaseAsync(options.Database!, options.Ping);

PurchaseIds? purchase = null;
TimerIds? timers = null;
SignalIds? signals = null;
RestIds? rest = null;
try
{
    var published = await ReadPublishedAsync();
    if (options.PurchaseUsers > 0)
        purchase = PurchaseIds.Resolve(await LoadFamilyAsync(published, Families.Purchase));
    if (options.TimerUsers > 0)
        timers = TimerIds.Resolve(
            await LoadFamilyAsync(published, Families.TimerDelay),
            await LoadFamilyAsync(published, Families.TimerReminder));
    if (options.SignalUsers > 0)
        signals = SignalIds.Resolve(
            await LoadFamilyAsync(published, Families.SignalOrders),
            await LoadFamilyAsync(published, Families.SignalRecall),
            await LoadFamilyAsync(published, Families.SignalNotices));
    if (options.RestUsers > 0)
        rest = RestIds.Resolve(
            await LoadFamilyAsync(published, Families.RestSync),
            await LoadFamilyAsync(published, Families.RestJob));
}
catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or JsonException)
{
    return Fail(ex.Message);
}

BroadcastRun? broadcast = null;
if (options.Broadcast > 0)
{
    try
    {
        broadcast = await PrepareBroadcastAsync();
    }
    catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException or JsonException)
    {
        return Fail("--broadcast: " + ex.Message);
    }
}

WebhookRun? webhooks = null;
if (options.Webhooks > 0)
{
    try
    {
        webhooks = await StartWebhooksAsync(stub!);
    }
    catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or JsonException)
    {
        return Fail("--webhooks: " + ex.Message);
    }
}

api.Stats.Clear();
var delays = new ConcurrentDictionary<string, ConcurrentBag<double>>();
var remindersExpected = 0;
var remindersFired = 0;
var remindersStillQueued = 0;
var timerFirings = 0;
var signalDeliveries = 0;
var throwRetries = 0;
var scenarios = new List<Scenario>();
if (purchase is not null)
    scenarios.Add(new Scenario("purchase", options.ParkAt switch
        {
            "manager" => "Purchase requests parked at the manager review",
            "budget" => "Purchase requests parked at the budget check",
            "budget-claimed" => "Purchase requests parked at the budget check, claimed",
            _ => "Purchase requests"
        }, options.PurchaseUsers,
        n => options.ParkAt is null ? RunPurchaseRequestAsync(purchase, n) : ParkPurchaseAsync(purchase, n)));
if (timers is not null)
    scenarios.Add(new Scenario("timer", "Timer cases", options.TimerUsers, n => RunTimerCaseAsync(timers, n)));
if (signals is not null)
    scenarios.Add(new Scenario("signal", "Signal cases", options.SignalUsers, n => RunSignalCaseAsync(signals, n)));
if (rest is not null)
    scenarios.Add(new Scenario("rest", "REST cases", options.RestUsers, n => RunRestCaseAsync(rest, n)));

Console.WriteLine("Flowbit lifecycle load test");
Console.WriteLine($"  {(options.ApiBases.Length == 1 ? "API:" : "APIs (requests rotate):"),-28}{string.Join(", ", options.ApiBases)}");
foreach (var scenario in scenarios)
    Console.WriteLine($"  {scenario.Title + ":",-28}{scenario.Users} virtual users");
if (purchase is not null && options.ParkAt is null)
    Console.WriteLine($"  {"Purchase mix:",-28}{options.BoardShare:P0} to the board vote; browsing reads {(options.Browse ? "on" : "off")}");
if (rest is not null)
    Console.WriteLine($"  {"REST mix:",-28}{options.RestMix switch { "sync" => "synchronous calls only", "job" => "Worker jobs only", _ => "half synchronous, half Worker jobs" }}" +
        $"{(options.RestMix != "sync" ? $"; {options.RestFailShare:P0} of jobs fail once" : "")}; stub answers after {options.StubDelayMilliseconds} ms");
if (webhooks is not null)
    Console.WriteLine($"  {"Webhooks:",-28}{webhooks.Subscriptions.Count} subscriptions to {webhooks.EventTypes} event types at {stub!.BaseAddress}/hooks");
if (broadcast is not null)
    Console.WriteLine($"  {"Large broadcast:",-28}one throw to {broadcast.Waits:N0} waits in {broadcast.WorkflowIds.Length} " +
        $"version{(broadcast.WorkflowIds.Length == 1 ? "" : "s")} of {broadcast.Key}");
Console.WriteLine($"  {"Limit:",-28}{(options.Cases == int.MaxValue ? "" : options.Cases.ToString("N0", CultureInfo.InvariantCulture) + " of each kind")}" +
    $"{(options.Cases != int.MaxValue && options.DurationSeconds > 0 ? ", " : "")}{(options.DurationSeconds > 0 ? $"new work for {options.DurationSeconds} s" : "")}");
Console.WriteLine($"  {"Run tag:",-28}{options.Tag}");
Console.WriteLine();

DatabaseSnapshot? before;
try
{
    before = options.Database is { } connectionString ? await DatabaseSnapshot.ReadAsync(connectionString) : null;
}
catch (Exception ex) when (ex is NpgsqlException or ArgumentException)
{
    return Fail("--database: " + ex.Message);
}

using var stopSampling = new CancellationTokenSource();
var sampler = options.Database is { } sampled ? new ActivitySampler(sampled) : null;
var sampling = sampler?.RunAsync(stopSampling.Token) ?? Task.CompletedTask;
var queueSampler = options.Database is { } queueSampled ? new QueueSampler(queueSampled) : null;
var queueSampling = queueSampler?.RunAsync(stopSampling.Token) ?? Task.CompletedTask;
var roundsBefore = options.WorkerMetrics is { } roundUrls ? await WorkerRounds.ReadAsync(http, roundUrls) : null;
stub?.ResetHookClock();

var deadline = options.DurationSeconds > 0 ? DateTime.UtcNow.AddSeconds(options.DurationSeconds) : DateTime.MaxValue;
var elapsed = Stopwatch.StartNew();
using var stopReporting = new CancellationTokenSource();
var reporter = Task.Run(async () =>
{
    var last = scenarios.ToDictionary(s => s, _ => 0);
    var lastRequests = 0L;
    var lastSeconds = 0.0;
    while (!stopReporting.IsCancellationRequested)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(15), stopReporting.Token); }
        catch (OperationCanceledException) { break; }
        var seconds = elapsed.Elapsed.TotalSeconds;
        var requests = api.Stats.Requests;
        var interval = seconds - lastSeconds;
        var parts = scenarios.Select(s =>
        {
            var done = Volatile.Read(ref s.Completed);
            var text = $"{s.Name} {done:N0} ({(done - last[s]) / interval:F2}/s)";
            last[s] = done;
            return text + (s.Failed > 0 ? $" {s.Failed} failed" : "");
        });
        if (broadcast is not null)
            parts = parts.Append($"broadcast {Volatile.Read(ref broadcast.Finished):N0} of {broadcast.Waits:N0} deliveries done");
        Console.WriteLine($"  {seconds,6:F0}s  {string.Join("  ", parts)}  {(requests - lastRequests) / interval:F1} HTTP requests/s");
        lastRequests = requests;
        lastSeconds = seconds;
    }
});

// The broadcast is thrown as the measured window opens, so the other kinds of case run while it delivers.
var following = broadcast is null ? Task.CompletedTask : FollowBroadcastAsync(broadcast);
await Task.WhenAll(scenarios
    .Select(s => s.RunAsync(deadline, options.Cases, TimeSpan.FromSeconds(options.RampSeconds), elapsed))
    .Append(following));
elapsed.Stop();
stopReporting.Cancel();
await reporter;
stopSampling.Cancel();
await sampling;
await queueSampling;
var roundsAfter = options.WorkerMetrics is { } roundUrlsAfter ? await WorkerRounds.ReadAsync(http, roundUrlsAfter) : null;

var after = options.Database is { } connection ? await DatabaseSnapshot.ReadAsync(connection) : null;
var jobs = options.Database is { } jobConnection && before is not null ? await JobSummary.ReadAsync(jobConnection, before.Now) : null;
var webhookDrain = TimeSpan.Zero;
var webhookFailures = 0L;
if (webhooks is not null)
{
    try
    {
        (webhookDrain, webhookFailures) = await FinishWebhooksAsync(webhooks, stub!);
    }
    catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or JsonException or NpgsqlException)
    {
        Console.Error.WriteLine("Webhook cleanup failed: " + ex.Message);
        webhookFailures++;
    }
}

var broadcastJobs = broadcast?.BroadcastId is { } thrownId && options.Database is { } broadcastConnection
    ? await BroadcastJob.ReadAsync(broadcastConnection, thrownId)
    : null;
PrintSummary();
return scenarios.Any(s => s.Failed > 0) || stub?.ProblemCount > 0 || webhookFailures > 0 || broadcast?.Problem is not null ? 1 : 0;

// ---------------------------------------------------------------- setup

async Task<int> SetupAsync()
{
    try
    {
        var published = await ReadPublishedAsync(includeDrafts: true);
        foreach (var family in Families.All)
        {
            if (published.TryGetValue(family.Key, out var existing))
            {
                if (!existing.Published)
                    return Fail($"{family.Key} exists but its newest version is not published; publish it or use a fresh database.");
                Console.WriteLine($"  {family.Key}: version {existing.Version} is already published (id {existing.Id}).");
                continue;
            }

            var path = Path.Combine(options.ExamplesDirectory, family.File);
            var definition = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            if (definition["id"]?.GetValue<string>() != family.Key)
                return Fail($"{path} does not define workflow '{family.Key}'.");
            var created = await api.SendAsync("setup", HttpMethod.Post, "api/workflows", admin, new { definition, publish = false });
            var id = created!["id"]!.GetValue<long>();
            await api.SendAsync("setup", HttpMethod.Post, $"api/workflows/{id}/publish", admin, null);
            Console.WriteLine($"  {family.Key}: imported and published as id {id}.");
        }

        return 0;
    }
    catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException or JsonException)
    {
        return Fail(ex.Message);
    }
}

async Task<Dictionary<string, (long Id, int Version, bool Published)>> ReadPublishedAsync(bool includeDrafts = false)
{
    var list = await api.SendAsync("setup", HttpMethod.Get, "api/workflows", admin, null);
    return list!.AsArray()
        .Where(w => includeDrafts || w!["isPublished"]?.GetValue<bool>() == true)
        .GroupBy(w => w!["workflowKey"]!.GetValue<string>())
        .ToDictionary(
            g => g.Key,
            g =>
            {
                var newest = g.OrderByDescending(w => w!["version"]!.GetValue<int>()).First()!;
                return (newest["id"]!.GetValue<long>(), newest["version"]!.GetValue<int>(), newest["isPublished"]?.GetValue<bool>() == true);
            });
}

async Task<Family> LoadFamilyAsync(Dictionary<string, (long Id, int Version, bool Published)> published, FamilyFile family)
{
    if (!published.TryGetValue(family.Key, out var entry))
        throw new InvalidOperationException($"No published '{family.Key}' workflow. Run the tool with --setup first.");
    var workflow = await api.SendAsync("setup", HttpMethod.Get, $"api/workflows/{entry.Id}", admin, null);
    return new Family(family.Key, entry.Id, entry.Version, workflow!["definition"]!);
}

// ---------------------------------------------------------------- purchase requests

async Task<long> StartPurchaseAsync(PurchaseIds ids, int n, bool board)
{
    var requester = new Actor($"lt-requester-{n % 200}", ["Requester"]);
    var amount = board ? 25000 + n % 50 * 1000 : 500 + n * 37 % 23000;
    var started = await StartInstanceAsync("purchase", requester, ids.WorkflowId, ids.StartEvent, new Dictionary<string, object>
    {
        ["requestNumber"] = $"PR-{options.Tag}-{n}",
        ["title"] = $"Load test request {n}",
        ["category"] = PurchaseIds.Categories[n % PurchaseIds.Categories.Length],
        ["amount"] = amount,
        ["managerUser"] = $"lt-manager-{n % 100}"
    });
    return started["id"]!.GetValue<long>();
}

// Leaves open work behind: a task assigned to one of 100 managers, or, after the manager's
// approval, an unclaimed budget check that every Finance user sees in one shared pool. With
// 'budget-claimed' one of ten claimants, Finance users the probes never act as, claims that check,
// so the probes' Finance user meets pool tasks another user has claimed.
async Task ParkPurchaseAsync(PurchaseIds ids, int n)
{
    var instanceId = await StartPurchaseAsync(ids, n, board: false);
    if (options.ParkAt is "budget" or "budget-claimed")
        await ActAsync("approve", new Actor($"lt-manager-{n % 100}", ["Manager"]), instanceId, ids.Review, ids.Approve,
            new { managerComment = "Parked by the load test" }, claim: false);
    if (options.ParkAt == "budget-claimed")
    {
        var claimant = new Actor($"lt-claimant-{n % 10}", ["Finance"]);
        var found = await api.SendAsync("purchase.inboxFind", HttpMethod.Post, "api/instances/inbox/search", claimant,
            new { instanceId, page = 1, pageSize = 50 });
        var task = found!["items"]!.AsArray().FirstOrDefault(t => t!["currentNodeId"]!.GetValue<int>() == ids.ConfirmBudget)
            ?? throw new InvalidOperationException($"claim: {claimant.Name} has no budget check on instance {instanceId}");
        await api.SendAsync("purchase.claim", HttpMethod.Post, $"api/user-tasks/{task["userTaskId"]}/claim", claimant, null, write: true);
    }
}

async Task RunPurchaseRequestAsync(PurchaseIds ids, int n)
{
    var manager = new Actor($"lt-manager-{n % 100}", ["Manager"]);
    var finance = new Actor($"lt-finance-{n % 10}", ["Finance"]);
    var lead = new Actor($"lt-lead-{n % 3}", ["ProcurementLead"]);
    var buyer = new Actor($"lt-buyer-{n % 40}", ["Buyer"]);
    // 61 shares no factor with 100, so every 100 consecutive requests hold the same share, spread out.
    var board = n * 61 % 100 < (int)Math.Round(options.BoardShare * 100);
    var instanceId = await StartPurchaseAsync(ids, n, board);

    await ActAsync("approve", manager, instanceId, ids.Review, ids.Approve, new { managerComment = "Looks fine" }, claim: false);
    if (board)
    {
        // Two different board members, because the vote allows one item per actor.
        var first = n % 7;
        var second = (first + 1 + n % 6) % 7;
        await ActAsync("vote", new Actor($"lt-board-{first}", ["BoardMember"]), instanceId, ids.BoardVote, ids.BoardApprove, new { voteComment = "Approve" }, claim: false);
        await ActAsync("vote", new Actor($"lt-board-{second}", ["BoardMember"]), instanceId, ids.BoardVote, ids.BoardApprove, new { voteComment = "Approve" }, claim: false);
    }

    await ActAsync("budget", finance, instanceId, ids.ConfirmBudget, ids.BudgetConfirmed, new { budgetCode = "IT-2026" }, claim: true);

    var page = await api.SendAsync("purchase.manageSearch", HttpMethod.Post, "api/user-tasks/manage/search", lead,
        new { instanceId, nodeId = ids.SelectSupplier, page = 1, pageSize = 10 });
    var item = page!["items"]!.AsArray().SingleOrDefault()
        ?? throw new InvalidOperationException($"manageSearch: no Select Supplier task on instance {instanceId}");
    await api.SendAsync("purchase.assign", HttpMethod.Post, $"api/user-tasks/{item["userTaskId"]}/assign", lead,
        new { actorId = buyer.Name, expectedUpdatedAt = item["updatedAt"]!.GetValue<string>(), reason = (string?)null }, write: true);

    await ActAsync("supplier", buyer, instanceId, ids.SelectSupplier, ids.SupplierSelected, new { supplierName = "Contoso", quotedAmount = 1000 + n % 9000 }, claim: false);
    var ack = await ActAsync("order", buyer, instanceId, ids.PlaceOrder, ids.OrderPlaced, new { purchaseOrderNumber = $"PO-{n}" }, claim: false);
    ExpectCompleted(ack, instanceId, "order");

    if (options.Browse)
        await api.SendAsync("purchase.detail", HttpMethod.Get, $"api/instances/{instanceId}", new Actor($"lt-requester-{n % 200}", ["Requester"]), null);
}

async Task<JsonNode?> ActAsync(string op, Actor actor, long instanceId, int nodeId, int flowId, object variables, bool claim)
{
    if (options.Browse)
        await api.SendAsync("purchase.inboxPage", HttpMethod.Post, "api/instances/inbox/search", actor, new { page = 1, pageSize = 50 });
    var found = await api.SendAsync("purchase.inboxFind", HttpMethod.Post, "api/instances/inbox/search", actor, new { instanceId, page = 1, pageSize = 50 });
    var task = found!["items"]!.AsArray().FirstOrDefault(t => t!["currentNodeId"]!.GetValue<int>() == nodeId)
        ?? throw new InvalidOperationException($"{op}: {actor.Name} has no inbox item at node {nodeId} on instance {instanceId}");
    var taskId = task["userTaskId"]!.GetValue<long>();
    if (claim)
        await api.SendAsync("purchase.claim", HttpMethod.Post, $"api/user-tasks/{taskId}/claim", actor, null, write: true);
    return await CompleteTaskAsync("purchase", op, actor, taskId, flowId, variables);
}

// ---------------------------------------------------------------- timers

async Task RunTimerCaseAsync(TimerIds ids, int n)
{
    var clerk = new Actor($"lt-clerk-{n % 50}", []);
    switch (n % 4)
    {
        case 0:
        case 1:
        {
            // An intermediate timer: the instance waits 30 seconds, then opens a task.
            var started = await StartInstanceAsync("timer", clerk, ids.DelayWorkflowId, ids.DelayStart, null);
            var instanceId = started["id"]!.GetValue<long>();
            await Task.Delay(TimeSpan.FromSeconds(30));
            var task = await WaitForTaskAsync("timer", clerk, new { instanceId, page = 1, pageSize = 50 }, ids.DelayTask, "30-second timer");
            RecordDelay(DelayKinds.TimerWait, task.CreatedAt - ReadTime(started["createdAt"]) - TimeSpan.FromSeconds(30));
            Interlocked.Increment(ref timerFirings);
            ExpectCompleted(await CompleteTaskAsync("timer", "finish", clerk, task.TaskId, ids.DelayFinish, new { }), instanceId, "timer wait");
            break;
        }
        case 2:
        {
            // A task with three reminders 15 seconds apart, approved before its one-minute deadline.
            var started = await StartInstanceAsync("timer", clerk, ids.ReminderWorkflowId, ids.ReminderStart, null);
            var instanceId = started["id"]!.GetValue<long>();
            await Task.Delay(TimeSpan.FromSeconds(52));
            var task = await WaitForTaskAsync("timer", clerk, new { instanceId, page = 1, pageSize = 50 }, ids.ApproveTask, "approval");
            ExpectCompletedOrReminding(await CompleteTaskAsync("timer", "approve", clerk, task.TaskId, ids.Approve, new { }), instanceId, "approval");
            await CountRemindersAsync(instanceId);
            break;
        }
        default:
        {
            // The same task left alone: after three reminders the deadline cancels it and escalates.
            var started = await StartInstanceAsync("timer", clerk, ids.ReminderWorkflowId, ids.ReminderStart, null);
            var instanceId = started["id"]!.GetValue<long>();
            await Task.Delay(TimeSpan.FromSeconds(60));
            var task = await WaitForTaskAsync("timer", clerk, new { instanceId, page = 1, pageSize = 50 }, ids.EscalatedTask, "one-minute deadline");
            RecordDelay(DelayKinds.Deadline, task.CreatedAt - ReadTime(started["createdAt"]) - TimeSpan.FromMinutes(1));
            Interlocked.Increment(ref timerFirings);
            ExpectCompletedOrReminding(await CompleteTaskAsync("timer", "escalated", clerk, task.TaskId, ids.CompleteEscalated, new { }), instanceId, "escalation");
            await CountRemindersAsync(instanceId);
            break;
        }
    }
}

// A reminder's branch runs its script as a Worker job, so when the Worker is behind, the
// instance can still be running after its task closes; it completes once those jobs run.
void ExpectCompletedOrReminding(JsonNode? ack, long instanceId, string what)
{
    var status = ack?["instanceStatus"]?.ToString();
    if (string.Equals(status, "running", StringComparison.OrdinalIgnoreCase))
        Interlocked.Increment(ref remindersStillQueued);
    else
        ExpectCompleted(ack, instanceId, what);
}

async Task CountRemindersAsync(long instanceId)
{
    // The instance search shows other people's instances only to a workflow administrator.
    var page = await api.SendAsync("timer.variables", HttpMethod.Post, "api/instances/search", admin,
        new { instanceId, includeVariables = true, page = 1, pageSize = 1 });
    var instance = page!["items"]!.AsArray().SingleOrDefault()
        ?? throw new InvalidOperationException($"reminders: instance {instanceId} is not in the instance search");
    var count = instance["variables"]?["remindersSent"]?.GetValue<int>() ?? 0;
    Interlocked.Add(ref remindersExpected, 3);
    Interlocked.Add(ref remindersFired, count);
    Interlocked.Add(ref timerFirings, count);
}

// ---------------------------------------------------------------- signals

async Task RunSignalCaseAsync(SignalIds ids, int n)
{
    var clerk = new Actor($"lt-warehouse-{n % 20}", []);
    var orderNumber = $"ORD-{options.Tag}-{n}";
    var order = await StartInstanceAsync("signal", clerk, ids.OrdersWorkflowId, ids.OrderStart, new { orderNumber });
    var orderId = order["id"]!.GetValue<long>();

    // An API throw to one order by business key; its non-interrupting boundary opens a branch.
    var price = await ThrowAsync(new { name = "warehouse.price-update", workflowKey = ids.OrdersKey, businessKey = orderNumber, payload = new { unitPrice = 10 + n % 90 } });
    var invoice = await WaitForTaskAsync("signal", clerk, new { instanceId = orderId, page = 1, pageSize = 50 }, ids.InvoiceTask, "price update");
    RecordDelay(DelayKinds.ApiThrow, invoice.CreatedAt - ReadTime(price["createdAt"]));
    Interlocked.Increment(ref signalDeliveries);
    await CompleteTaskAsync("signal", "invoice", clerk, invoice.TaskId, ids.InvoiceUpdated, new { });

    // A signal end event in another workflow interrupts the order through its other boundary.
    var decision = await StartInstanceAsync("signal", clerk, ids.RecallWorkflowId, ids.RecallStart, new { orderNumber });
    var decisionId = decision["id"]!.GetValue<long>();
    var decide = await WaitForTaskAsync("signal", clerk, new { instanceId = decisionId, page = 1, pageSize = 50 }, ids.DecideTask, "recall decision");
    var decided = await CompleteTaskAsync("signal", "recall", clerk, decide.TaskId, ids.Recall, new { recallReason = "Supplier recall notice" });
    ExpectCompleted(decided, decisionId, "recall decision");
    var stop = await WaitForTaskAsync("signal", clerk, new { instanceId = orderId, page = 1, pageSize = 50 }, ids.StopTask, "recall");
    RecordDelay(DelayKinds.EndEvent, stop.CreatedAt - ReadTime(decided!["updatedAt"]));
    Interlocked.Increment(ref signalDeliveries);
    ExpectCompleted(await CompleteTaskAsync("signal", "stop", clerk, stop.TaskId, ids.Stopped, new { }), orderId, "stopped order");

    // A throw to a family whose signal start event begins a new instance.
    var recallNumber = $"RC-{options.Tag}-{n}";
    var announced = await ThrowAsync(new { name = "warehouse.recall-announced", workflowKey = ids.NoticesKey, payload = new { recallNumber, product = new { name = "Widget" }, reason = "Load test" } });
    var notice = await WaitForTaskAsync("signal", clerk, new { workflowKey = ids.NoticesKey, businessKey = recallNumber, page = 1, pageSize = 50 }, ids.NoticeTask, "signal start");
    RecordDelay(DelayKinds.Start, notice.CreatedAt - ReadTime(announced["createdAt"]));
    Interlocked.Increment(ref signalDeliveries);
    var sent = await CompleteTaskAsync("signal", "notice", clerk, notice.TaskId, ids.SendNotice, new { });
    ExpectCompleted(sent, sent!["instanceId"]!.GetValue<long>(), "notice");
}

async Task<JsonNode> ThrowAsync(object request)
{
    for (var attempt = 1; ; attempt++)
    {
        try
        {
            return (await api.SendAsync("signal.throw", HttpMethod.Post, "api/signal-broadcasts", signalThrower, request, write: true))!;
        }
        catch (ApiException ex) when (ex.Status == 409 && ex.Body.Contains("still delivering", StringComparison.Ordinal) && attempt < 240)
        {
            // The API refuses a throw while Signals.MaxOpenBroadcasts broadcasts are delivering.
            Interlocked.Increment(ref throwRetries);
            await Task.Delay(250);
        }
    }
}

// ---------------------------------------------------------------- large broadcast

// Publishes signal Example 01 under a family of its own in the chosen number of versions and
// starts the waiting claims, before the measured window opens. Each version gets its own
// delivery jobs, so versions show what several jobs for one broadcast deliver.
async Task<BroadcastRun> PrepareBroadcastAsync()
{
    var key = $"lt-broadcast-{options.Tag}";
    var path = Path.Combine(options.ExamplesDirectory, BroadcastIds.File);
    var definition = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
    if (definition["id"]?.GetValue<string>() != BroadcastIds.ExampleKey)
        throw new InvalidOperationException($"{path} does not define workflow '{BroadcastIds.ExampleKey}'.");
    definition["id"] = key;
    definition["name"] = $"Load test broadcast {options.Tag}";
    var family = new Family(key, 0, 1, definition);
    var start = family.Node("START_CLAIM");
    family.Node("SIGNAL_POLICY_CHANGED");

    var workflowIds = new List<long>();
    var created = await api.SendAsync("setup", HttpMethod.Post, "api/workflows", admin, new { definition, publish = true });
    workflowIds.Add(created!["id"]!.GetValue<long>());
    while (workflowIds.Count < options.BroadcastVersions)
    {
        var next = await api.SendAsync("setup", HttpMethod.Put, $"api/workflows/{workflowIds[^1]}", admin, new { definition, publish = true });
        workflowIds.Add(next!["id"]!.GetValue<long>());
    }

    Console.WriteLine($"Starting {options.Broadcast:N0} waiting claims in {workflowIds.Count} version{(workflowIds.Count == 1 ? "" : "s")} of {key} " +
        $"(definitions {string.Join(", ", workflowIds)}) with {options.BroadcastUsers} users...");
    var clerk = new Actor("lt-claims-clerk", []);
    var watch = Stopwatch.StartNew();
    var nextCase = -1;
    var startedCount = 0;
    using var stopProgress = new CancellationTokenSource();
    var progress = Task.Run(async () =>
    {
        while (!stopProgress.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(15), stopProgress.Token); }
            catch (OperationCanceledException) { break; }
            var done = Volatile.Read(ref startedCount);
            Console.WriteLine($"  {watch.Elapsed.TotalSeconds,6:F0}s  {done:N0} started ({done / watch.Elapsed.TotalSeconds:F1}/s)");
        }
    });
    await Task.WhenAll(Enumerable.Range(0, options.BroadcastUsers).Select(async _ =>
    {
        while (true)
        {
            var n = Interlocked.Increment(ref nextCase);
            if (n >= options.Broadcast) return;
            var started = await StartInstanceAsync("setup", clerk, workflowIds[n % workflowIds.Count], start, new { claimNumber = $"CL-{options.Tag}-{n}" });
            if (!string.Equals(started["status"]?.ToString(), "running", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"claim {n} is '{started["status"]}', not waiting for the signal.");
            Interlocked.Increment(ref startedCount);
        }
    }));
    stopProgress.Cancel();
    await progress;
    Console.WriteLine($"  Started {startedCount:N0} claims in {watch.Elapsed.TotalSeconds:F0} s ({startedCount / watch.Elapsed.TotalSeconds:F1}/s).");
    Console.WriteLine();
    return new BroadcastRun(key, workflowIds.ToArray(), startedCount);
}

// Throws once to every waiting claim, then reads the broadcast once a second until it finishes.
// The delivery time is the server's, from the throw to the completion; processor use and, when
// pg_stat_statements is installed, statements are measured over the same window.
async Task FollowBroadcastAsync(BroadcastRun run)
{
    try
    {
        run.ProcessorBefore = ReadProcessors();
        run.StatementsBefore = options.Database is { } db ? await StatementCounter.ReadAsync(db) : null;
        var watch = Stopwatch.StartNew();
        var thrown = await ThrowAsync(new
        {
            name = BroadcastIds.SignalName,
            workflowKey = run.Key,
            payload = new { version = 2, effectiveDate = "2026-12-01" }
        });
        run.ThrowMilliseconds = watch.Elapsed.TotalMilliseconds;
        run.BroadcastId = thrown["id"]!.GetValue<long>();
        if (thrown["totalDeliveryCount"]!.GetValue<int>() != run.Waits)
            run.Problem = $"the throw froze {thrown["totalDeliveryCount"]} recipients, not {run.Waits:N0}";

        var giveUp = DateTime.UtcNow.AddHours(6);
        while (true)
        {
            await Task.Delay(1000);
            var current = (await api.SendAsync("broadcast.read", HttpMethod.Get, $"api/signal-broadcasts/{run.BroadcastId}", signalThrower, null))!;
            var pending = current["pendingCount"]!.GetValue<int>();
            Volatile.Write(ref run.Finished, current["totalDeliveryCount"]!.GetValue<int>() - pending);
            var status = current["status"]!.GetValue<string>();
            if (status != "delivering")
            {
                run.ProcessorAfter = ReadProcessors();
                run.StatementsAfter = options.Database is { } db2 ? await StatementCounter.ReadAsync(db2) : null;
                run.Status = status;
                run.Delivered = current["deliveredCount"]!.GetValue<int>();
                run.Skipped = current["skippedCount"]!.GetValue<int>();
                run.Failed = current["failedCount"]!.GetValue<int>();
                run.DeliverySeconds = (ReadTime(current["completedAt"]) - ReadTime(current["createdAt"])).TotalSeconds;
                if (status != "completed" || run.Delivered != run.Waits)
                    run.Problem ??= $"the broadcast ended '{status}' with {run.Delivered:N0} of {run.Waits:N0} delivered";
                return;
            }

            if (DateTime.UtcNow > giveUp)
            {
                run.Problem = $"the broadcast was still delivering after 6 hours, with {pending:N0} pending";
                return;
            }
        }
    }
    catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or JsonException or NpgsqlException)
    {
        run.Problem = ex.Message;
    }
}

// ---------------------------------------------------------------- multi-instance commits

// Measures the two large commits of one multi-instance task with n children: the start, which creates the n
// work items, and a stop flow that cancels them all. Lifecycle capture is on, and the settings' numbers of
// active subscriptions are taken in turn, so drift spreads over all of them. No Worker may run: only the commits
// are measured, and the events stay where the capture triggers put them.
async Task<int> RunMultiInstanceCommitsAsync(LoadStub receiver)
{
    var db = options.Database!;
    var settings = options.MiSubscriptions!;
    var count = options.MiCommit;
    var key = $"lt-mi-commit-{options.Tag}";
    var captureWasOn = false;
    var subscriptions = new List<(Guid Id, long Revision, bool Active)>();
    try
    {
        var definition = MultiInstanceCommitDefinition(key);
        var created = await api.SendAsync("setup", HttpMethod.Post, "api/workflows", admin, new { definition, publish = true });
        var workflowId = created!["id"]!.GetValue<long>();
        captureWasOn = await SetCaptureAsync(true);
        var catalog = await api.SendAsync("setup", HttpMethod.Get, "api/webhook-event-types", admin, null);
        var types = catalog!["eventTypes"]!.AsArray()
            .Where(t => t!["subscribable"]?.GetValue<bool>() == true)
            .Select(t => t!["type"]!.GetValue<string>())
            .ToArray();
        for (var i = 0; i < settings.Max(); i++)
        {
            var subscription = await api.SendAsync("setup", HttpMethod.Post, "api/webhook-subscriptions", admin, new
            {
                name = $"lt-{options.Tag}-mi-{i}",
                description = "Lifecycle load test multi-instance commit",
                endpointUrl = $"{receiver.BaseAddress}/hooks/{i}",
                eventTypes = types,
                workflowKey = (string?)null,
                maxConcurrency = (int?)null
            });
            // A new subscription starts paused.
            subscriptions.Add((subscription!["subscription"]!["id"]!.GetValue<Guid>(), subscription["subscription"]!["revision"]!.GetValue<long>(), false));
        }


        Console.WriteLine("Flowbit lifecycle load test: multi-instance commits");
        Console.WriteLine($"  {"API:",-28}{options.ApiBases[0]}");
        Console.WriteLine($"  {"Commits:",-28}start with {count:N0} children, then a stop flow that cancels them ({key}, definition {workflowId})");
        Console.WriteLine($"  {"Active subscriptions:",-28}{string.Join(", ", settings)} in turn; {options.MiWarmups} warm-up and {options.MiRepeats} measured repetitions each");
        Console.WriteLine($"  {"Run tag:",-28}{options.Tag}");
        Console.WriteLine();

        var results = settings.Distinct().ToDictionary(s => s, _ => new List<MultiInstanceCommitSample>());
        for (var round = 0; round < options.MiWarmups + options.MiRepeats; round++)
        {
            foreach (var setting in settings.Distinct())
            {
                await ActivateSubscriptionsAsync(db, subscriptions, setting);
                var sample = await MeasureMultiInstanceCommitsAsync(db, workflowId, count);
                if (round >= options.MiWarmups)
                    results[setting].Add(sample);
                Console.WriteLine($"  round {round + 1,2} ({(round < options.MiWarmups ? "warm-up" : "measured")}), {setting,3} subscriptions: " +
                    $"start {sample.Start.Milliseconds,7:F0} ms, {sample.Start.Events:N0} events; stop {sample.Stop.Milliseconds,7:F0} ms, {sample.Stop.Events:N0} events");
            }
        }

        Console.WriteLine();
        Console.WriteLine($"  {"subscriptions",13} {"commit",-6} {"median ms",10} {"max ms",9} {"events",8} {"body KiB",9} {"table KiB",10} {"WAL KiB",9}");
        foreach (var (setting, samples) in results)
        {
            foreach (var (name, pick) in new (string, Func<MultiInstanceCommitSample, CommitCost>)[] { ("start", s => s.Start), ("stop", s => s.Stop) })
            {
                var costs = samples.Select(pick).ToArray();
                var times = costs.Select(c => c.Milliseconds).OrderBy(x => x).ToArray();
                Console.WriteLine($"  {setting,13} {name,-6} {Percentile(times, .5),10:F0} {times[^1],9:F0} {costs.Average(c => c.Events),8:F0} " +
                    $"{costs.Average(c => c.BodyBytes) / 1024,9:F0} {costs.Average(c => c.TableBytes) / 1024,10:F0} {costs.Average(c => c.WalBytes) / 1024,9:F0}");
            }
        }

        Console.WriteLine("  (median of the measured repetitions; events, body, table, and WAL are means per commit. Table is the growth of");
        Console.WriteLine("   lifecycle_events with its indexes, in whole pages; WAL is everything the database wrote in the commit's time.)");

        if (options.MiFanout)
            await MeasureMultiInstanceFanoutAsync(db, workflowId, count, subscriptions, settings.Max());
        return 0;
    }
    catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or JsonException or NpgsqlException)
    {
        return Fail("--mi-commit: " + ex.Message);
    }
    finally
    {
        foreach (var (id, _, _) in subscriptions)
        {
            try
            {
                var current = await api.SendAsync("setup", HttpMethod.Get, $"api/webhook-subscriptions/{id}", admin, null);
                await api.SendAsync("setup", HttpMethod.Post, $"api/webhook-subscriptions/{id}/archive", admin,
                    new { expectedRevision = current!["subscription"]!["revision"]!.GetValue<long>() });
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
            {
                Console.Error.WriteLine($"Archiving subscription {id} failed: {ex.Message}");
            }
        }

        if (!captureWasOn)
            await SetCaptureAsync(false);
    }
}

// Resumes the first n subscriptions and pauses the rest, changing only those whose state differs. After a change it
// analyzes the subscription tables: until autovacuum does so, up to a minute or more later, the planner still sees
// the states of the previous setting, and the capture triggers' subscription lookups cost several times as much
// (measured on 2026-11-27). A deployment's subscriptions change state rarely, so analyzed statistics are its
// steady state.
async Task ActivateSubscriptionsAsync(string db, List<(Guid Id, long Revision, bool Active)> subscriptions, int active)
{
    var changedAny = false;
    for (var i = 0; i < subscriptions.Count; i++)
    {
        var (id, revision, isActive) = subscriptions[i];
        if (isActive == i < active)
            continue;
        var changed = i < active
            ? await api.SendAsync("setup", HttpMethod.Post, $"api/webhook-subscriptions/{id}/resume", admin, new { expectedRevision = revision })
            : await api.SendAsync("setup", HttpMethod.Post, $"api/webhook-subscriptions/{id}/pause", admin, null);
        subscriptions[i] = (id, changed!["revision"]!.GetValue<long>(), i < active);
        changedAny = true;
    }

    if (!changedAny)
        return;
    await using var connection = new NpgsqlConnection(db);
    await connection.OpenAsync();
    await using var analyze = new NpgsqlCommand(
        "ANALYZE flowbit.webhook_subscriptions, flowbit.webhook_subscription_revisions", connection);
    await analyze.ExecuteNonQueryAsync();
}

async Task<MultiInstanceCommitSample> MeasureMultiInstanceCommitsAsync(string db, long workflowId, int count)
{
    var actor = new Actor("lt-mi-reviewer", []);
    var before = await CommitCounters.ReadAsync(db);
    var watch = Stopwatch.StartNew();
    var started = await api.SendAsync("mi.start", HttpMethod.Post, "api/instances", actor,
        new { workflowId, startEventId = 1, variables = new { count } }, write: true);
    var startMs = watch.Elapsed.TotalMilliseconds;
    var instanceId = started!["id"]!.GetValue<long>();
    var afterStart = await CommitCounters.ReadAsync(db);
    var executionId = await MultiInstanceExecutionAsync(db, instanceId);
    var startEvents = await InstanceEventsAsync(db, instanceId);

    watch.Restart();
    var stopped = await api.SendAsync("mi.stop", HttpMethod.Post, $"api/multi-instance-executions/{executionId}/flows/202", actor,
        new { variables = new { } }, write: true);
    var stopMs = watch.Elapsed.TotalMilliseconds;
    var afterStop = await CommitCounters.ReadAsync(db);
    var allEvents = await InstanceEventsAsync(db, instanceId);
    if (!string.Equals(stopped?["instanceStatus"]?.ToString() ?? stopped?["status"]?.ToString(), "completed", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException($"the stop flow left instance {instanceId} '{stopped?["instanceStatus"] ?? stopped?["status"]}', not completed.");
    return new MultiInstanceCommitSample(
        new CommitCost(startMs, startEvents.Count, startEvents.Bytes, afterStart.TableBytes - before.TableBytes, afterStart.WalBytes - before.WalBytes),
        new CommitCost(stopMs, allEvents.Count - startEvents.Count, allEvents.Bytes - startEvents.Bytes,
            afterStop.TableBytes - afterStart.TableBytes, afterStop.WalBytes - afterStart.WalBytes));
}

// One more repetition with the most subscriptions, timed until a running Worker whose delivery is off has fanned
// out every event of it; reports the deliveries created and how much the deliveries table grew.
async Task MeasureMultiInstanceFanoutAsync(string db, long workflowId, int count, List<(Guid Id, long Revision, bool Active)> subscriptions, int active)
{
    await ActivateSubscriptionsAsync(db, subscriptions, active);
    var deliveriesBefore = await RelationBytesAsync(db, "flowbit.webhook_deliveries");
    var sample = await MeasureMultiInstanceCommitsAsync(db, workflowId, count);
    var instanceId = await LastInstanceAsync(db, workflowId);
    Console.WriteLine();
    Console.WriteLine($"  Fanout of one repetition with {active} subscriptions ({sample.Start.Events + sample.Stop.Events:N0} events): waiting for a Worker to fan them out...");
    var giveUp = DateTime.UtcNow.AddMinutes(30);
    while (true)
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT count(*) FILTER (WHERE "FanoutCompletedAt" IS NULL),
                   extract(epoch FROM max("FanoutCompletedAt") - min("RecordedAt"))::float8,
                   (SELECT count(*) FROM flowbit.webhook_deliveries d WHERE d."InstanceId" = @id)
            FROM flowbit.lifecycle_events WHERE "InstanceId" = @id
            """, connection);
        command.Parameters.AddWithValue("id", instanceId);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        if (reader.GetInt64(0) == 0)
        {
            var seconds = reader.GetDouble(1);
            var deliveries = reader.GetInt64(2);
            await reader.CloseAsync();
            var grown = await RelationBytesAsync(db, "flowbit.webhook_deliveries") - deliveriesBefore;
            Console.WriteLine($"    {deliveries:N0} deliveries; the last event was fanned out {seconds:F1} s after the first was recorded " +
                $"({deliveries / Math.Max(1e-9, seconds):F0} deliveries/s); webhook_deliveries grew {grown / 1048576.0:F1} MB " +
                $"({(double)grown / Math.Max(1, deliveries):F0} bytes per delivery)");
            return;
        }

        if (DateTime.UtcNow > giveUp)
        {
            Console.WriteLine($"    {reader.GetInt64(0):N0} events were still not fanned out after 30 minutes; is a Worker running?");
            return;
        }

        await reader.CloseAsync();
        await Task.Delay(1000);
    }
}

static JsonNode MultiInstanceCommitDefinition(string key) => JsonNode.Parse(
    $$"""
    {
      "id": "{{key}}",
      "name": "Load test multi-instance commit {{key}}",
      "initialEventId": 1,
      "variables": [
        { "id": 1, "name": "results", "dataType": "json", "isArray": false, "defaultValue": [] }
      ],
      "lanes": [],
      "flowNodes": [
        { "id": 1, "name": "Start", "type": "startEvent", "x": 40, "y": 60,
          "variables": [ { "id": 11, "name": "count", "dataType": "number", "isArray": false, "required": true } ] },
        { "id": 2, "name": "Review", "externalId": "MI_REVIEW", "type": "userTask", "x": 160, "y": 40,
          "multiInstance": { "mode": "parallel", "source": "cardinality", "cardinalityExpression": "count",
                             "completionEvaluation": "afterEach", "resultVariable": "results" } },
        { "id": 3, "name": "Reviewed", "type": "endEvent", "x": 420, "y": 20 },
        { "id": 4, "name": "Stopped", "type": "endEvent", "x": 420, "y": 120 },
        { "id": 5, "name": "No result", "type": "endEvent", "x": 420, "y": 220 }
      ],
      "sequenceFlows": [
        { "id": 101, "sourceRef": 1, "targetRef": 2 },
        { "id": 201, "name": "Complete", "sourceRef": 2, "targetRef": 3,
          "completionCondition": "CountFlow(201) >= 1", "completionPriority": 1 },
        { "id": 202, "name": "Stop the round", "sourceRef": 2, "targetRef": 4, "cancelRemainingInstances": true },
        { "id": 203, "name": "No result", "sourceRef": 2, "targetRef": 5, "isDefault": true, "isSelectable": false }
      ]
    }
    """)!;

// One open connection, n round trips of SELECT 1: what a statement costs before PostgreSQL does any work, here
// including Docker Desktop's network path.
static async Task<int> PingDatabaseAsync(string db, int count)
{
    await using var connection = new NpgsqlConnection(db);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand("SELECT 1", connection);
    for (var i = 0; i < 20; i++)
        await command.ExecuteScalarAsync();
    var times = new double[count];
    for (var i = 0; i < count; i++)
    {
        var watch = Stopwatch.StartNew();
        await command.ExecuteScalarAsync();
        times[i] = watch.Elapsed.TotalMilliseconds;
    }

    Array.Sort(times);
    Console.WriteLine($"SELECT 1 round trip over {count:N0} calls: p50 {Percentile(times, .5):F3} ms, p95 {Percentile(times, .95):F3} ms, " +
        $"mean {times.Average():F3} ms, max {times[^1]:F3} ms");
    return 0;
}

static async Task<long> MultiInstanceExecutionAsync(string db, long instanceId)
{
    await using var connection = new NpgsqlConnection(db);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(
        """SELECT "Id" FROM flowbit.multi_instance_executions WHERE "InstanceId" = @id ORDER BY "Id" LIMIT 1""", connection);
    command.Parameters.AddWithValue("id", instanceId);
    return (long)(await command.ExecuteScalarAsync()
        ?? throw new InvalidOperationException($"instance {instanceId} has no multi-instance execution."));
}

static async Task<long> LastInstanceAsync(string db, long workflowId)
{
    await using var connection = new NpgsqlConnection(db);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(
        """SELECT max("Id") FROM flowbit.workflow_instances WHERE "WorkflowDefinitionId" = @id""", connection);
    command.Parameters.AddWithValue("id", workflowId);
    return (long)(await command.ExecuteScalarAsync())!;
}

static async Task<(long Count, long Bytes)> InstanceEventsAsync(string db, long instanceId)
{
    await using var connection = new NpgsqlConnection(db);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(
        """SELECT count(*), coalesce(sum(octet_length("Body")), 0)::bigint FROM flowbit.lifecycle_events WHERE "InstanceId" = @id""", connection);
    command.Parameters.AddWithValue("id", instanceId);
    await using var reader = await command.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1));
}

static async Task<long> RelationBytesAsync(string db, string relation)
{
    await using var connection = new NpgsqlConnection(db);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand("SELECT pg_total_relation_size(@relation::regclass)", connection);
    command.Parameters.AddWithValue("relation", relation);
    return (long)(await command.ExecuteScalarAsync())!;
}

// ---------------------------------------------------------------- REST service tasks

async Task RunRestCaseAsync(RestIds ids, int n)
{
    var requester = new Actor($"lt-requester-{n % 200}", ["ExampleRequester"]);
    var sync = options.RestMix switch { "sync" => true, "job" => false, _ => n % 2 == 0 };
    if (sync)
    {
        // The service task has no asyncBefore, so the API calls the stub inside the start request.
        var reviewer = new Actor($"lt-reviewer-{n % 20}", ["ExampleReviewer"]);
        var started = await StartInstanceAsync("rest.sync", requester, ids.SyncWorkflowId, ids.SyncStart,
            new { requestId = $"RQ-{options.Tag}-{n}", customerId = $"C-{n % 500}" });
        var instanceId = started["id"]!.GetValue<long>();
        var task = await WaitForTaskAsync("rest.sync", reviewer, new { instanceId, page = 1, pageSize = 50 }, ids.SyncTask, "synchronous REST call");
        ExpectCompleted(await CompleteTaskAsync("rest.sync", "review", reviewer, task.TaskId, ids.SyncReviewed, new { }), instanceId, "REST review");
        return;
    }

    // asyncBefore: a Worker job calls the stub. 'fail-once' answers 503 first, so the job retries
    // after its 2-second delay; the stub's service is always recovered, so 'recover' succeeds at once.
    var k = options.RestMix == "job" ? n : n / 2;
    var failOnce = k * 61 % 100 < (int)Math.Round(options.RestFailShare * 100);
    var operatorActor = new Actor($"lt-operator-{n % 20}", ["ExampleOperator"]);
    var job = await StartInstanceAsync("rest.job", requester, ids.JobWorkflowId, ids.JobStart, new { scenario = failOnce ? "fail-once" : "recover" });
    var jobInstanceId = job["id"]!.GetValue<long>();
    var result = await WaitForTaskAsync("rest.job", operatorActor, new { instanceId = jobInstanceId, page = 1, pageSize = 50 }, ids.JobTask, "REST job");
    RecordDelay(failOnce ? DelayKinds.RestRetried : DelayKinds.RestJob, result.CreatedAt - ReadTime(job["createdAt"]));
    ExpectCompleted(await CompleteTaskAsync("rest.job", "confirm", operatorActor, result.TaskId, ids.JobConfirmed, new { }), jobInstanceId, "REST job confirmation");
}

// ---------------------------------------------------------------- webhooks

async Task<WebhookRun> StartWebhooksAsync(LoadStub receiver)
{
    var captureWasOn = await SetCaptureAsync(true);
    var catalog = await api.SendAsync("setup", HttpMethod.Get, "api/webhook-event-types", admin, null);
    var types = catalog!["eventTypes"]!.AsArray()
        .Where(t => t!["subscribable"]?.GetValue<bool>() == true)
        .Select(t => t!["type"]!.GetValue<string>())
        .Where(t => options.WebhookEvents is null || options.WebhookEvents.Contains(t, StringComparer.Ordinal))
        .ToArray();
    if (types.Length == 0)
        throw new InvalidOperationException("no subscribable event type matches --webhook-events.");

    var ids = new List<Guid>();
    for (var i = 0; i < options.Webhooks; i++)
    {
        var created = await api.SendAsync("setup", HttpMethod.Post, "api/webhook-subscriptions", admin, new
        {
            name = $"lt-{options.Tag}-{i}",
            description = "Lifecycle load test receiver",
            endpointUrl = $"{receiver.BaseAddress}/hooks/{i}",
            eventTypes = types,
            workflowKey = (string?)null,
            maxConcurrency = options.WebhookConcurrency
        });
        receiver.RegisterSecret(i, created!["secret"]!.GetValue<string>());
        var subscription = created["subscription"]!;
        var id = subscription["id"]!.GetValue<Guid>();
        ids.Add(id);
        // A new subscription starts paused.
        await api.SendAsync("setup", HttpMethod.Post, $"api/webhook-subscriptions/{id}/resume", admin,
            new { expectedRevision = subscription["revision"]!.GetValue<long>() });
    }

    Console.WriteLine($"  Created and resumed {ids.Count} webhook subscriptions{(captureWasOn ? "" : "; turned lifecycle capture on for the run")}" +
        $" with concurrency {options.WebhookConcurrency?.ToString(CultureInfo.InvariantCulture) ?? "4 (the default)"}.");
    return new WebhookRun(ids, captureWasOn, types.Length)
    {
        ProcessorBefore = options.WebhookBacklog || !MeasuresProcessors() ? null : ReadProcessors()
    };
}

bool MeasuresProcessors() => options.PgContainer is not null || options.WorkerPids is not null || options.WorkerPidFile is not null
    || options.OtherPids is not null;

// The Worker's process ids are read from --worker-pid-file at each reading when it is given, so a Worker restarted
// during the run, as a backlog run does, is measured from its own start.
ProcessorUse ReadProcessors()
{
    var workers = options.WorkerPids;
    if (options.WorkerPidFile is { } file)
    {
        workers = [.. File.ReadAllText(file).Split([',', '\n', '\r', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(pid => int.Parse(pid, CultureInfo.InvariantCulture))];
    }

    return ProcessorUse.Read(options.PgContainer, workers, options.OtherPids);
}

// Turns Webhooks.CaptureEnabled on or off and returns whether it was on before.
async Task<bool> SetCaptureAsync(bool enabled)
{
    var settings = (await api.SendAsync("setup", HttpMethod.Get, "api/engine-settings", admin, null))!.AsArray();
    var row = settings.FirstOrDefault(s => s!["namespace"]?.GetValue<string>() == "Webhooks" && s["key"]?.GetValue<string>() == "CaptureEnabled")
        ?? throw new InvalidOperationException("the Webhooks.CaptureEnabled engine setting is missing; apply the migrations first.");
    var wasOn = string.Equals(row["value"]?.GetValue<string>(), "true", StringComparison.OrdinalIgnoreCase);
    if (wasOn != enabled)
        await api.SendAsync("setup", HttpMethod.Put, $"api/engine-settings/{row["id"]}", admin, new
        {
            value = enabled ? "true" : "false",
            description = row["description"]?.GetValue<string>(),
            expectedUpdatedAt = row["updatedAt"]!.GetValue<string>()
        });
    return wasOn;
}

async Task<List<JsonNode>> ReadSubscriptionsAsync(WebhookRun run)
{
    var found = new List<JsonNode>();
    for (var page = 1; ; page++)
    {
        var result = await api.SendAsync("setup", HttpMethod.Get, $"api/webhook-subscriptions?page={page}&pageSize=100", admin, null);
        var items = result!["items"]!.AsArray();
        found.AddRange(items.OfType<JsonNode>().Where(s => run.Subscriptions.Contains(s["id"]!.GetValue<Guid>())));
        if (items.Count < 100) return found;
    }
}

// Waits for the run's deliveries to reach the stub, archives the subscriptions, and puts lifecycle
// capture back as it was. Returns how long the queue took to drain and the deliveries that failed.
async Task<(TimeSpan Drain, long Failed)> FinishWebhooksAsync(WebhookRun run, LoadStub receiver)
{
    var failed = 0L;
    if (options.WebhookBacklog)
    {
        run.Backlog = await DeliverBacklogAsync(run, receiver, options.Database!);
        if (run.Backlog.Problem is not null)
            failed++;
    }

    var drain = Stopwatch.StartNew();
    if (options.WebhookWaitSeconds > 0)
    {
        Console.WriteLine();
        Console.WriteLine($"  Waiting up to {options.WebhookWaitSeconds} s for webhook deliveries to drain...");
        var giveUp = DateTime.UtcNow.AddSeconds(options.WebhookWaitSeconds);
        var lastReport = TimeSpan.Zero;
        while (true)
        {
            var subscriptions = await ReadSubscriptionsAsync(run);
            long Queue(string name) => subscriptions.Sum(s => s["queue"]![name]!.GetValue<long>());
            var outstanding = Queue("pending") + Queue("retryScheduled") + Queue("delivering");
            failed = Queue("failed");
            var unfanned = options.Database is { } db ? await CountUnfannedEventsAsync(db) : 0;
            if (drain.Elapsed - lastReport >= TimeSpan.FromSeconds(15))
            {
                lastReport = drain.Elapsed;
                Console.WriteLine($"  {drain.Elapsed.TotalSeconds,6:F0}s  outstanding deliveries {outstanding:N0}, events not fanned out {unfanned:N0}, received {receiver.HookCount:N0}");
            }

            if (outstanding == 0 && unfanned == 0 && receiver.SecondsSinceLastHook >= 10)
                break;
            if (DateTime.UtcNow > giveUp)
            {
                Console.WriteLine($"  Gave up waiting with {outstanding:N0} deliveries outstanding.");
                failed += outstanding;
                break;
            }

            await Task.Delay(2000);
        }
    }

    drain.Stop();
    if (run.ProcessorBefore is not null)
        run.ProcessorAfter = ReadProcessors();
    foreach (var subscription in await ReadSubscriptionsAsync(run))
        await api.SendAsync("setup", HttpMethod.Post, $"api/webhook-subscriptions/{subscription["id"]}/archive", admin,
            new { expectedRevision = subscription["revision"]!.GetValue<long>() });
    if (!run.CaptureWasOn)
        await SetCaptureAsync(false);
    Console.WriteLine($"  Archived the {run.Subscriptions.Count} subscriptions{(run.CaptureWasOn ? "" : " and turned lifecycle capture off again")}.");
    return (drain.Elapsed, failed);
}

// The backlog was built against a Worker whose delivery is off. Once fanout has created every delivery, the
// operator restarts that Worker with delivery on; the window runs from the first delivery to the arrival of the
// last one, and 30 idle seconds after it give the rate of everything else that runs on the database.
async Task<BacklogWindow> DeliverBacklogAsync(WebhookRun run, LoadStub receiver, string db)
{
    var giveUp = DateTime.UtcNow.AddSeconds(options.WebhookWaitSeconds);
    Console.WriteLine();
    Console.WriteLine("  Waiting for fanout to create every delivery...");
    long pending = -1;
    while (true)
    {
        if (receiver.HookCount > 0)
            return new BacklogWindow { Problem = "deliveries arrived while the backlog was built; run the cases against a Worker whose delivery is off" };
        if (await CountUnfannedEventsAsync(db) == 0)
        {
            var now = await CountOpenDeliveriesAsync(db, run.Subscriptions);
            if (now == pending)
                break;
            pending = now;
        }

        if (DateTime.UtcNow > giveUp)
            return new BacklogWindow { Problem = "fanout did not finish; is a Worker running?" };
        await Task.Delay(2000);
    }

    var window = new BacklogWindow { Expected = pending };
    Console.WriteLine($"  Backlog ready: {pending:N0} deliveries to {run.Subscriptions.Count} subscriptions.");
    Console.WriteLine($"  Restart the Worker with --Webhooks:DeliveryEnabled true. Waiting up to {options.WebhookWaitSeconds} s for the first delivery...");
    giveUp = DateTime.UtcNow.AddSeconds(options.WebhookWaitSeconds);
    while (receiver.HookCount == 0)
    {
        if (DateTime.UtcNow > giveUp)
        {
            window.Problem = "no delivery arrived";
            return window;
        }

        await Task.Delay(50);
    }

    window.Start = await DeliveryCounters.ReadAsync(db);
    window.ProcessorStart = MeasuresProcessors() ? ReadProcessors() : null;
    var firstHooks = receiver.HookCount;
    using var stop = new CancellationTokenSource();
    window.Metrics = options.WorkerMetrics is { } urls ? new WorkerMetricsSampler(http, urls) : null;
    window.Sessions = new ActivitySampler(db);
    var sampling = Task.WhenAll(window.Metrics?.RunAsync(stop.Token) ?? Task.CompletedTask, window.Sessions.RunAsync(stop.Token));

    var watch = Stopwatch.StartNew();
    var lastCount = receiver.HookCount;
    var lastChange = watch.Elapsed;
    var lastReport = TimeSpan.Zero;
    while (receiver.HookCount < pending)
    {
        await Task.Delay(50);
        var count = receiver.HookCount;
        if (count != lastCount)
        {
            lastCount = count;
            lastChange = watch.Elapsed;
        }
        else if (watch.Elapsed - lastChange > TimeSpan.FromSeconds(60))
        {
            window.Problem = $"deliveries stopped at {count:N0} of {pending:N0}";
            break;
        }

        if (watch.Elapsed - lastReport >= TimeSpan.FromSeconds(15))
        {
            lastReport = watch.Elapsed;
            Console.WriteLine($"  {watch.Elapsed.TotalSeconds,6:F0}s  {count:N0} of {pending:N0} delivered ({count / Math.Max(1, watch.Elapsed.TotalSeconds):F1}/s)");
        }
    }

    window.End = await DeliveryCounters.ReadAsync(db);
    window.ProcessorEnd = window.ProcessorStart is null ? null : ReadProcessors();
    window.Delivered = receiver.HookCount - firstHooks;
    await stop.CancelAsync();
    await sampling;
    Console.WriteLine("  Delivered; sampling 30 idle seconds...");
    await Task.Delay(TimeSpan.FromSeconds(30));
    window.Idle = await DeliveryCounters.ReadAsync(db);
    return window;
}

static async Task<long> CountOpenDeliveriesAsync(string connectionString, List<Guid> subscriptions)
{
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(
        """
        SELECT count(*) FROM flowbit.webhook_deliveries
        WHERE "SubscriptionId" = ANY(@ids) AND "State" IN ('pending', 'retryScheduled', 'delivering')
        """, connection);
    command.Parameters.AddWithValue("ids", subscriptions.ToArray());
    return (long)(await command.ExecuteScalarAsync())!;
}

static async Task<long> CountUnfannedEventsAsync(string connectionString)
{
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand("""SELECT count(*) FROM flowbit.lifecycle_events WHERE "FanoutCompletedAt" IS NULL""", connection);
    return (long)(await command.ExecuteScalarAsync())!;
}

// ---------------------------------------------------------------- stub only

async Task<int> RunStubOnlyAsync(LoadStub receiver)
{
    Console.WriteLine($"Stub listening on {receiver.BaseAddress}; it reports every minute while calls arrive. Stop it with Ctrl+C.");
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
    var last = -1L;
    while (!stop.IsCancellationRequested)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(1), stop.Token); }
        catch (OperationCanceledException) { }
        if (receiver.CallCount == last) continue;
        last = receiver.CallCount;
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}]");
        foreach (var line in receiver.Report()) Console.WriteLine("  " + line);
    }

    return receiver.ProblemCount > 0 ? 1 : 0;
}

// ---------------------------------------------------------------- read probes

// Runs a fixed set of reads one at a time, so each time is the server's, not a queue's: inboxes,
// searches, and detail pages as people and administrators open them on a full database.
async Task<int> ProbeAsync()
{
    string? purchaseKey = null;
    long? oldest, newest;
    string? businessKey = null;
    try
    {
        var published = await ReadPublishedAsync();
        if (published.ContainsKey(Families.Purchase.Key))
            purchaseKey = Families.Purchase.Key;
        oldest = await FirstInstanceAsync("asc");
        newest = await FirstInstanceAsync("desc");
        if (purchaseKey is not null)
        {
            var latest = await api.SendAsync("probe", HttpMethod.Post, "api/instances/search", admin,
                new { workflowKey = purchaseKey, sort = new[] { new { field = "id", direction = "desc" } }, page = 1, pageSize = 1 });
            businessKey = latest!["items"]!.AsArray().FirstOrDefault()?["businessKey"]?.GetValue<string>();
        }
    }
    catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or JsonException)
    {
        return Fail(ex.Message);
    }

    var manager = new Actor("lt-manager-7", ["Manager"]);
    var finance = new Actor("lt-finance-3", ["Finance"]);
    var lead = new Actor("lt-lead-0", ["ProcurementLead"]);
    // A role no purchase-request task has, so this inbox is empty.
    var nobody = new Actor("lt-nobody-1", ["Auditor"]);
    var amountFilter = JsonNode.Parse("""{ "amount": { "$gte": 20000 } }""");
    var now = DateTimeOffset.UtcNow;
    // A copied history ends where the copied run ended, so its last day can hold no visit;
    // --probe-window names the window instead.
    var (completedFrom, completedTo, windowLabel) = options.ProbeWindow is { } window
        ? (window.From, window.To, $"{window.From:yyyy-MM-dd} to {window.To:yyyy-MM-dd}")
        : (now.AddDays(-1), now, "last day");
    const string Inbox = "api/instances/inbox/search";
    const string Instances = "api/instances/search";
    const string Executions = "api/node-executions/search";
    var probes = new List<(string Name, Func<Task<JsonNode?>> Call)>
    {
        ("inbox: a manager's own tasks", () => Post(manager, Inbox, new { page = 1, pageSize = 50 })),
        ("inbox: the Finance pool", () => Post(finance, Inbox, new { page = 1, pageSize = 50 })),
        ("inbox: Finance, by due date", () => Post(finance, Inbox, new { sort = new[] { new { field = "dueAt", direction = "asc" } }, page = 1, pageSize = 50 })),
        ("inbox: Finance, page 100", () => Post(finance, Inbox, new { page = 100, pageSize = 50 })),
        ("inbox: Finance, amount filter", () => Post(finance, Inbox, new { variableFilter = amountFilter, page = 1, pageSize = 50 })),
        ("inbox: an actor with no tasks", () => Post(nobody, Inbox, new { page = 1, pageSize = 50 })),
        ("instances: running", () => Post(admin, Instances, new { status = "running", page = 1, pageSize = 50 })),
        ("instances: completed", () => Post(admin, Instances, new { status = "completed", page = 1, pageSize = 50 })),
        ("instances: amount filter", () => Post(admin, Instances, new { variableFilter = amountFilter, page = 1, pageSize = 50 })),
        ("task management: open tasks", () => Post(lead, "api/user-tasks/manage/search", new { page = 1, pageSize = 50 })),
        ("node executions: active", () => Post(admin, Executions, new { statuses = new[] { "active" }, page = 1, pageSize = 50 })),
        ($"node executions: completed, {windowLabel}", () => Post(admin, Executions,
            new { statuses = new[] { "completed" }, completedFrom, completedTo, page = 1, pageSize = 50 })),
    };
    if (businessKey is not null)
    {
        probes.Add(("inbox: Finance, business key", () => Post(finance, Inbox, new { businessKey, page = 1, pageSize = 50 })));
        probes.Add(("instances: business key", () => Post(admin, Instances, new { workflowKey = purchaseKey, businessKey, page = 1, pageSize = 50 })));
    }

    foreach (var (label, id) in new[] { ("oldest", oldest), ("newest", newest) })
    {
        if (id is not { } instanceId) continue;
        probes.Add(($"instance detail: {label}", () => api.SendAsync("probe", HttpMethod.Get, $"api/instances/{instanceId}", admin, null)));
        probes.Add(($"diagram history: {label}", () => api.SendAsync("probe", HttpMethod.Get, $"api/instances/{instanceId}/diagram-history", admin, null)));
    }

    if (options.ProbeFilter is { Length: > 0 } filter)
        probes = probes.Where(probe => filter.Any(text => probe.Name.Contains(text, StringComparison.OrdinalIgnoreCase))).ToList();

    Console.WriteLine("Flowbit read probes");
    Console.WriteLine($"  {"API:",-28}{string.Join(", ", options.ApiBases)}");
    Console.WriteLine($"  {"Repeats:",-28}{options.ProbeRepeat} after one warm-up, one request at a time");
    if (options.Database is { } connectionString)
    {
        try
        {
            foreach (var line in await DatabaseSnapshot.DescribeAsync(connectionString))
                Console.WriteLine("  " + line);
        }
        catch (NpgsqlException ex)
        {
            return Fail("--database: " + ex.Message);
        }
    }

    Console.WriteLine();
    Console.WriteLine($"  {"probe",-56} {"rows",10} {"p50 ms",8} {"p95 ms",8} {"max ms",8}");
    var errors = 0;
    foreach (var (name, call) in probes)
    {
        var samples = new List<double>();
        string rows = "-";
        string? error = null;
        for (var i = 0; i <= options.ProbeRepeat && error is null; i++)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                var result = await call();
                if (i == 0)
                {
                    rows = result?["totalCount"] is { } total ? total.ToString()
                        : result?["items"] is JsonArray items ? items.Count.ToString(CultureInfo.InvariantCulture)
                        : "-";
                    continue;
                }

                samples.Add(watch.Elapsed.TotalMilliseconds);
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
            {
                error = ex.Message;
            }
        }

        if (error is not null)
        {
            errors++;
            Console.WriteLine($"  {name,-56} error: {(error.Length > 200 ? error[..200] + "..." : error)}");
            continue;
        }

        var sorted = samples.OrderBy(x => x).ToArray();
        Console.WriteLine($"  {name,-56} {rows,10} {Percentile(sorted, .5),8:F1} {Percentile(sorted, .95),8:F1} {sorted[^1],8:F1}");
    }

    return errors > 0 ? 1 : 0;

    Task<JsonNode?> Post(Actor actor, string url, object body) => api.SendAsync("probe", HttpMethod.Post, url, actor, body);
}

// After sql/copy-history.sql: reads random copied instances and their originals through the API
// and compares what a person would see. Ids, times, and business keys differ by design.
async Task<int> CheckCopiesAsync()
{
    var pairs = new List<(long Original, long Copy, int K)>();
    try
    {
        await using var connection = new NpgsqlConnection(options.Database);
        await connection.OpenAsync();
        long offset;
        int copies;
        await using (var command = new NpgsqlCommand(
            "SELECT original_max, copies FROM public.lt_history_copy WHERE table_name = 'workflow_instances'", connection))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync())
                return Fail("This database has no copies: run sql/copy-history.sql first.");
            offset = reader.GetInt64(0);
            copies = reader.GetInt32(1);
        }

        await using var pick = new NpgsqlCommand(
            """
            SELECT i."Id" FROM flowbit.workflow_instances i
            WHERE i."Id" <= @offset AND EXISTS (SELECT 1 FROM flowbit.workflow_instances c WHERE c."Id" = i."Id" + @offset)
            ORDER BY random() LIMIT @n
            """, connection);
        pick.Parameters.AddWithValue("offset", offset);
        pick.Parameters.AddWithValue("n", options.CheckCopies);
        await using var ids = await pick.ExecuteReaderAsync();
        while (await ids.ReadAsync())
            for (var k = 1; k <= copies; k++)
                pairs.Add((ids.GetInt64(0), ids.GetInt64(0) + k * offset, k));
    }
    catch (NpgsqlException ex)
    {
        return Fail("--database: " + ex.Message);
    }

    Console.WriteLine($"Comparing {pairs.Count} copied instances with their originals (every copy of {pairs.Select(p => p.Original).Distinct().Count()} originals)");
    var mismatches = 0;
    foreach (var (original, copy, k) in pairs)
    {
        var problems = new List<string>();
        try
        {
            var a = await api.SendAsync("check", HttpMethod.Get, $"api/instances/{original}", admin, null);
            var b = await api.SendAsync("check", HttpMethod.Get, $"api/instances/{copy}", admin, null);
            if (Shape(a) != Shape(b)) problems.Add("instance detail differs");
            a = await api.SendAsync("check", HttpMethod.Get, $"api/instances/{original}/diagram-history", admin, null);
            b = await api.SendAsync("check", HttpMethod.Get, $"api/instances/{copy}/diagram-history", admin, null);
            if (Shape(a) != Shape(b)) problems.Add("diagram history differs");
            a = await api.SendAsync("check", HttpMethod.Post, "api/node-executions/search", admin, new { instanceId = original, page = 1, pageSize = 200 });
            b = await api.SendAsync("check", HttpMethod.Post, "api/node-executions/search", admin, new { instanceId = copy, page = 1, pageSize = 200 });
            if (Shape(a) != Shape(b)) problems.Add("node executions differ");
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
        {
            problems.Add(ex.Message);
        }

        if (problems.Count > 0) mismatches++;
        Console.WriteLine($"  instance {original} and copy {copy} (copy {k}): {(problems.Count == 0 ? "same" : string.Join("; ", problems))}");
    }

    Console.WriteLine(mismatches == 0 ? "Every copy matched its original." : $"{mismatches} copies did not match.");
    return mismatches == 0 ? 0 : 1;

    // Everything a reader compares, without the values a copy changes on purpose.
    static string Shape(JsonNode? node) => node switch
    {
        JsonObject o => "{" + string.Join(",", o
            .Where(p => !IsChangedOnPurpose(p.Key))
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => p.Key + ":" + Shape(p.Value))) + "}",
        JsonArray a => "[" + string.Join(",", a.Select(Shape)) + "]",
        null => "null",
        _ => node.GetValueKind() == JsonValueKind.String && DateTimeOffset.TryParse(node.GetValue<string>(), CultureInfo.InvariantCulture, out _)
            ? "time"
            : node.ToJsonString()
    };

    static bool IsChangedOnPurpose(string key) =>
        key.EndsWith("Id", StringComparison.Ordinal) || key.EndsWith("Ids", StringComparison.Ordinal) || key == "id"
        || key.EndsWith("At", StringComparison.Ordinal) || key is "businessKey" or "cursor" or "nextCursor";
}

async Task<long?> FirstInstanceAsync(string direction)
{
    var page = await api.SendAsync("probe", HttpMethod.Post, "api/instances/search", admin,
        new { sort = new[] { new { field = "id", direction } }, page = 1, pageSize = 1 });
    return page!["items"]!.AsArray().FirstOrDefault()?["id"]?.GetValue<long>();
}

// ---------------------------------------------------------------- shared steps

async Task<JsonNode> StartInstanceAsync(string scenario, Actor actor, long workflowId, int startEventId, object? variables)
{
    var started = await api.SendAsync($"{scenario}.start", HttpMethod.Post, "api/instances", actor,
        new { workflowId, startEventId, variables }, write: true);
    return started!;
}

async Task<(long TaskId, DateTimeOffset CreatedAt)> WaitForTaskAsync(string scenario, Actor actor, object filter, int nodeId, string what)
{
    var giveUp = DateTime.UtcNow.AddMinutes(10);
    var wait = options.PollMilliseconds;
    while (true)
    {
        var found = await api.SendAsync($"{scenario}.inboxPoll", HttpMethod.Post, "api/instances/inbox/search", actor, filter);
        var item = found!["items"]!.AsArray().FirstOrDefault(t => t!["currentNodeId"]!.GetValue<int>() == nodeId);
        if (item is not null)
            return (item["userTaskId"]!.GetValue<long>(), ReadTime(item["taskCreatedAt"]));
        if (DateTime.UtcNow > giveUp)
            throw new InvalidOperationException($"{what}: no task after 10 minutes; is a Worker running?");
        // Back off while the Worker is behind, as a person refreshing a page would, so that waiting
        // users do not add load of their own. Delays are measured from server timestamps, not polls.
        await Task.Delay(wait);
        wait = Math.Min(wait * 2, Math.Max(options.PollMilliseconds, 10_000));
    }
}

async Task<JsonNode?> CompleteTaskAsync(string scenario, string op, Actor actor, long taskId, int flowId, object variables)
{
    var flows = await api.SendAsync($"{scenario}.flows", HttpMethod.Get, $"api/user-tasks/{taskId}/flows", actor, null);
    if (!flows!.AsArray().Any(f => f!["id"]!.GetValue<int>() == flowId))
        throw new InvalidOperationException($"{op}: flow {flowId} is not available on task {taskId}");
    return await api.SendAsync($"{scenario}.{op}", HttpMethod.Post, $"api/user-tasks/{taskId}/flows/{flowId}", actor, new { variables }, write: true);
}

void RecordDelay(string kind, TimeSpan delay) =>
    delays.GetOrAdd(kind, _ => []).Add(delay.TotalMilliseconds);

static void ExpectCompleted(JsonNode? ack, long instanceId, string what)
{
    var status = ack?["instanceStatus"]?.ToString();
    if (!string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException($"{what}: instance {instanceId} is '{status}', not completed");
}

static DateTimeOffset ReadTime(JsonNode? node) =>
    DateTimeOffset.Parse(node?.GetValue<string>() ?? throw new InvalidOperationException("A response has no timestamp."), CultureInfo.InvariantCulture);

// ---------------------------------------------------------------- summary

void PrintSummary()
{
    var stats = api.Stats.Snapshot().ToList();
    var seconds = elapsed.Elapsed.TotalSeconds;
    Console.WriteLine();
    Console.WriteLine($"Elapsed {seconds:F1} s; {api.Stats.Requests / seconds:F1} HTTP requests/s " +
        $"(writes {api.Stats.Writes / seconds:F1}/s, reads {(api.Stats.Requests - api.Stats.Writes) / seconds:F1}/s)");
    foreach (var scenario in scenarios)
    {
        var own = stats.Where(s => s.Op.StartsWith(scenario.Name + ".", StringComparison.Ordinal)).ToList();
        var writes = own.Where(s => s.Write).Sum(s => s.Samples.Length);
        var reads = own.Where(s => !s.Write).Sum(s => s.Samples.Length);
        var durations = scenario.Durations.OrderBy(x => x).ToArray();
        var active = scenario.Elapsed.TotalSeconds;
        Console.WriteLine($"  {scenario.Title}: {scenario.Completed:N0} completed, {scenario.Failed:N0} failed, " +
            $"{scenario.Completed / Math.Max(0.001, active):F2}/s over {active:F0} s");
        if (scenario.Completed > 0)
            Console.WriteLine($"    each: {(double)writes / scenario.Completed:F1} writes, {(double)reads / scenario.Completed:F1} reads; " +
                $"duration p50 {Percentile(durations, .50) / 1000:F1} s, p95 {Percentile(durations, .95) / 1000:F1} s");
    }

    if (timers is not null)
        Console.WriteLine($"  Timer firings observed: {timerFirings:N0} ({timerFirings / seconds:F2}/s); reminders fired before the task closed: {remindersFired:N0} of {remindersExpected:N0}" +
            (remindersStillQueued > 0 ? $"; tasks closed with reminder work still queued: {remindersStillQueued:N0}" : ""));
    if (signals is not null)
        Console.WriteLine($"  Signal deliveries observed: {signalDeliveries:N0} ({signalDeliveries / seconds:F2}/s); throws retried at the open-broadcast limit: {throwRetries:N0}");
    if (broadcast is not null)
        PrintBroadcast(broadcast);

    if (before is not null && after is not null)
    {
        var instances = after.Instances - before.Instances;
        var bytes = after.Bytes - before.Bytes;
        var transactions = after.Transactions - before.Transactions;
        Console.WriteLine($"  Database: +{instances:N0} instances, +{bytes / 1048576.0:F1} MB" +
            (instances > 0 ? $" ({bytes / 1024.0 / instances:F1} KB per instance)" : "") +
            $", {transactions / seconds:F0} transactions/s" +
            (api.Stats.Requests > 0 ? $" ({(double)transactions / api.Stats.Requests:F1} per HTTP request)" : "") +
            $", {after.Deadlocks - before.Deadlocks} deadlocks, {after.Rollbacks - before.Rollbacks:N0} rollbacks");
        Console.WriteLine($"  Database clock minus this machine's clock: {before.ClockSkew.TotalMilliseconds:F0} ms");
        if (before.Statements is long statementsBefore && after.Statements is long statementsAfter)
        {
            // pg_stat_statements counts every statement of the database, other clients' and this tool's
            // sampling included, and misses SAVEPOINT and RELEASE once Npgsql has prepared them.
            var statements = statementsAfter - statementsBefore;
            var purchase = scenarios.SingleOrDefault(s => s.Name == "purchase");
            var purchaseOnly = purchase is { Completed: > 0 } && broadcast is null
                && scenarios.All(s => s == purchase || s.Users == 0);
            Console.WriteLine($"  Statements: {statements:N0}" +
                (purchaseOnly ? $" ({(double)statements / purchase!.Completed:F0} per purchase request)" : "") +
                (api.Stats.Requests > 0 ? $", {(double)statements / api.Stats.Requests:F1} per HTTP request" : "") +
                "; prepared SAVEPOINT and RELEASE statements are not among them");
        }
    }

    if (sampler is { Samples: > 0 })
        Console.WriteLine($"  Sessions sampled each second over {sampler.Samples:N0} s: waiting on a lock avg {sampler.Average(0):F1}, max {sampler.Max(0)}; " +
            $"idle in a transaction avg {sampler.Average(1):F1}, max {sampler.Max(1)}; running a statement avg {sampler.Average(2):F1}, max {sampler.Max(2)}; " +
            $"connected avg {sampler.Average(3):F0}, max {sampler.Max(3)}");

    if (queueSampler is { Samples: > 0 })
        foreach (var line in queueSampler.Report(options.WorkerSlots, options.DurationSeconds))
            Console.WriteLine("  " + line);
    if (roundsBefore is not null && roundsAfter is not null)
        foreach (var line in WorkerRounds.Report(roundsBefore, roundsAfter, elapsed.Elapsed.TotalSeconds))
            Console.WriteLine("  " + line);

    if (options.ApiBases.Length > 1)
        for (var i = 0; i < options.ApiBases.Length; i++)
        {
            var sorted = api.Stats.ForApi(i).OrderBy(x => x).ToArray();
            if (sorted.Length == 0) continue;
            Console.WriteLine($"  API {options.ApiBases[i]}: {sorted.Length:N0} requests, p50 {Percentile(sorted, .5):F1} ms, p95 {Percentile(sorted, .95):F1} ms");
        }

    if (stub is not null)
    {
        foreach (var line in stub.Report())
            Console.WriteLine("  " + line);
        if (webhooks is not null && options.WebhookWaitSeconds > 0)
            Console.WriteLine($"  Webhook queue drained {webhookDrain.TotalSeconds:F0} s after {(options.WebhookBacklog ? "the backlog's delivery window" : "the last case finished")}; " +
                $"deliveries failed or left outstanding: {webhookFailures:N0}");
        if (webhooks?.ProcessorBefore is { } runStart && webhooks.ProcessorAfter is { } runEnd)
            Console.WriteLine($"  Processor use over the run and its drain: {DescribeProcessors(runStart, runEnd)}");
        if (webhooks?.Backlog is { } window)
            PrintBacklogWindow(window);
    }

    if (jobs is { Count: > 0 })
    {
        Console.WriteLine();
        Console.WriteLine("  Worker jobs finished during the run (start = how long after its due time a job began):");
        Console.WriteLine($"  {"kind",-28} {"queue",-9} {"status",-10} {"count",7} {"per s",7} {"start p50 s",12} {"start p95 s",12} {"start max s",12} {"run p50 ms",11}");
        foreach (var job in jobs)
            Console.WriteLine(
                $"  {job.Kind,-28} {job.Queue,-9} {job.Status,-10} {job.Count,7:N0} {job.Count / seconds,7:F2} " +
                $"{Seconds(job.StartP50),12} {Seconds(job.StartP95),12} {Seconds(job.StartMax),12} {(job.RunP50 is { } run ? (run * 1000).ToString("F0", CultureInfo.InvariantCulture) : "-"),11}");
    }

    if (!delays.IsEmpty)
    {
        Console.WriteLine();
        Console.WriteLine("  Delay from when the event was due or thrown to when its task existed (server clocks):");
        Console.WriteLine($"  {"event",-44} {"count",7} {"p50 ms",8} {"p95 ms",8} {"max ms",8}");
        foreach (var kind in DelayKinds.Order)
        {
            if (!delays.TryGetValue(kind, out var bag)) continue;
            var sorted = bag.OrderBy(x => x).ToArray();
            Console.WriteLine($"  {kind,-44} {sorted.Length,7:N0} {Percentile(sorted, .5),8:F0} {Percentile(sorted, .95),8:F0} {sorted[^1],8:F0}");
        }
    }

    Console.WriteLine();
    Console.WriteLine($"  {"operation",-22} {"count",8} {"per item",9} {"p50 ms",8} {"p95 ms",8} {"p99 ms",8} {"max ms",8} {"errors",7}");
    foreach (var (op, samples, write, errorCount) in stats)
    {
        var sorted = samples.OrderBy(x => x).ToArray();
        if (sorted.Length == 0) continue;
        var owner = scenarios.FirstOrDefault(s => op.StartsWith(s.Name + ".", StringComparison.Ordinal));
        var perItem = owner is null ? "" : ((double)sorted.Length / Math.Max(1, owner.Completed)).ToString("F2", CultureInfo.InvariantCulture);
        Console.WriteLine(
            $"  {op,-22} {sorted.Length,8:N0} {perItem,9} " +
            $"{Percentile(sorted, .50),8:F1} {Percentile(sorted, .95),8:F1} {Percentile(sorted, .99),8:F1} {sorted[^1],8:F1} {errorCount,7}");
    }

    foreach (var scenario in scenarios.Where(s => !s.Errors.IsEmpty))
    {
        Console.WriteLine();
        Console.WriteLine($"Sample errors ({scenario.Title}):");
        foreach (var error in scenario.Errors.Take(10)) Console.WriteLine("  - " + error);
    }
}

void PrintBroadcast(BroadcastRun run)
{
    Console.WriteLine($"  Large broadcast to {run.Waits:N0} waits in {run.WorkflowIds.Length} version{(run.WorkflowIds.Length == 1 ? "" : "s")} of {run.Key}" +
        (run.BroadcastId is { } id ? $" (broadcast {id})" : ""));
    if (run.Problem is not null)
        Console.WriteLine($"    PROBLEM: {run.Problem}");
    if (run.ThrowMilliseconds is { } throwMs)
        Console.WriteLine($"    throw request: {throwMs:F0} ms");
    if (run.DeliverySeconds is { } deliverySeconds)
        Console.WriteLine($"    {run.Status} {deliverySeconds:F1} s after the throw (server clock): {run.Waits / deliverySeconds:F2} deliveries/s; " +
            $"delivered {run.Delivered:N0}, skipped {run.Skipped:N0}, failed {run.Failed:N0}");
    if (run.ProcessorBefore is { } a && run.ProcessorAfter is { } b)
        Console.WriteLine($"    processor use over the delivery: {DescribeProcessors(a, b)}");

    if (run.StatementsBefore is { } s0 && run.StatementsAfter is { } s1 && run.Waits > 0)
        Console.WriteLine($"    statements: {s1 - s0:N0} in the database during the delivery, {(double)(s1 - s0) / run.Waits:F1} per delivery (pg_stat_statements; includes other clients)");
    if (broadcastJobs is { Count: > 0 })
    {
        Console.WriteLine($"    delivery jobs: {broadcastJobs.Count}");
        foreach (var job in broadcastJobs)
            Console.WriteLine($"      job {job.Id} definition {job.WorkflowDefinitionId} {job.Phase,-12} {job.Status,-10} attempts {job.Attempts}  " +
                $"started {Seconds(job.StartDelay)} s after due, ran {Seconds(job.RunSeconds)} s");
    }
}

// Processors kept busy between two readings: the machine's, and those of each measured process.
static string DescribeProcessors(ProcessorUse a, ProcessorUse b)
{
    var wall = (b.Wall - a.Wall).TotalSeconds;
    var busy = (b.MachineBusy - a.MachineBusy) / Math.Max(1e-9, b.MachineTotal - a.MachineTotal) * Environment.ProcessorCount;
    var parts = new List<string> { $"machine {busy:F2} of {Environment.ProcessorCount} processors busy" };
    var known = 0.0;
    if (a.Postgres is { } pg0 && b.Postgres is { } pg1)
    {
        var pg = (pg1 - pg0).TotalSeconds / wall;
        known += pg;
        parts.Add($"PostgreSQL {pg:F2}");
    }

    if (a.Workers is { } w0 && b.Workers is { } w1)
    {
        var worker = (w1 - w0).TotalSeconds / wall;
        known += worker;
        parts.Add($"Worker {worker:F2}");
    }

    if (a.Others is { } o0 && b.Others is { } o1)
    {
        var other = (o1 - o0).TotalSeconds / wall;
        known += other;
        parts.Add($"--other-pid processes {other:F2}");
    }

    if (known > 0)
        parts.Add($"the rest {Math.Max(0, busy - known):F2}");
    return string.Join(", ", parts);
}

static void PrintBacklogWindow(BacklogWindow window)
{
    Console.WriteLine($"  Backlog of {window.Expected:N0} deliveries" + (window.Problem is null ? "" : $"; PROBLEM: {window.Problem}"));
    if (window.Start is not { } start || window.End is not { } end)
        return;
    var seconds = (end.LocalTime - start.LocalTime).TotalSeconds;
    var delivered = Math.Max(1, window.Delivered);
    Console.WriteLine($"    delivery window {seconds:F1} s (database clock {start.DatabaseTime:yyyy-MM-dd'T'HH:mm:ss.fff'Z'} to {end.DatabaseTime:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}): " +
        $"{window.Delivered:N0} deliveries after the first, {window.Delivered / Math.Max(1e-9, seconds):F1}/s");
    if (window.Idle is { } idle)
    {
        var idleSeconds = Math.Max(1e-9, (idle.LocalTime - end.LocalTime).TotalSeconds);
        var transactions = end.Transactions - start.Transactions;
        var idleTransactions = (idle.Transactions - end.Transactions) / idleSeconds * seconds;
        Console.WriteLine($"    transactions per delivery: {(double)transactions / delivered:F2}, or {(transactions - idleTransactions) / delivered:F2} " +
            $"without the idle rate of {(idle.Transactions - end.Transactions) / idleSeconds:F1}/s measured over the next {idleSeconds:F0} s");
        if (start.Statements is { } s0 && end.Statements is { } s1 && idle.Statements is { } s2)
        {
            var idleStatements = (s2 - s1) / idleSeconds * seconds;
            Console.WriteLine($"    statements per delivery: {(double)(s1 - s0) / delivered:F2}, or {(s1 - s0 - idleStatements) / delivered:F2} " +
                $"without the idle rate of {(s2 - s1) / idleSeconds:F1}/s (pg_stat_statements)");
        }
    }

    if (window.ProcessorStart is { } a && window.ProcessorEnd is { } b)
        Console.WriteLine($"    processor use over the window: {DescribeProcessors(a, b)}");
    if (window.Metrics is { } metrics)
        Console.WriteLine(metrics.Problem is not null
            ? $"    Worker metrics: {metrics.Problem}"
            : $"    Worker metrics over {metrics.Samples} s: sends in flight mean {metrics.MeanInFlight:F2}, most {metrics.MaxInFlight:F0}; " +
              $"{metrics.Sends:N0} sends, mean send time {(metrics.MeanSendMilliseconds is { } ms ? ms.ToString("F1", CultureInfo.InvariantCulture) + " ms" : "-")}");
    if (window.Sessions is { Samples: > 0 } sessions)
        Console.WriteLine($"    sessions sampled each second: waiting on a lock avg {sessions.Average(0):F2}, max {sessions.Max(0)}; " +
            $"running a statement avg {sessions.Average(2):F2}, max {sessions.Max(2)}; idle in a transaction avg {sessions.Average(1):F2}");
}

static string Seconds(double? value) => value is { } v ? v.ToString("F2", CultureInfo.InvariantCulture) : "-";

static double Percentile(double[] sorted, double p) =>
    sorted.Length == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 2;
}

// ---------------------------------------------------------------- types

sealed record Actor(string Name, string[] Roles);

sealed record FamilyFile(string Key, string File);

static class Families
{
    public static readonly FamilyFile Purchase = new("example-showcase-purchase-request", "showcases/01-purchase-request-approval.json");
    public static readonly FamilyFile TimerDelay = new("example-intermediate-timer-delay", "timers/02-intermediate-timer-delay.json");
    public static readonly FamilyFile TimerReminder = new("example-user-task-reminder-deadline", "timers/05-user-task-reminder-and-deadline.json");
    public static readonly FamilyFile SignalOrders = new("example-signal-boundaries-recall", "signals/02-signal-boundaries-recall.json");
    public static readonly FamilyFile SignalRecall = new("example-signal-end-recall-decision", "signals/04-signal-end-recall-decision.json");
    public static readonly FamilyFile SignalNotices = new("example-signal-start-recall-notice", "signals/05-signal-start-recall-notice.json");
    public static readonly FamilyFile RestSync = new("example-rest-templating-typed-output", "service-tasks/01-rest-templating-and-typed-output.json");
    public static readonly FamilyFile RestJob = new("example-retries-and-incident-recovery", "durable-jobs/02-retries-and-incident-recovery.json");

    // The recall decision throws to the orders family, so publication needs that family first.
    public static readonly FamilyFile[] All = [Purchase, TimerDelay, TimerReminder, SignalOrders, SignalRecall, SignalNotices, RestSync, RestJob];
}

static class DelayKinds
{
    public const string TimerWait = "Intermediate timer (30 s wait)";
    public const string Deadline = "Interrupting timer boundary (1 min deadline)";
    public const string ApiThrow = "API throw by business key to a boundary";
    public const string EndEvent = "Signal end event to another instance";
    public const string Start = "API throw to a signal start event";
    public const string RestJob = "REST job: start to the next task";
    public const string RestRetried = "REST job retried after a 503: start to task";
    public static readonly string[] Order = [TimerWait, Deadline, ApiThrow, EndEvent, Start, RestJob, RestRetried];
}

sealed record WebhookRun(List<Guid> Subscriptions, bool CaptureWasOn, int EventTypes)
{
    /// <summary>Processor readings over the run and its drain, when the backlog is not built first.</summary>
    public ProcessorUse? ProcessorBefore { get; init; }
    public ProcessorUse? ProcessorAfter { get; set; }

    /// <summary>The measured delivery window of --webhook-backlog.</summary>
    public BacklogWindow? Backlog { get; set; }
}

/// <summary>
/// What one delivery window cost: from the stub's first delivery to the arrival of the last one the backlog
/// held, then 30 idle seconds whose rate is subtracted, so the Worker's and the API's polling is left out.
/// </summary>
sealed class BacklogWindow
{
    public long Expected { get; init; }
    public long Delivered { get; set; }
    public DeliveryCounters? Start { get; set; }
    public DeliveryCounters? End { get; set; }
    public DeliveryCounters? Idle { get; set; }
    public ProcessorUse? ProcessorStart { get; set; }
    public ProcessorUse? ProcessorEnd { get; set; }
    public WorkerMetricsSampler? Metrics { get; set; }
    public ActivitySampler? Sessions { get; set; }
    public string? Problem { get; set; }
}

sealed record CommitCost(double Milliseconds, long Events, long BodyBytes, long TableBytes, long WalBytes);

sealed record MultiInstanceCommitSample(CommitCost Start, CommitCost Stop);

/// <summary>The size of lifecycle_events with its indexes, and the write-ahead log position.</summary>
sealed record CommitCounters(long TableBytes, long WalBytes)
{
    public static async Task<CommitCounters> ReadAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT pg_total_relation_size('flowbit.lifecycle_events'::regclass),
                   pg_wal_lsn_diff(pg_current_wal_lsn(), '0/0')::bigint
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return new CommitCounters(reader.GetInt64(0), reader.GetInt64(1));
    }
}

/// <summary>
/// Committed and rolled-back transactions of this database, from pg_stat_database; statements, from
/// pg_stat_statements when it is installed; and the database's clock. Backends flush their transaction counts
/// about once a second, so a reading can miss the last second's transactions.
/// </summary>
sealed record DeliveryCounters(long Transactions, long? Statements, DateTime DatabaseTime, DateTime LocalTime)
{
    public static async Task<DeliveryCounters> ReadAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT d.xact_commit + d.xact_rollback, clock_timestamp()
            FROM pg_stat_database d WHERE d.datname = current_database()
            """, connection);
        await using (var reader = await command.ExecuteReaderAsync())
        {
            await reader.ReadAsync();
            var transactions = reader.GetInt64(0);
            var time = reader.GetDateTime(1);
            await reader.CloseAsync();
            return new DeliveryCounters(transactions, await StatementCounter.ReadAsync(connectionString), time, DateTime.UtcNow);
        }
    }
}

/// <summary>
/// Reads the Workers' /metrics once a second: the sends in flight, and the send-time summary, whose difference
/// over the window gives the mean time of a send as the Worker measured it.
/// </summary>
sealed class WorkerMetricsSampler(HttpClient http, string[] urls)
{
    private readonly List<double> _inFlight = [];
    private (double Count, double Sum)? _first;
    private (double Count, double Sum)? _last;

    public string? Problem { get; private set; }
    public int Samples => _inFlight.Count;
    public double MeanInFlight => _inFlight.Count == 0 ? 0 : _inFlight.Average();
    public double MaxInFlight => _inFlight.Count == 0 ? 0 : _inFlight.Max();
    public double? MeanSendMilliseconds =>
        _first is { } a && _last is { } b && b.Count > a.Count ? (b.Sum - a.Sum) / (b.Count - a.Count) * 1000 : null;
    public double Sends => _first is { } a && _last is { } b ? b.Count - a.Count : 0;

    public async Task RunAsync(CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                double inFlight = 0, count = 0, sum = 0;
                foreach (var url in urls)
                {
                    var text = await http.GetStringAsync(url.EndsWith("/metrics", StringComparison.Ordinal) ? url : url.TrimEnd('/') + "/metrics", stop);
                    inFlight += Read(text, "flowbit_webhooks_sends_in_flight");
                    count += Read(text, "flowbit_webhooks_send_duration_seconds_count");
                    sum += Read(text, "flowbit_webhooks_send_duration_seconds_sum");
                }

                _inFlight.Add(inFlight);
                _first ??= (count, sum);
                _last = (count, sum);
                await Task.Delay(1000, stop);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (HttpRequestException ex)
        {
            Problem = "--worker-metrics: " + ex.Message;
        }
    }

    private static double Read(string text, string name)
    {
        foreach (var line in text.Split('\n'))
            if (line.StartsWith(name + " ", StringComparison.Ordinal))
                return double.Parse(line[(name.Length + 1)..].Trim(), CultureInfo.InvariantCulture);
        return 0;
    }
}

/// <summary>A published definition's node and flow ids, looked up by external id.</summary>
sealed class Family
{
    private readonly Dictionary<string, int> _nodes;
    private readonly Dictionary<string, int> _flows;

    public Family(string key, long id, int version, JsonNode definition)
    {
        Key = key;
        Id = id;
        Version = version;
        _nodes = Index(definition["flowNodes"]);
        _flows = Index(definition["sequenceFlows"]);
    }

    public string Key { get; }
    public long Id { get; }
    public int Version { get; }

    public int Node(string externalId) => _nodes.TryGetValue(externalId, out var id)
        ? id
        : throw new InvalidOperationException($"Workflow '{Key}' has no flow node with external id {externalId}.");

    public int Flow(string externalId) => _flows.TryGetValue(externalId, out var id)
        ? id
        : throw new InvalidOperationException($"Workflow '{Key}' has no sequence flow with external id {externalId}.");

    private static Dictionary<string, int> Index(JsonNode? elements) =>
        (elements?.AsArray() ?? [])
            .Where(e => e?["externalId"] is not null && e["id"] is not null)
            .GroupBy(e => e!["externalId"]!.GetValue<string>(), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First()!["id"]!.GetValue<int>(), StringComparer.Ordinal);
}

sealed record PurchaseIds(
    long WorkflowId, int StartEvent, int Review, int BoardVote, int ConfirmBudget, int SelectSupplier, int PlaceOrder,
    int Approve, int BoardApprove, int BudgetConfirmed, int SupplierSelected, int OrderPlaced)
{
    public static readonly string[] Categories = ["equipment", "software", "services"];

    public static PurchaseIds Resolve(Family f) => new(
        f.Id,
        f.Node("START_PURCHASE_REQUESTED"), f.Node("TASK_MANAGER_REVIEW"), f.Node("TASK_BOARD_VOTE"),
        f.Node("TASK_CONFIRM_BUDGET"), f.Node("TASK_SELECT_SUPPLIER"), f.Node("TASK_PLACE_ORDER"),
        f.Flow("FLOW_MANAGER_APPROVE"), f.Flow("FLOW_BOARD_APPROVE"), f.Flow("FLOW_BUDGET_CONFIRMED"),
        f.Flow("FLOW_SUPPLIER_SELECTED"), f.Flow("FLOW_ORDER_PLACED"));
}

sealed record TimerIds(
    long DelayWorkflowId, int DelayStart, int DelayTask, int DelayFinish,
    long ReminderWorkflowId, int ReminderStart, int ApproveTask, int Approve, int EscalatedTask, int CompleteEscalated)
{
    public static TimerIds Resolve(Family delay, Family reminder) => new(
        delay.Id, delay.Node("START_INTERMEDIATE_TIMER_DELAY"), delay.Node("TASK_ACKNOWLEDGE_TIMER_DELAY"), delay.Flow("FLOW_FINISH_TIMER_DELAY"),
        reminder.Id, reminder.Node("START_REMINDER_DEADLINE_EXAMPLE"), reminder.Node("TASK_APPROVE_BEFORE_DEADLINE"),
        reminder.Flow("FLOW_APPROVE_BEFORE_DEADLINE"), reminder.Node("TASK_ESCALATED_APPROVAL"), reminder.Flow("FLOW_COMPLETE_ESCALATED_APPROVAL"));
}

sealed record SignalIds(
    string OrdersKey, long OrdersWorkflowId, int OrderStart, int InvoiceTask, int InvoiceUpdated, int StopTask, int Stopped,
    long RecallWorkflowId, int RecallStart, int DecideTask, int Recall,
    string NoticesKey, int NoticeTask, int SendNotice)
{
    public static SignalIds Resolve(Family orders, Family recall, Family notices) => new(
        orders.Key, orders.Id, orders.Node("START_ORDER"), orders.Node("TASK_UPDATE_INVOICE"), orders.Flow("FLOW_INVOICE_UPDATED"),
        orders.Node("TASK_STOP_SHIPMENT"), orders.Flow("FLOW_STOPPED"),
        recall.Id, recall.Node("START_RECALL_REQUEST"), recall.Node("TASK_DECIDE_RECALL"), recall.Flow("FLOW_RECALL"),
        notices.Key, notices.Node("TASK_WRITE_NOTICE"), notices.Flow("FLOW_SEND_NOTICE"));
}

sealed record RestIds(
    long SyncWorkflowId, int SyncStart, int SyncTask, int SyncReviewed,
    long JobWorkflowId, int JobStart, int JobTask, int JobConfirmed)
{
    public static RestIds Resolve(Family sync, Family job) => new(
        sync.Id, sync.Node("START_MOCK_ORDER"), sync.Node("TASK_INSPECT_SERVICE_OUTPUTS"), sync.Flow("FLOW_OUTPUT_REVIEW_TO_END"),
        job.Id, job.Node("START_EVENT_1"), job.Node("USER_TASK_3"), job.Flow("FLOW_301"));
}

static class BroadcastIds
{
    public const string ExampleKey = "example-signal-catch-policy-change";
    public const string File = "signals/01-signal-catch-policy-change.json";
    public const string SignalName = "claims.policy-changed";
}

/// <summary>One large broadcast: the family and versions it reaches, and what its delivery measured.</summary>
sealed class BroadcastRun(string key, long[] workflowIds, int waits)
{
    public int Finished;

    public string Key { get; } = key;
    public long[] WorkflowIds { get; } = workflowIds;
    public int Waits { get; } = waits;
    public long? BroadcastId { get; set; }
    public double? ThrowMilliseconds { get; set; }
    public double? DeliverySeconds { get; set; }
    public string? Status { get; set; }
    public int Delivered { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }
    public string? Problem { get; set; }
    public ProcessorUse? ProcessorBefore { get; set; }
    public ProcessorUse? ProcessorAfter { get; set; }
    public long? StatementsBefore { get; set; }
    public long? StatementsAfter { get; set; }
}

/// <summary>
/// Cumulative processor time: the whole machine's, the PostgreSQL container's (from its cgroup,
/// read through docker exec), and the given Worker processes'. Two readings give the processors
/// each kept busy between them.
/// </summary>
sealed record ProcessorUse(DateTime Wall, double MachineBusy, double MachineTotal, TimeSpan? Postgres, TimeSpan? Workers, TimeSpan? Others)
{
    public static ProcessorUse Read(string? pgContainer, int[]? workerPids, int[]? otherPids)
    {
        var (busy, total) = ReadMachine();
        return new ProcessorUse(DateTime.UtcNow, busy, total, pgContainer is null ? null : ReadContainer(pgContainer),
            Sum(workerPids, "--worker-pid"), Sum(otherPids, "--other-pid"));
    }

    private static TimeSpan? Sum(int[]? pids, string option)
    {
        if (pids is not { Length: > 0 })
            return null;
        var sum = TimeSpan.Zero;
        foreach (var pid in pids)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                sum += process.TotalProcessorTime;
            }
            catch (ArgumentException)
            {
                throw new InvalidOperationException($"{option}: no process {pid} is running.");
            }
        }

        return sum;
    }

    private static (double Busy, double Total) ReadMachine()
    {
        if (OperatingSystem.IsWindows())
        {
            if (!GetSystemTimes(out var idle, out var kernel, out var user))
                throw new InvalidOperationException("GetSystemTimes failed.");
            // Kernel time includes idle time.
            return (kernel + user - idle, kernel + user);
        }

        var fields = File.ReadLines("/proc/stat").First()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1)
            .Select(field => double.Parse(field, CultureInfo.InvariantCulture)).ToArray();
        var all = fields.Take(8).Sum();
        return (all - fields[3] - fields[4], all);
    }

    // cgroup v2 reports usage_usec in cpu.stat; cgroup v1, which Docker Desktop on Windows uses,
    // reports nanoseconds in cpuacct.usage.
    private static TimeSpan ReadContainer(string container)
    {
        var start = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in new[] { "exec", container, "sh", "-c", "cat /sys/fs/cgroup/cpu.stat 2>/dev/null || cat /sys/fs/cgroup/cpuacct/cpuacct.usage" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("docker could not be started.");
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"--pg-container: docker exec {container} failed: {process.StandardError.ReadToEnd().Trim()}");
        var usage = output.Split('\n').FirstOrDefault(line => line.StartsWith("usage_usec ", StringComparison.Ordinal));
        return usage is not null
            ? TimeSpan.FromMicroseconds(long.Parse(usage["usage_usec ".Length..].Trim(), CultureInfo.InvariantCulture))
            : TimeSpan.FromTicks(long.Parse(output.Trim(), CultureInfo.InvariantCulture) / 100);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
}

/// <summary>Statements run in this database so far, from pg_stat_statements; null when it is not installed.</summary>
static class StatementCounter
{
    public static async Task<long?> ReadAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT coalesce(sum(calls), 0)::bigint FROM pg_stat_statements
            WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
            """, connection);
        try
        {
            return (long)(await command.ExecuteScalarAsync())!;
        }
        catch (PostgresException ex) when (ex.SqlState is "42P01" or "55000")
        {
            return null;
        }
    }
}

/// <summary>The delivery jobs of one broadcast, through its job links.</summary>
sealed record BroadcastJob(long Id, long WorkflowDefinitionId, string Phase, string Status, int Attempts, double? StartDelay, double? RunSeconds)
{
    public static async Task<List<BroadcastJob>> ReadAsync(string connectionString, long broadcastId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT j."Id", j."WorkflowDefinitionId", j."Phase", j."Status", j."AttemptCount",
                   extract(epoch FROM j."StartedAt" - j."DueAt")::float8,
                   extract(epoch FROM j."CompletedAt" - j."StartedAt")::float8
            FROM flowbit.signal_broadcast_jobs l
            JOIN flowbit.workflow_jobs j ON j."Id" = l."JobId"
            WHERE l."BroadcastId" = @id
            ORDER BY j."Id"
            """, connection);
        command.Parameters.AddWithValue("id", broadcastId);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<BroadcastJob>();
        while (await reader.ReadAsync())
            rows.Add(new BroadcastJob(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4),
                reader.IsDBNull(5) ? null : reader.GetDouble(5), reader.IsDBNull(6) ? null : reader.GetDouble(6)));
        return rows;
    }
}

sealed class Scenario(string name, string title, int users, Func<int, Task> body)
{
    public int Completed;
    public int Failed;

    public string Name { get; } = name;
    public string Title { get; } = title;
    public int Users { get; } = users;
    public ConcurrentBag<double> Durations { get; } = [];
    public ConcurrentQueue<string> Errors { get; } = new();
    public TimeSpan Elapsed { get; private set; }

    public async Task RunAsync(DateTime deadline, int limit, TimeSpan ramp, Stopwatch clock)
    {
        var next = -1;
        await Task.WhenAll(Enumerable.Range(0, Users).Select(async user =>
        {
            // Users join one by one over the ramp, as people and systems arrive, not all at once.
            await Task.Delay(ramp * user / Users);
            while (DateTime.UtcNow < deadline)
            {
                var n = Interlocked.Increment(ref next);
                if (n >= limit) break;
                var watch = Stopwatch.StartNew();
                try
                {
                    await body(n);
                    Durations.Add(watch.Elapsed.TotalMilliseconds);
                    Interlocked.Increment(ref Completed);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref Failed);
                    if (Errors.Count < 20) Errors.Enqueue(ex.Message);
                }
            }
        }));
        Elapsed = clock.Elapsed;
    }
}

sealed class ApiException(string message, int status, string body) : InvalidOperationException(message)
{
    public int Status { get; } = status;
    public string Body { get; } = body;
}

sealed class ApiClient(HttpClient http, Options options)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<string, string> _tokens = new(StringComparer.Ordinal);
    private readonly Uri[] _bases = options.ApiBases.Select(b => new Uri(b.TrimEnd('/') + "/")).ToArray();
    private int _next = -1;

    public Stats Stats { get; } = new(options.ApiBases.Length);

    public string Token(Actor actor) =>
        _tokens.GetOrAdd(actor.Name + "|" + string.Join(',', actor.Roles), _ => CreateToken(actor));

    // With several API base URLs each request goes to the next one, so the steps of one case
    // cross replicas and every read must see what another replica committed.
    public async Task<JsonNode?> SendAsync(string op, HttpMethod method, string url, Actor actor, object? body, bool write = false)
    {
        var index = (int)((uint)Interlocked.Increment(ref _next) % (uint)_bases.Length);
        using var request = new HttpRequestMessage(method, new Uri(_bases[index], url));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(actor));
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json");
        var watch = Stopwatch.StartNew();
        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        // The tool's own setup and webhook management are not part of the measured load.
        if (op != "setup")
            Stats.Record(op, watch.Elapsed.TotalMilliseconds, write, response.IsSuccessStatusCode, index);
        if (!response.IsSuccessStatusCode)
            throw new ApiException(
                $"{op}: {method} {url} as {actor.Name} returned {(int)response.StatusCode} {(text.Length > 300 ? text[..300] + "..." : text)}",
                (int)response.StatusCode, text);
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }

    private string CreateToken(Actor actor)
    {
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.JwtKey)), SecurityAlgorithms.HmacSha256);
        var claims = new List<Claim> { new(ClaimTypes.Name, actor.Name), new(JwtRegisteredClaimNames.Sub, actor.Name) };
        claims.AddRange(actor.Roles.Select(role => new Claim(ClaimTypes.Role, role)));
        var token = new JwtSecurityToken(options.Issuer, options.Audience, claims,
            DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddHours(24), credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}

sealed class Stats(int apis)
{
    private readonly ConcurrentDictionary<string, Operation> _operations = new();
    private readonly ConcurrentBag<double>[] _perApi = Enumerable.Range(0, apis).Select(_ => new ConcurrentBag<double>()).ToArray();
    private long _requests;
    private long _writes;

    public long Requests => Interlocked.Read(ref _requests);
    public long Writes => Interlocked.Read(ref _writes);

    public IEnumerable<double> ForApi(int index) => _perApi[index];

    public void Record(string op, double milliseconds, bool write, bool succeeded, int api)
    {
        var operation = _operations.GetOrAdd(op, _ => new Operation(write));
        operation.Samples.Add(milliseconds);
        _perApi[api].Add(milliseconds);
        if (!succeeded) Interlocked.Increment(ref operation.Errors);
        Interlocked.Increment(ref _requests);
        if (write) Interlocked.Increment(ref _writes);
    }

    public void Clear()
    {
        _operations.Clear();
        foreach (var bag in _perApi) bag.Clear();
        Interlocked.Exchange(ref _requests, 0);
        Interlocked.Exchange(ref _writes, 0);
    }

    public IEnumerable<(string Op, double[] Samples, bool Write, int Errors)> Snapshot() =>
        _operations.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => (kv.Key, kv.Value.Samples.ToArray(), kv.Value.Write, Volatile.Read(ref kv.Value.Errors)));

    private sealed class Operation(bool write)
    {
        public readonly ConcurrentBag<double> Samples = [];
        public readonly bool Write = write;
        public int Errors;
    }
}

sealed record DatabaseSnapshot(long Bytes, long Instances, long Transactions, long Rollbacks, long Deadlocks, DateTime Now, TimeSpan ClockSkew)
{
    /// <summary>Statements run in the database so far, from pg_stat_statements; null when it is not installed.</summary>
    public long? Statements { get; init; }

    public static async Task<DatabaseSnapshot> ReadAsync(string connectionString)
    {
        var statements = await StatementCounter.ReadAsync(connectionString);
        return await ReadCountersAsync(connectionString) with { Statements = statements };
    }

    private static async Task<DatabaseSnapshot> ReadCountersAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT pg_database_size(current_database()),
                   (SELECT count(*) FROM flowbit.workflow_instances),
                   d.xact_commit, d.xact_rollback, d.deadlocks,
                   now(), clock_timestamp()
            FROM pg_stat_database d
            WHERE d.datname = current_database()
            """, connection);
        var sent = DateTime.UtcNow;
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        var received = DateTime.UtcNow;
        // The database's clock against this machine's, taken from the middle of the round trip.
        var skew = reader.GetDateTime(6) - (sent + (received - sent) / 2);
        return new DatabaseSnapshot(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4),
            reader.GetDateTime(5), skew);
    }

    /// <summary>What a probe run measured against: size, instances by status, open tasks, and the largest tables.</summary>
    public static async Task<List<string>> DescribeAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var lines = new List<string>();
        await using (var command = new NpgsqlCommand(
            """
            SELECT pg_size_pretty(pg_database_size(current_database())),
                   (SELECT string_agg(s, ', ' ORDER BY s) FROM (
                       SELECT format('%s %s', to_char(count(*), 'FM999,999,999'), "Status") AS s
                       FROM flowbit.workflow_instances GROUP BY "Status") x),
                   (SELECT count(*) FROM flowbit.user_tasks WHERE "Status" IN ('active', 'pending')),
                   (SELECT count(*) FROM flowbit.node_executions)
            """, connection))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            await reader.ReadAsync();
            lines.Add($"{"Database:",-28}{reader.GetString(0)}; instances {(reader.IsDBNull(1) ? "none" : reader.GetString(1))}");
            lines.Add($"{"Open tasks:",-28}{reader.GetInt64(2):N0}; node executions {reader.GetInt64(3):N0}");
        }

        await using (var command = new NpgsqlCommand(
            """
            SELECT c.relname, pg_size_pretty(pg_total_relation_size(c.oid)), c.reltuples::bigint
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'flowbit' AND c.relkind = 'r'
            ORDER BY pg_total_relation_size(c.oid) DESC
            LIMIT 6
            """, connection))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            var tables = new List<string>();
            while (await reader.ReadAsync())
                tables.Add($"{reader.GetString(0)} {reader.GetString(1)} (~{reader.GetInt64(2):N0} rows)");
            lines.Add($"{"Largest tables:",-28}{string.Join("; ", tables)}");
        }

        return lines;
    }
}

/// <summary>Samples the database's sessions once a second: lock waits, idle transactions, running statements, connections.</summary>
sealed class ActivitySampler(string connectionString)
{
    private readonly List<int[]> _samples = [];

    public int Samples => _samples.Count;
    public double Average(int column) => _samples.Count == 0 ? 0 : _samples.Average(s => s[column]);
    public int Max(int column) => _samples.Count == 0 ? 0 : _samples.Max(s => s[column]);

    public async Task RunAsync(CancellationToken stop)
    {
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(stop);
            await using var command = new NpgsqlCommand(
                """
                SELECT count(*) FILTER (WHERE wait_event_type = 'Lock')::int,
                       count(*) FILTER (WHERE state = 'idle in transaction')::int,
                       count(*) FILTER (WHERE state = 'active')::int,
                       count(*)::int
                FROM pg_stat_activity
                WHERE datname = current_database() AND backend_type = 'client backend' AND pid <> pg_backend_pid()
                """, connection);
            while (!stop.IsCancellationRequested)
            {
                await using (var reader = await command.ExecuteReaderAsync(stop))
                {
                    await reader.ReadAsync(stop);
                    _samples.Add([reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)]);
                }

                await Task.Delay(1000, stop);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (NpgsqlException ex)
        {
            Console.Error.WriteLine("Session sampling stopped: " + ex.Message);
        }
    }
}

/// <summary>
/// Samples the Worker's job queue once a second: the due and the running jobs of each queue class.
/// The share jobs of split signal broadcasts are left out, as in the Worker's own queue statistics.
/// A Worker that leaves slots empty while jobs are due is slow to lease, not short of slots.
/// </summary>
sealed class QueueSampler(string connectionString)
{
    // Due control, due activity, running control, running activity.
    private readonly List<int[]> _samples = [];

    public int Samples => _samples.Count;

    public async Task RunAsync(CancellationToken stop)
    {
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(stop);
            await using var command = new NpgsqlCommand(
                """
                SELECT count(*) FILTER (WHERE j."Status" IN ('queued', 'retry') AND j."DueAt" <= n.t AND j."QueueClass" = 'control')::int,
                       count(*) FILTER (WHERE j."Status" IN ('queued', 'retry') AND j."DueAt" <= n.t AND j."QueueClass" = 'activity')::int,
                       count(*) FILTER (WHERE j."Status" IN ('running', 'resultReady') AND j."QueueClass" = 'control')::int,
                       count(*) FILTER (WHERE j."Status" IN ('running', 'resultReady') AND j."QueueClass" = 'activity')::int
                FROM (SELECT clock_timestamp() AS t) AS n
                LEFT JOIN flowbit.workflow_jobs AS j
                       ON j."Status" IN ('queued', 'retry', 'running', 'resultReady')
                      AND (j."Kind" <> 'signalBroadcastDeliver' OR j."Phase" <> 'deliverShare')
                """, connection);
            while (!stop.IsCancellationRequested)
            {
                await using (var reader = await command.ExecuteReaderAsync(stop))
                {
                    await reader.ReadAsync(stop);
                    _samples.Add([reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)]);
                }

                await Task.Delay(1000, stop);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (NpgsqlException ex)
        {
            Console.Error.WriteLine("Queue sampling stopped: " + ex.Message);
        }
    }

    /// <summary>The whole run, and, when new work stopped after a time, the samples up to then.</summary>
    public IEnumerable<string> Report(int slots, int durationSeconds)
    {
        yield return Describe($"Worker queue sampled each second over {_samples.Count:N0} s", _samples, slots);
        if (durationSeconds > 0 && durationSeconds < _samples.Count)
            yield return Describe($"The same while new work started, {durationSeconds:N0} s", _samples.Take(durationSeconds).ToList(), slots);
    }

    private static string Describe(string title, List<int[]> samples, int slots)
    {
        var activityDue = samples.Where(s => s[1] > 0).ToList();
        string Share(int part, int whole) => whole == 0 ? "-" : (100.0 * part / whole).ToString("F0", CultureInfo.InvariantCulture) + "%";
        return $"{title}: due control avg {samples.Average(s => s[0]):F1}, max {samples.Max(s => s[0]):N0}; " +
            $"due activity avg {samples.Average(s => s[1]):F1}, max {samples.Max(s => s[1]):N0}; " +
            $"running control avg {samples.Average(s => s[2]):F2}, activity avg {samples.Average(s => s[3]):F2}, " +
            $"both avg {samples.Average(s => s[2] + s[3]):F2} of {slots} slots; " +
            $"every slot running in {Share(samples.Count(s => s[2] + s[3] >= slots), samples.Count)} of the samples; " +
            $"an activity job due in {Share(activityDue.Count, samples.Count)}, and none running in {Share(activityDue.Count(s => s[3] == 0), activityDue.Count)} of those";
    }
}

/// <summary>
/// The Workers' lease rounds over a run, from their /metrics before and after it: how many rounds
/// ran, how long a round took, how many jobs a round leased, and how long jobs of each queue class
/// waited. Counters of several Workers are added up.
/// </summary>
sealed record WorkerRounds(Dictionary<string, double> Values)
{
    private static readonly string[] Names =
    [
        "flowbit_worker_acquisition_duration_seconds_count", "flowbit_worker_acquisition_duration_seconds_sum",
        "flowbit_worker_acquisition_empty_total", "flowbit_worker_jobs_acquired_total",
        "flowbit_worker_processing_duration_seconds_count", "flowbit_worker_processing_duration_seconds_sum",
        "flowbit_worker_control_queue_lag_seconds_count", "flowbit_worker_control_queue_lag_seconds_sum",
        "flowbit_worker_activity_queue_lag_seconds_count", "flowbit_worker_activity_queue_lag_seconds_sum"
    ];

    public static async Task<WorkerRounds?> ReadAsync(HttpClient http, string[] urls)
    {
        var values = Names.ToDictionary(name => name, _ => 0.0);
        try
        {
            foreach (var url in urls)
            {
                var text = await http.GetStringAsync(url.EndsWith("/metrics", StringComparison.Ordinal) ? url : url.TrimEnd('/') + "/metrics");
                foreach (var line in text.Split('\n'))
                {
                    var space = line.IndexOf(' ');
                    if (space > 0 && values.ContainsKey(line[..space]))
                        values[line[..space]] += double.Parse(line[(space + 1)..].Trim(), CultureInfo.InvariantCulture);
                }
            }
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine("--worker-metrics: " + ex.Message);
            return null;
        }

        return new WorkerRounds(values);
    }

    public static IEnumerable<string> Report(WorkerRounds before, WorkerRounds after, double seconds)
    {
        double Delta(string name) => after.Values[name] - before.Values[name];
        var rounds = Delta("flowbit_worker_acquisition_duration_seconds_count");
        var inRounds = Delta("flowbit_worker_acquisition_duration_seconds_sum");
        var leased = Delta("flowbit_worker_jobs_acquired_total");
        var processed = Delta("flowbit_worker_processing_duration_seconds_count");
        if (rounds <= 0 || seconds <= 0)
            yield break;
        yield return $"Worker lease rounds: {rounds:N0} ({rounds / seconds:F1}/s), {inRounds / rounds * 1000:F1} ms each on average, " +
            $"{100 * inRounds / seconds:F0}% of the run inside a round; {leased:N0} jobs leased ({leased / seconds:F1}/s, {leased / rounds:F2} a round); " +
            $"{Delta("flowbit_worker_acquisition_empty_total"):N0} rounds leased nothing";
        if (processed > 0)
            yield return $"Worker jobs: ran {Delta("flowbit_worker_processing_duration_seconds_sum") / processed * 1000:F0} ms on average, " +
                $"{Delta("flowbit_worker_processing_duration_seconds_sum") / seconds:F2} slots busy on average; " +
                $"began after due on average: control {Mean("control")}, activity {Mean("activity")}";

        string Mean(string queue)
        {
            var count = Delta($"flowbit_worker_{queue}_queue_lag_seconds_count");
            return count <= 0 ? "-" : (Delta($"flowbit_worker_{queue}_queue_lag_seconds_sum") / count).ToString("F2", CultureInfo.InvariantCulture) + " s";
        }
    }
}

/// <summary>Worker jobs that finished since a time, grouped by kind, queue, and final status.</summary>
sealed record JobSummary(string Kind, string Queue, string Status, long Count, double? StartP50, double? StartP95, double? StartMax, double? RunP50)
{
    public static async Task<List<JobSummary>> ReadAsync(string connectionString, DateTime since)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        // Signal delivery jobs of a split broadcast wait for a share slot on purpose, so they get a
        // line of their own.
        await using var command = new NpgsqlCommand(
            """
            SELECT CASE WHEN "Phase" = 'deliverShare' THEN "Kind" || ' share' ELSE "Kind" END AS kind,
                   "QueueClass", "Status", count(*),
                   percentile_cont(0.5) WITHIN GROUP (ORDER BY extract(epoch FROM "StartedAt" - "DueAt")::float8),
                   percentile_cont(0.95) WITHIN GROUP (ORDER BY extract(epoch FROM "StartedAt" - "DueAt")::float8),
                   max(extract(epoch FROM "StartedAt" - "DueAt")::float8),
                   percentile_cont(0.5) WITHIN GROUP (ORDER BY extract(epoch FROM "CompletedAt" - "StartedAt")::float8)
            FROM flowbit.workflow_jobs
            WHERE "CompletedAt" >= @since
            GROUP BY 1, "QueueClass", "Status"
            ORDER BY count(*) DESC
            """, connection);
        command.Parameters.AddWithValue("since", since);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<JobSummary>();
        while (await reader.ReadAsync())
        {
            double? Nullable(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);
            rows.Add(new JobSummary(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3),
                Nullable(4), Nullable(5), Nullable(6), Nullable(7)));
        }

        return rows;
    }
}

sealed record Options(
    string[] ApiBases,
    bool Setup = false,
    string ExamplesDirectory = "examples",
    int Cases = int.MaxValue,
    int DurationSeconds = 0,
    int PurchaseUsers = 16,
    int TimerUsers = 0,
    int SignalUsers = 0,
    int RestUsers = 0,
    int Broadcast = 0,
    int BroadcastVersions = 1,
    int BroadcastUsers = 16,
    string? PgContainer = null,
    int[]? WorkerPids = null,
    string? WorkerPidFile = null,
    int[]? OtherPids = null,
    int PollMilliseconds = 1000,
    int RampSeconds = 10,
    double BoardShare = 0.2,
    bool Browse = true,
    string? ParkAt = null,
    string RestMix = "both",
    double RestFailShare = 0,
    int Webhooks = 0,
    string[]? WebhookEvents = null,
    int WebhookWaitSeconds = 600,
    int? WebhookConcurrency = null,
    bool WebhookBacklog = false,
    string[]? WorkerMetrics = null,
    int WorkerSlots = 8,
    int MiCommit = 0,
    int[]? MiSubscriptions = null,
    int MiRepeats = 10,
    int MiWarmups = 2,
    bool MiFanout = false,
    int Ping = 0,
    int? StubPort = null,
    bool StubOnly = false,
    int StubDelayMilliseconds = 100,
    (int Index, string Secret)[]? StubSecrets = null,
    bool Probe = false,
    int ProbeRepeat = 30,
    (DateTimeOffset From, DateTimeOffset To)? ProbeWindow = null,
    string[]? ProbeFilter = null,
    int CheckCopies = 0,
    bool PrintToken = false,
    string? Database = null,
    string JwtKey = "dev-only-symmetric-signing-key-change-me-please-32+",
    string Issuer = "workflow-engine-dev",
    string Audience = "workflow-engine-api",
    string Tag = "",
    bool Help = false)
{
    public static Options Parse(string[] args)
    {
        var options = new Options(["http://127.0.0.1:5017"], Tag: Guid.NewGuid().ToString("N")[..4]);
        for (var i = 0; i < args.Length; i++)
        {
            options = args[i] switch
            {
                "--api" => options with { ApiBases = List(args[++i], "--api") },
                "--setup" => options with { Setup = true },
                "--examples" => options with { ExamplesDirectory = args[++i] },
                "--cases" => options with { Cases = Number(args[++i], "--cases", 1) },
                "--duration" => options with { DurationSeconds = Number(args[++i], "--duration", 1) },
                "--users" => options with { PurchaseUsers = Math.Min(512, Number(args[++i], "--users", 0)) },
                "--timer-users" => options with { TimerUsers = Math.Min(2000, Number(args[++i], "--timer-users", 0)) },
                "--signal-users" => options with { SignalUsers = Math.Min(512, Number(args[++i], "--signal-users", 0)) },
                "--rest-users" => options with { RestUsers = Math.Min(512, Number(args[++i], "--rest-users", 0)) },
                "--broadcast" => options with { Broadcast = Number(args[++i], "--broadcast", 1) },
                "--broadcast-versions" => options with { BroadcastVersions = Math.Min(100, Number(args[++i], "--broadcast-versions", 1)) },
                "--broadcast-users" => options with { BroadcastUsers = Math.Min(512, Number(args[++i], "--broadcast-users", 1)) },
                "--pg-container" => options with { PgContainer = args[++i] },
                "--worker-pid" => options with
                {
                    WorkerPids = List(args[++i], "--worker-pid").Select(pid => Number(pid, "--worker-pid", 1)).ToArray()
                },
                "--worker-pid-file" => options with { WorkerPidFile = args[++i] },
                "--other-pid" => options with
                {
                    OtherPids = List(args[++i], "--other-pid").Select(pid => Number(pid, "--other-pid", 1)).ToArray()
                },
                "--poll-ms" => options with { PollMilliseconds = Number(args[++i], "--poll-ms", 50) },
                "--ramp" => options with { RampSeconds = Number(args[++i], "--ramp", 0) },
                "--board-share" => options with { BoardShare = Share(args[++i], "--board-share") },
                "--no-browse" => options with { Browse = false },
                "--starts-only" => options with { ParkAt = "manager" },
                "--park-at" => options with { ParkAt = OneOf(args[++i], "--park-at", "manager", "budget", "budget-claimed") },
                "--rest-mix" => options with { RestMix = OneOf(args[++i], "--rest-mix", "both", "sync", "job") },
                "--rest-fail-share" => options with { RestFailShare = Share(args[++i], "--rest-fail-share") },
                "--webhooks" => options with { Webhooks = Math.Min(100, Number(args[++i], "--webhooks", 0)) },
                "--webhook-events" => options with { WebhookEvents = List(args[++i], "--webhook-events") },
                "--webhook-wait" => options with { WebhookWaitSeconds = Number(args[++i], "--webhook-wait", 0) },
                "--webhook-concurrency" => options with
                {
                    WebhookConcurrency = Math.Min(16, Number(args[++i], "--webhook-concurrency", 1))
                },
                "--webhook-backlog" => options with { WebhookBacklog = true },
                "--worker-metrics" => options with { WorkerMetrics = List(args[++i], "--worker-metrics") },
                "--worker-slots" => options with { WorkerSlots = Number(args[++i], "--worker-slots", 1) },
                "--mi-commit" => options with { MiCommit = Math.Min(1000, Number(args[++i], "--mi-commit", 1)) },
                "--mi-subscriptions" => options with
                {
                    MiSubscriptions = List(args[++i], "--mi-subscriptions")
                        .Select(count => Math.Min(100, Number(count, "--mi-subscriptions", 0))).ToArray()
                },
                "--mi-repeats" => options with { MiRepeats = Number(args[++i], "--mi-repeats", 1) },
                "--mi-warmups" => options with { MiWarmups = Number(args[++i], "--mi-warmups", 0) },
                "--mi-fanout" => options with { MiFanout = true },
                "--ping" => options with { Ping = Number(args[++i], "--ping", 1) },
                "--stub" => options with { StubPort = Number(args[++i], "--stub", 1) },
                "--stub-only" => options with { StubOnly = true },
                "--stub-delay-ms" => options with { StubDelayMilliseconds = Number(args[++i], "--stub-delay-ms", 0) },
                "--stub-secret" => options with { StubSecrets = [.. options.StubSecrets ?? [], StubSecret(args[++i])] },
                "--probe" => options with { Probe = true },
                "--probe-repeat" => options with { ProbeRepeat = Number(args[++i], "--probe-repeat", 1) },
                "--probe-window" => options with { ProbeWindow = Window(args[++i], "--probe-window") },
                "--probe-only" => options with { ProbeFilter = List(args[++i], "--probe-only") },
                "--check-copies" => options with { CheckCopies = Number(args[++i], "--check-copies", 1) },
                "--print-token" => options with { PrintToken = true },
                "--database" => options with { Database = args[++i] },
                "--jwt-key" => options with { JwtKey = args[++i] },
                "--issuer" => options with { Issuer = args[++i] },
                "--audience" => options with { Audience = args[++i] },
                "--help" or "-h" => options with { Help = true },
                _ => throw new ArgumentException($"Unknown option '{args[i]}'.")
            };
        }

        if (options.Help || options.Setup || options.PrintToken)
            return options;
        if (options.StubOnly && options.StubPort is null)
            throw new ArgumentException("--stub-only needs --stub <port>.");
        if (options.StubSecrets is not null && !options.StubOnly)
            throw new ArgumentException("--stub-secret is for --stub-only; --webhooks registers the secrets it creates.");
        if ((options.RestUsers > 0 || options.Webhooks > 0) && options.StubPort is null)
            throw new ArgumentException("--rest-users and --webhooks need --stub <port>: the port the API and Worker were told to call.");
        if (options.CheckCopies > 0 && options.Database is null)
            throw new ArgumentException("--check-copies needs --database.");
        if (options.WebhookBacklog && (options.Webhooks == 0 || options.Database is null || options.WebhookWaitSeconds == 0))
            throw new ArgumentException("--webhook-backlog needs --webhooks, --database, and a --webhook-wait above zero.");
        if (options.Ping > 0)
            return options.Database is null ? throw new ArgumentException("--ping needs --database.") : options;
        if (options.MiCommit > 0)
        {
            if (options.Database is null)
                throw new ArgumentException("--mi-commit needs --database: it reads the events and the write-ahead log each commit adds.");
            if (options.StubPort is null)
                throw new ArgumentException("--mi-commit needs --stub <port>: its subscriptions point at the stub.");
            return options with { MiSubscriptions = options.MiSubscriptions ?? [0, 1, 100] };
        }
        if (!options.StubOnly && !options.Probe && options.CheckCopies == 0
            && options.PurchaseUsers + options.TimerUsers + options.SignalUsers + options.RestUsers + options.Broadcast == 0)
            throw new ArgumentException("Give at least one of --users, --timer-users, --signal-users, --rest-users, --broadcast, and --mi-commit a value above zero.");
        return options.Cases == int.MaxValue && options.DurationSeconds == 0
            ? options with { Cases = 500 }
            : options;
    }

    private static int Number(string value, string name, int minimum)
    {
        var number = int.Parse(value, CultureInfo.InvariantCulture);
        return number >= minimum ? number : throw new ArgumentException($"{name} must be at least {minimum}.");
    }

    private static double Share(string value, string name)
    {
        var share = double.Parse(value, CultureInfo.InvariantCulture);
        return share is >= 0 and <= 1 ? share : throw new ArgumentException($"{name} must be from 0 to 1.");
    }

    // <from>,<to> as ISO 8601 times; a time without an offset is UTC.
    private static (DateTimeOffset From, DateTimeOffset To) Window(string value, string name)
    {
        var parts = List(value, name);
        if (parts.Length != 2)
            throw new ArgumentException($"{name} needs two times, <from>,<to>.");
        var from = DateTimeOffset.Parse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUniversalTime();
        var to = DateTimeOffset.Parse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUniversalTime();
        return from < to ? (from, to) : throw new ArgumentException($"{name}: <from> must be before <to>.");
    }

    private static string OneOf(string value, string name, params string[] allowed) =>
        allowed.Contains(value, StringComparer.Ordinal)
            ? value
            : throw new ArgumentException($"{name} must be one of: {string.Join(", ", allowed)}.");

    private static string[] List(string value, string name)
    {
        var items = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return items.Length > 0 ? items : throw new ArgumentException($"{name} needs at least one value.");
    }

    // <index>=<secret>; a base64 secret can end in '=', so only the first one separates.
    private static (int Index, string Secret) StubSecret(string value)
    {
        var separator = value.IndexOf('=');
        if (separator <= 0 || separator == value.Length - 1)
            throw new ArgumentException("--stub-secret takes <index>=<secret>, such as 0=whsec_...");
        return (Number(value[..separator], "--stub-secret", 0), value[(separator + 1)..]);
    }

    public static void PrintHelp() => Console.WriteLine(
        """
        Usage: dotnet run -c Release --project Flowbit/tools/LifecycleLoadTest -- [options]

        Runs workflows from the example catalog through the HTTP API, each kind with its own
        virtual users, and reports throughput, latency, and how late timers and signals arrive.

          Purchase requests (--users): the purchase-request showcase from submission to order.
          Timer cases (--timer-users): a 30-second intermediate timer, and a task with three
            15-second reminders that is either approved at 52 s or escalated by its 1-minute deadline.
          Signal cases (--signal-users): an API throw by business key that opens a branch on an
            order, a signal end event in another workflow that interrupts it, and an API throw
            that starts an instance through a signal start event.
          REST cases (--rest-users): a service task that calls the stub inside the start request,
            and an asyncBefore service task that a Worker job runs, each followed by a task.
          A large broadcast (--broadcast): n claims of signal example 01 wait in a family of their
            own, and one API throw reaches them all as the measured window opens.

        Timer, signal, and REST job cases and the large broadcast need a running Worker. Each virtual user acts again as
        soon as its last request returns, so the result is the maximum rate, not response time at
        real usage.

        Options:
          --setup                Import and publish the eight example definitions that are missing, then exit
          --examples <dir>       Example catalog folder for --setup (default: examples)
          --users <n>            Purchase-request virtual users (default: 16; 0 runs none)
          --timer-users <n>      Timer-case virtual users (default: 0)
          --signal-users <n>     Signal-case virtual users (default: 0)
          --rest-users <n>       REST-case virtual users (default: 0); needs --stub
          --broadcast <n>        Start n claims waiting for one signal, then throw it once (default: 0)
          --broadcast-versions <k> Publish the claims' family in k versions, one delivery job set each (default: 1)
          --broadcast-users <n>  Concurrent starts while the claims are set up (default: 16)
          --pg-container <name>  PostgreSQL's Docker container, for its processor use during the broadcast or
                                 the webhook delivery
          --worker-pid <pid[,pid]> Worker process ids, for their processor use during the broadcast or delivery
          --worker-pid-file <path> A file holding the Worker process ids, read at each reading, for a Worker
                                 restarted during the run
          --other-pid <pid[,pid]> Other processes to measure the same way, such as Docker Desktop's network backend
          --cases <n>            Cases of each kind to run (default: 500 when no --duration)
          --duration <seconds>   Stop starting new cases after this time; started cases finish
          --poll-ms <n>          Inbox polling interval while waiting for the Worker (default: 1000)
          --ramp <seconds>       Spread each kind's users' first case over this time (default: 10)
          --board-share <0-1>    Share of purchase requests that go to the board vote (default: 0.2)
          --no-browse            Skip the purchase inbox page before each action and the final detail read
          --park-at <step>       Leave purchase requests open: 'manager' stops at the manager's review,
                                 assigned to one of 100 managers; 'budget' also approves, leaving an
                                 unclaimed task in the Finance pool; 'budget-claimed' then has one of
                                 ten other Finance users claim it
          --starts-only         The same as --park-at manager
          --rest-mix <mix>       both (default), sync, or job
          --rest-fail-share <0-1> Share of REST jobs whose first call gets a 503 and retries (default: 0)
          --stub <port>          Answer the REST examples' calls and webhooks on http://127.0.0.1:<port>;
                                 give the API and Worker WorkflowContext:Config:exampleApiBaseUrl with it
          --stub-delay-ms <n>    How long the stub waits before it answers (default: 100)
          --stub-only            Only run the stub, reporting each minute, until Ctrl+C
          --stub-secret <i=s>    With --stub-only, a secret the receiver /hooks/<i> verifies with; repeat it,
                                 also for one receiver, and the report says which secret verified each request
          --webhooks <n>         Create n webhook subscriptions to the stub (at most 100), turn lifecycle
                                 capture on, and afterwards archive them and restore capture
          --webhook-events <a,b> Subscribe to these event types only (default: every subscribable type)
          --webhook-concurrency <n> The subscriptions' concurrency, 1 to 16 (default: the server's, 4)
          --webhook-wait <s>     After the run, wait up to this long for deliveries to drain (default: 600; 0 skips)
          --webhook-backlog      Build the backlog first: run the cases against a Worker whose delivery is off,
                                 wait until fanout has created every delivery, then wait while the Worker is
                                 restarted with delivery on, and report the delivery window alone; needs --database
          --worker-metrics <url[,url]> Worker /metrics addresses: read once a second while webhook deliveries
                                 arrive, and before and after every run for the Workers' lease rounds
          --worker-slots <n>     The slots of all Workers together (default: 8), for the share of queue
                                 samples in which every slot ran a job; needs --database
          --mi-commit <n>        Only measure the commits of an n-child multi-instance task (at most 1,000), with
                                 no Worker running, and exit; needs --database and --stub
          --mi-subscriptions <a,b> Active subscriptions for each setting of --mi-commit (default: 0,1,100)
          --mi-repeats <n>       Measured repetitions of each setting (default: 10)
          --mi-warmups <n>       Repetitions of each setting before those (default: 2)
          --mi-fanout            After --mi-commit, one more repetition at the largest setting, timed until a
                                 Worker whose delivery is off has fanned out its events
          --ping <n>             Only time n round trips of SELECT 1 to --database on one connection, and exit
          --probe                Only time a fixed set of reads, one at a time, and exit
          --probe-repeat <n>     Timed repeats of each probe (default: 30)
          --probe-window <a,b>   The completed-visit window of the node-execution probe, as two ISO 8601
                                 times (default: the last day)
          --probe-only <a,b>     Only the probes whose names contain one of these texts
          --check-copies <n>     After sql/copy-history.sql, compare n random copies with their originals
                                 through the API, and exit; needs --database
          --print-token          Print an administrator's token for this API and exit
          --database <conn>      Npgsql connection string; reports growth, transactions, deadlocks,
                                 lock waits, and Worker jobs
          --api <url[,url]>      API base URL, or several to rotate requests across (default: http://127.0.0.1:5017)
          --jwt-key <key>        DevelopmentToken signing key (default: the API's Development key)
          --issuer <issuer>      Token issuer (default: workflow-engine-dev)
          --audience <audience>  Token audience (default: workflow-engine-api)
          -h, --help             Show this help
        """);
}

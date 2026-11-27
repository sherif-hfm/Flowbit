using System.Globalization;
using Flowbit.BrowserTests.Infrastructure;
using Flowbit.BrowserTests.Support;
using Flowbit.Shared.Dtos;
using Microsoft.Playwright;
using Xunit;

namespace Flowbit.BrowserAcceptanceTests;

/// <summary>
/// INT-02 scenarios with several Worker processes. The default Worker is stopped and two additional Workers share
/// the queue. They keep the default 60-second lease, so a scenario that kills a Worker waits for lease recovery,
/// about a minute and a half. A kill stands for every stop between the receiver's acceptance and the Worker's record
/// of it: either way the database holds a send intent with no outcome.
/// </summary>
public sealed partial class WebhookAcceptanceTests
{
    private static readonly TimeSpan RecoveryBudget = TimeSpan.FromMinutes(3);

    /// <summary>W8: two Workers share one queue, and no endpoint exceeds its subscription's concurrency.</summary>
    [Fact]
    public async Task W8_TwoWorkersShareOneQueue()
    {
        await using var scenario = await Stack.CreateScenario("webhook-w8-1440x900", 1440, 900, scenarioTimeout: TimeSpan.FromMinutes(10));
        await scenario.RunAsync("two Workers share one queue", async () =>
        {
            await SetCaptureAsync(true);
            await Stack.StopWorkerAsync();
            var workers = await StartWorkersAsync(scenario, 2);
            var before = await Task.WhenAll(workers.Select(worker => SucceededSendsAsync(worker)));
            var family = await PublishFamilyAsync("w8");
            var endpoints = Enumerable.Range(0, 9).Select(index => Receiver.Endpoint(Unique($"w8-{index}"))).ToArray();
            foreach (var endpoint in endpoints) endpoint.Delay = TimeSpan.FromMilliseconds(300);
            var subscriptions = new List<WebhookSubscriptionDto>();
            foreach (var (endpoint, index) in endpoints.Select((endpoint, index) => (endpoint, index)))
                subscriptions.Add(await SubscribeAsync(scenario, $"W8 shared queue {index}", endpoint, InstanceStarted, family.WorkflowKey, concurrency: 4));

            for (var index = 0; index < 100; index++) await Stack.SetupClient.StartInstanceAsync(family.Id);
            await UntilAsync(() => Task.FromResult(endpoints.Sum(endpoint => endpoint.SideEffects)), total => total == 900,
                "all 900 deliveries", TimeSpan.FromMinutes(4));

            // Each delivery arrived once, and no endpoint had more than its four requests in flight.
            Assert.All(endpoints, endpoint =>
            {
                Assert.Equal(100, endpoint.Requests.Count);
                Assert.Equal(100, endpoint.SideEffects);
                Assert.DoesNotContain(endpoint.Requests, request => request.Duplicate || !request.Accepted);
                Assert.InRange(endpoint.MaxInFlight, 1, 4);
            });
            // A Worker counts a send once its result is saved, which can follow the receiver's answer by a moment.
            var after = await UntilAsync(() => Task.WhenAll(workers.Select(worker => SucceededSendsAsync(worker))),
                counts => counts.Sum() - before.Sum() >= 900, "both Workers to count every send", TimeSpan.FromSeconds(30));
            for (var index = 0; index < workers.Count; index++)
                Assert.True(after[index] > before[index], $"{workers[index].Name} sent no delivery.");
            Assert.Equal(900d, after.Sum() - before.Sum());

            await ApplyIdentityAsync(scenario, "webhook-admin", AdminRoles);
            var page = await scenario.OpenUiAsync("webhooks");
            await page.Locator("#delivery-workflow-key").FillAsync(family.WorkflowKey);
            await page.Locator("#delivery-workflow-key").PressAsync("Tab");
            await page.Locator("#delivery-state").SelectOptionAsync(WebhookDeliveryStates.Succeeded);
            await page.GetByRole(AriaRole.Button, new() { Name = "Apply", Exact = true }).ClickAsync();
            var results = page.Locator("section[aria-labelledby='webhook-delivery-results-heading']");
            await Assertions.Expect(results).ToContainTextAsync("900 matching deliveries");
            foreach (var subscription in subscriptions)
                Assert.All(await DeliveriesAsync(subscription.Name), delivery => Assert.Equal(WebhookDeliveryStates.Succeeded, delivery.State));
            await WriteRecordAsync(scenario, "w8", endpoints, workers,
            [
                $"succeeded sends before {string.Join(", ", before)}; after {string.Join(", ", after)}",
                .. endpoints.Select(endpoint => $"{endpoint.Name}: {endpoint.Requests.Count} requests, most in flight {endpoint.MaxInFlight}"),
            ]);
            await CaptureAsync(scenario, "w8-succeeded");
        });
    }

    /// <summary>W9: a Worker killed after the receiver accepted; the other Worker recovers the lease and sends again.</summary>
    [Fact]
    public async Task W9_AHardStopAfterTheReceiverAccepted()
    {
        await using var scenario = await Stack.CreateScenario("webhook-w9-1440x900", 1440, 900, scenarioTimeout: TimeSpan.FromMinutes(8));
        await scenario.RunAsync("a hard stop after the receiver accepted", async () =>
        {
            await SetCaptureAsync(true);
            await Stack.StopWorkerAsync();
            // Both Workers run before the request: a start takes about as long as the 15-second send timeout.
            var workers = await StartWorkersAsync(scenario, 2);
            var family = await PublishFamilyAsync("w9");
            var endpoint = Receiver.Endpoint(Unique("w9"));
            var subscription = await SubscribeAsync(scenario, "W9 hard stop", endpoint, InstanceStarted, family.WorkflowKey, concurrency: 1);
            var held = endpoint.HoldNext();
            var instance = await Stack.SetupClient.StartInstanceAsync(family.Id);
            var first = await held.Entered.WaitAsync(TimeSpan.FromSeconds(60), ScenarioCancellation.Token);
            Assert.True(first.Accepted);
            Assert.Equal(1, endpoint.SideEffects);

            // The Worker that reports the send is killed, then the receiver's held answer is released.
            var inFlight = await Task.WhenAll(workers.Select(worker => ReadMetricAsync(worker, "flowbit_webhooks_sends_in_flight")));
            var sender = Assert.Single(workers.Where((_, index) => inFlight[index] >= 1));
            var survivor = Assert.Single(workers, worker => worker != sender);
            await sender.KillAsync();
            held.Release();

            // Once the lease has expired, the other Worker sends the delivery again with the same id and bytes.
            var both = await ReceivedAsync(endpoint, 2, "the redelivery after lease recovery", RecoveryBudget);
            var second = both[1];
            Assert.Equal((first.WebhookId, first.BodySha256), (second.WebhookId, second.BodySha256));
            Assert.True(long.Parse(second.Timestamp, CultureInfo.InvariantCulture) > long.Parse(first.Timestamp, CultureInfo.InvariantCulture));
            Assert.True(second.Accepted && second.Duplicate);
            Assert.Equal([1], second.VerifiedSecrets);
            Assert.Equal((2, 1), (endpoint.Requests.Count, endpoint.SideEffects));
            var recovered = await ReadMetricAsync(survivor, "flowbit_webhooks_leases_recovered_total");
            Assert.True(recovered >= 1);

            // The delivery's page shows an unknown first attempt and a succeeded second one.
            var delivery = await UntilAsync(async () => (await DeliveriesAsync(subscription.Name)).Single(),
                item => item.State == WebhookDeliveryStates.Succeeded, "the recovered delivery to succeed");
            await ApplyIdentityAsync(scenario, "webhook-admin", AdminRoles);
            var page = await scenario.OpenUiAsync($"webhooks/deliveries/{delivery.Id:D}");
            var attempts = page.Locator("section[aria-labelledby='delivery-attempts-heading'] tbody tr");
            await Assertions.Expect(attempts).ToHaveCountAsync(2);
            await Assertions.Expect(attempts.Nth(0)).ToContainTextAsync("Outcome unknown");
            await Assertions.Expect(attempts.Nth(1)).ToContainTextAsync("Succeeded · HTTP 200");
            await CaptureAsync(scenario, "w9-recovered-delivery");

            // The instance that raised the event is unchanged, and no workflow incident opened.
            var detail = await Stack.SetupClient.GetInstanceAsync(instance.Id);
            Assert.Equal(("running", 2), (detail.Status, detail.CurrentNodeId));
            Assert.Equal(0, await Stack.SetupClient.CountOpenIncidentsAsync(instance.Id));
            await WriteRecordAsync(scenario, "w9", [endpoint], workers,
            [
                "sends in flight while the response was held: " +
                    string.Join(", ", workers.Select((worker, index) => $"{worker.Name} {inFlight[index]}")),
                $"killed {sender.Name}; leases recovered by {survivor.Name}: {recovered}",
            ]);
        });
    }

    /// <summary>W10: a Worker lost during a run of 300 deliveries, then replaced.</summary>
    [Fact]
    public async Task W10_AWorkerLostDuringARunThenReplaced()
    {
        await using var scenario = await Stack.CreateScenario("webhook-w10-1440x900", 1440, 900, scenarioTimeout: TimeSpan.FromMinutes(10));
        await scenario.RunAsync("a Worker lost during a run, then replaced", async () =>
        {
            await SetCaptureAsync(true);
            await Stack.StopWorkerAsync();
            var workers = await StartWorkersAsync(scenario, 2);
            var family = await PublishFamilyAsync("w10");
            var endpoints = Enumerable.Range(0, 3).Select(index => Receiver.Endpoint(Unique($"w10-{index}"))).ToArray();
            foreach (var endpoint in endpoints) endpoint.Delay = TimeSpan.FromMilliseconds(200);
            var subscriptions = new List<WebhookSubscriptionDto>();
            foreach (var (endpoint, index) in endpoints.Select((endpoint, index) => (endpoint, index)))
                subscriptions.Add(await SubscribeAsync(scenario, $"W10 lost Worker {index}", endpoint, InstanceStarted, family.WorkflowKey, concurrency: 4));

            for (var index = 0; index < 100; index++) await Stack.SetupClient.StartInstanceAsync(family.Id);
            await UntilAsync(() => Task.FromResult(endpoints.Sum(endpoint => endpoint.Requests.Count)), count => count >= 60,
                "60 receipts", TimeSpan.FromMinutes(2));
            await workers[0].KillAsync();

            // Worker 2 finishes the rest: every delivery succeeds and every event's side effect happens once.
            await UntilAsync(() => Task.FromResult(endpoints.Sum(endpoint => endpoint.SideEffects)), total => total == 300,
                "every side effect", RecoveryBudget + TimeSpan.FromMinutes(1));
            foreach (var subscription in subscriptions)
            {
                var deliveries = await UntilAsync(() => DeliveriesAsync(subscription.Name),
                    items => items.Count == 100 && items.All(item => item.State == WebhookDeliveryStates.Succeeded),
                    $"every delivery of {subscription.Name} to succeed");
                Assert.Equal(100, deliveries.Count);
            }
            var repeats = endpoints.SelectMany(endpoint => endpoint.Requests.Where(request => request.Duplicate)).ToArray();
            Assert.InRange(repeats.Length, 0, 12);
            foreach (var repeat in repeats)
            {
                var subscription = subscriptions[Array.FindIndex(endpoints, endpoint => endpoint.Requests.Contains(repeat))];
                var delivery = (await DeliveriesAsync(subscription.Name)).Single(item => item.EventId.ToString("D") == repeat.WebhookId);
                var attempts = await Stack.SetupClient.ListWebhookDeliveryAttemptsAsync(delivery.Id);
                Assert.Equal(WebhookOutcomeCodes.OutcomeUnknown, attempts.Items.OrderBy(item => item.AttemptNumber).First().Outcome);
            }

            // A new Worker starts, and the next 20 events are delivered once each.
            var replacement = await Stack.StartAdditionalWorkerAsync();
            scenario.OnCleanup(replacement.StopAsync);
            workers.Add(replacement);
            var sideEffectsBefore = endpoints.Select(endpoint => endpoint.SideEffects).ToArray();
            var requestsBefore = endpoints.Select(endpoint => endpoint.Requests.Count).ToArray();
            for (var index = 0; index < 20; index++) await Stack.SetupClient.StartInstanceAsync(family.Id);
            await UntilAsync(() => Task.FromResult(endpoints.Sum(endpoint => endpoint.SideEffects)), total => total == 360,
                "the next 20 events at every endpoint");
            for (var index = 0; index < endpoints.Length; index++)
            {
                Assert.Equal(20, endpoints[index].SideEffects - sideEffectsBefore[index]);
                Assert.Equal(20, endpoints[index].Requests.Count - requestsBefore[index]);
            }
            await WriteRecordAsync(scenario, "w10", endpoints, workers,
                [$"killed {workers[0].Name} at 60 receipts; repeated receipts of the first 300 deliveries: {repeats.Length}"]);
        });
    }

    private async Task<List<OwnedWorker>> StartWorkersAsync(BrowserScenario scenario, int count)
    {
        var workers = new List<OwnedWorker>();
        for (var index = 0; index < count; index++)
        {
            var worker = await Stack.StartAdditionalWorkerAsync();
            workers.Add(worker);
            scenario.OnCleanup(worker.StopAsync);
        }
        return workers;
    }

    private static async Task<double> SucceededSendsAsync(OwnedWorker worker) =>
        await ReadMetricAsync(worker, "flowbit_webhooks_attempts_total{outcome=\"succeeded\"}");

    /// <summary>One value of a Worker's /metrics, or 0 when the series is not printed yet.</summary>
    private static async Task<double> ReadMetricAsync(OwnedWorker worker, string series)
    {
        using var http = new HttpClient();
        var text = await http.GetStringAsync(new Uri(new Uri(worker.HealthAddress), "/metrics"), ScenarioCancellation.Token);
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith(series + " ", StringComparison.Ordinal))
                return double.Parse(line[(series.Length + 1)..].Trim(), CultureInfo.InvariantCulture);
        }
        return 0;
    }

    /// <summary>
    /// Keeps the receiver's record, every Worker's log, and the metrics the scenario read beside its screenshots:
    /// the scenario's own notes, then the webhook series of each Worker that still runs.
    /// </summary>
    private static async Task WriteRecordAsync(
        BrowserScenario scenario, string name, IEnumerable<WebhookEndpoint> endpoints, IEnumerable<OwnedWorker> workers, IEnumerable<string> notes)
    {
        var lines = endpoints.SelectMany(endpoint => endpoint.Requests.Select(request =>
            $"{endpoint.Name}\t{request.Sequence}\t{request.ArrivedAt:O}\t{request.WebhookId}\t{request.Timestamp}\t{request.BodySha256}\t" +
            $"{request.Status}\t{(request.Duplicate ? "repeat" : "first")}\t{string.Join(',', request.VerifiedSecrets)}"));
        await File.WriteAllLinesAsync(Path.Combine(scenario.ArtifactDirectory, $"{name}-receiver.tsv"), lines);
        var metrics = new List<string>(notes);
        using var http = new HttpClient();
        foreach (var worker in workers)
        {
            await File.WriteAllLinesAsync(Path.Combine(scenario.ArtifactDirectory, $"{name}-{worker.Name}.log"), worker.OutputLines);
            if (!worker.IsRunning)
            {
                metrics.Add($"{worker.Name}: not running");
                continue;
            }
            var text = await http.GetStringAsync(new Uri(new Uri(worker.HealthAddress), "/metrics"), ScenarioCancellation.Token);
            metrics.Add($"{worker.Name} /metrics:");
            metrics.AddRange(text.Split('\n').Where(line => line.StartsWith("flowbit_webhooks_", StringComparison.Ordinal)).Select(line => "  " + line.TrimEnd()));
        }
        await File.WriteAllLinesAsync(Path.Combine(scenario.ArtifactDirectory, $"{name}-metrics.txt"), metrics);
    }
}

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Flowbit.BrowserTests.Infrastructure;
using Flowbit.BrowserTests.Support;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;
using Microsoft.Playwright;
using Xunit;

namespace Flowbit.BrowserAcceptanceTests;

/// <summary>
/// INT-02: the lifecycle webhook subscription and delivery lifecycle through real API, UI, and Worker processes,
/// delivering to the fixture's verifying receiver. Each scenario has its own workflow family, receiver endpoints,
/// and subscriptions, archives its subscriptions in cleanup, and sets the shared capture switch it needs through
/// the API before it begins. Setup goes through authenticated HTTP or the pages; results are read through the API,
/// the pages, the receiver's record, and each Worker's /metrics, never from the database.
/// </summary>
[Collection(WebhookAcceptanceCollection.Name)]
public sealed partial class WebhookAcceptanceTests(WebhookAcceptanceFixture fixture)
{
    private static readonly TimeSpan ScenarioBudget = TimeSpan.FromMinutes(8);
    private static readonly TimeSpan DeliveryBudget = TimeSpan.FromSeconds(90);
    private static readonly string[] AdminRoles = ["admin"];
    private static readonly string[] InstanceStarted = [LifecycleEventTypes.InstanceStarted];
    private const string PermissionMessage = "This identity does not have the settings administrator role required for webhooks.";
    private BrowserStackFixture Stack => fixture.Stack;
    private WebhookReceiverService Receiver => fixture.Receiver;

    /// <summary>W1: create, test, and activate a subscription from the page.</summary>
    [Theory]
    [InlineData(1440, 900)]
    [InlineData(1024, 768)]
    [InlineData(390, 844)]
    public async Task W1_CreateTestAndActivateFromThePage(int width, int height)
    {
        await using var scenario = await Stack.CreateScenario($"webhook-w1-{width}x{height}", width, height, scenarioTimeout: ScenarioBudget);
        await scenario.RunAsync("create, test, and activate", async () =>
        {
            await Stack.StartWorkerAsync();
            await SetCaptureAsync(false);
            var family = await PublishFamilyAsync("w1");
            var endpoint = Receiver.Endpoint(Unique("w1"));
            var name = $"W1 receiver {width}x{height} {Guid.NewGuid().ToString("N")[..6]}";
            await ApplyIdentityAsync(scenario, "webhook-admin", AdminRoles);
            var page = await scenario.OpenUiAsync("webhooks");
            scenario.OnCleanup(() => ArchiveByNameAsync(name));

            var warning = page.Locator(".alert-warning", new() { HasText = "Lifecycle capture is off." });
            await Assertions.Expect(warning).ToBeVisibleAsync();

            // The form opens with focus on the name; a new subscription is created paused.
            await page.GetByRole(AriaRole.Button, new() { Name = "Add subscription" }).ClickAsync();
            await Assertions.Expect(page.Locator("#webhook-name")).ToBeFocusedAsync();
            await page.Keyboard.TypeAsync(name, new() { Delay = 10 });
            await page.Locator("#webhook-url").FillAsync(Receiver.UrlFor(endpoint.Name));
            await page.Locator("label[for='webhook-event-instance-started']").ClickAsync();
            await page.Locator("label[for='webhook-event-task-created']").ClickAsync();
            await page.Locator("#webhook-workflow-key").FillAsync(family.WorkflowKey);
            await Assertions.Expect(page.Locator("#webhook-name")).ToHaveValueAsync(name);
            await AssertNoHorizontalOverflowAsync(page);
            await page.GetByRole(AriaRole.Button, new() { Name = "Create paused and reveal secret" }).ClickAsync();

            // Focus moves to the one-time secret, which the receiver is given.
            var secretPanel = page.Locator("section[aria-labelledby='webhook-secret-heading']");
            await Assertions.Expect(secretPanel).ToBeFocusedAsync();
            var secret = (await page.Locator("#webhook-one-time-secret").InnerTextAsync()).Trim();
            Assert.StartsWith("whsec_", secret, StringComparison.Ordinal);
            endpoint.AddSecret(secret);
            var row = SubscriptionRow(page, name);
            await Assertions.Expect(row.Locator(".status-badge")).ToHaveTextAsync("Paused");
            await AssertNoHorizontalOverflowAsync(page);
            await CaptureAsync(scenario, "w1-secret-panel", page.Locator("#webhook-one-time-secret"));

            // After the panel is dismissed, and after a reload, the secret is nowhere on the page.
            await secretPanel.GetByRole(AriaRole.Button, new() { Name = "I saved it" }).ClickAsync();
            await Assertions.Expect(secretPanel).ToHaveCountAsync(0);
            Assert.DoesNotContain(secret, await page.ContentAsync(), StringComparison.Ordinal);
            await page.ReloadAsync(new() { WaitUntil = WaitUntilState.Load });
            await WaitForInteractiveAsync(page);
            await Assertions.Expect(row).ToBeVisibleAsync();
            Assert.DoesNotContain(secret, await page.ContentAsync(), StringComparison.Ordinal);

            // A test event is delivered while the subscription is paused, and the receiver verifies it.
            await row.GetByRole(AriaRole.Button, new() { Name = "Send test event" }).ClickAsync();
            await Assertions.Expect(page.Locator(".alert-success")).ToContainTextAsync($"Queued a signed test event for {name}.");
            var test = (await ReceivedAsync(endpoint, 1, "the test event"))[0];
            Assert.Equal((LifecycleEventTypes.WebhookTest, true), (test.EventType, test.Accepted));
            Assert.Equal([1], test.VerifiedSecrets);

            // The warning's link leads to Engine settings, where capture is turned on.
            await warning.GetByRole(AriaRole.Link, new() { Name = "Engine settings", Exact = true }).ClickAsync();
            await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Engine settings", Level = 1 })).ToBeVisibleAsync();
            await WaitForInteractiveAsync(page);
            await page.Locator("#engine-setting-filter").FillAsync("Webhooks.CaptureEnabled");
            var captureRow = page.Locator("tbody tr", new() { HasText = "Webhooks.CaptureEnabled" });
            await captureRow.GetByRole(AriaRole.Button, new() { Name = "Edit", Exact = true }).ClickAsync();
            await page.Locator("#engine-setting-value").SelectOptionAsync("true");
            await page.GetByRole(AriaRole.Button, new() { Name = "Save changes", Exact = true }).ClickAsync();
            await Assertions.Expect(page.Locator(".alert-success")).ToContainTextAsync("updated");
            Assert.True((await Stack.SetupClient.GetWebhookEventCatalogAsync()).Capture.Enabled);

            // After Resume, a started instance delivers instance.started and task.created.
            page = await scenario.OpenUiAsync("webhooks");
            await Assertions.Expect(page.GetByText("Lifecycle capture is off.", new() { Exact = true })).ToHaveCountAsync(0);
            await row.GetByRole(AriaRole.Button, new() { Name = "Resume" }).ClickAsync();
            await Assertions.Expect(page.Locator(".alert-success")).ToContainTextAsync($"Resumed {name}.");
            await Assertions.Expect(row.Locator(".status-badge")).ToHaveTextAsync("Active");
            var instance = await Stack.SetupClient.StartInstanceAsync(family.Id);
            var received = await ReceivedAsync(endpoint, 3, "instance.started and task.created");
            Assert.Equal(
                [LifecycleEventTypes.InstanceStarted, LifecycleEventTypes.TaskCreated],
                received.Skip(1).Select(item => item.EventType).Order(StringComparer.Ordinal));
            Assert.All(received, item => Assert.True(item.Accepted && item.VerifiedSecrets.SequenceEqual([1])));
            var started = received.Skip(1).Single(item => item.EventType == LifecycleEventTypes.InstanceStarted);

            // The delivery's page shows the body byte for byte as the receiver got it, and one succeeded attempt.
            var delivery = await UntilAsync(
                async () => (await DeliveriesAsync(name)).FirstOrDefault(item => item.EventId.ToString("D") == started.WebhookId),
                item => item is { State: WebhookDeliveryStates.Succeeded }, "the instance.started delivery to succeed");
            await row.GetByRole(AriaRole.Button, new() { Name = "Deliveries" }).ClickAsync();
            var link = page.Locator($"a[href='webhooks/deliveries/{delivery!.Id:D}']");
            await Assertions.Expect(link).ToHaveTextAsync("Instance started");
            await link.ClickAsync();
            await WaitForInteractiveAsync(page);
            await Assertions.Expect(page.Locator("#delivery-summary-heading")).ToHaveTextAsync($"Instance started to {name}");
            await page.Locator("summary", new() { HasText = "Exact signed body" }).ClickAsync();
            var body = page.Locator("details pre code");
            await Assertions.Expect(body).ToBeVisibleAsync();
            Assert.Equal(started.BodyText, await body.TextContentAsync());
            var attempts = page.Locator("section[aria-labelledby='delivery-attempts-heading'] tbody tr");
            await Assertions.Expect(attempts).ToHaveCountAsync(1);
            await Assertions.Expect(attempts.First).ToContainTextAsync("Succeeded · HTTP 200");
            Assert.Contains($"\"instanceId\":{instance.Id}", started.BodyText, StringComparison.Ordinal);
            await AssertNoHorizontalOverflowAsync(page);
            await CaptureAsync(scenario, "w1-delivery");
        });
    }

    /// <summary>W2: a retryable failure retries by itself, a receiver backoff holds and resumes, and single retry and discard.</summary>
    [Fact]
    public async Task W2_FailuresRetryAndSettleOneAtATime()
    {
        await using var scenario = await Stack.CreateScenario("webhook-w2-1440x900", 1440, 900, scenarioTimeout: TimeSpan.FromMinutes(10));
        await scenario.RunAsync("failures and retries", async () =>
        {
            await Stack.StartWorkerAsync();
            await SetCaptureAsync(true);
            await ApplyIdentityAsync(scenario, "webhook-admin", AdminRoles);

            // A 500 once: a scheduled retry, then success with nobody acting, the same webhook-id and body.
            var once = await PublishFamilyAsync("w2-once");
            var onceEndpoint = Receiver.Endpoint(Unique("w2-once"));
            var onceSubscription = await SubscribeAsync(scenario, "W2 retry once", onceEndpoint, InstanceStarted, once.WorkflowKey);
            onceEndpoint.Script(500);
            var page = await scenario.OpenUiAsync("webhooks");
            await ShowDeliveriesOfAsync(page, onceSubscription.Name);
            await Stack.SetupClient.StartInstanceAsync(once.Id);
            await ReceivedAsync(onceEndpoint, 1, "the first attempt");
            var scheduled = await UntilAsync(async () => (await DeliveriesAsync(onceSubscription.Name)).SingleOrDefault(),
                item => item is { State: WebhookDeliveryStates.RetryScheduled }, "the scheduled retry");
            await RefreshAsync(page);
            var deliveryRow = DeliveryRow(page, scheduled!.Id);
            await Assertions.Expect(deliveryRow.Locator(".status-badge")).ToHaveTextAsync("Retry scheduled");
            await CaptureAsync(scenario, "w2-retry-scheduled");
            var both = await ReceivedAsync(onceEndpoint, 2, "the automatic retry", TimeSpan.FromSeconds(60));
            Assert.Equal((500, 200), (both[0].Status, both[1].Status));
            Assert.Equal((both[0].WebhookId, both[0].BodySha256), (both[1].WebhookId, both[1].BodySha256));
            Assert.Equal(1, onceEndpoint.SideEffects);
            await UntilAsync(() => Stack.SetupClient.GetWebhookDeliveryAsync(scheduled.Id),
                item => item.Delivery.State == WebhookDeliveryStates.Succeeded, "the retried delivery to succeed");
            Assert.Equal(2, (await Stack.SetupClient.ListWebhookDeliveryAttemptsAsync(scheduled.Id)).TotalCount);
            await RefreshAsync(page);
            await Assertions.Expect(deliveryRow.Locator(".status-badge")).ToHaveTextAsync("Succeeded");

            // Five 503s start a backoff that the subscription's row shows; a probe then succeeds and the rest follow.
            var backoff = await PublishFamilyAsync("w2-backoff");
            var backoffEndpoint = Receiver.Endpoint(Unique("w2-backoff"));
            var backoffSubscription = await SubscribeAsync(scenario, "W2 backoff", backoffEndpoint, InstanceStarted, backoff.WorkflowKey, concurrency: 1);
            backoffEndpoint.Script(503, 503, 503, 503, 503);
            for (var index = 0; index < 5; index++) await Stack.SetupClient.StartInstanceAsync(backoff.Id);
            await ReceivedAsync(backoffEndpoint, 5, "five refused deliveries", TimeSpan.FromSeconds(120));
            var backoffRow = SubscriptionRow(page, backoffSubscription.Name);
            await UntilAsync(async () => { await RefreshAsync(page); return await backoffRow.InnerTextAsync(); },
                text => text.Contains("Backing off until", StringComparison.Ordinal) || text.Contains("Probing one request", StringComparison.Ordinal),
                "the subscription's row to show the backoff");
            await CaptureAsync(scenario, "w2-backoff");
            await UntilAsync(() => Task.FromResult(backoffEndpoint.SideEffects), count => count == 5,
                "the probe and the held deliveries to succeed", TimeSpan.FromMinutes(3));
            await RefreshAsync(page);
            await Assertions.Expect(backoffRow).ToContainTextAsync("Healthy");

            // A 400 fails at once; Retry on its row delivers it after the receiver is fixed, and a double click sends
            // one request. A second failed delivery is discarded from its row and nothing more is sent.
            var rejected = await PublishFamilyAsync("w2-rejected");
            var rejectedEndpoint = Receiver.Endpoint(Unique("w2-rejected"));
            var rejectedSubscription = await SubscribeAsync(scenario, "W2 rejected", rejectedEndpoint, InstanceStarted, rejected.WorkflowKey);
            rejectedEndpoint.Script(400, 400);
            await Stack.SetupClient.StartInstanceAsync(rejected.Id);
            await Stack.SetupClient.StartInstanceAsync(rejected.Id);
            var failed = await UntilAsync(() => DeliveriesAsync(rejectedSubscription.Name),
                items => items.Count == 2 && items.All(item => item.State == WebhookDeliveryStates.Failed), "two rejected deliveries");
            Assert.All(failed, item => Assert.Equal("receiver_rejected", item.FailureCode));
            await ShowDeliveriesOfAsync(page, rejectedSubscription.Name);
            var retried = DeliveryRow(page, failed[0].Id);
            var discarded = DeliveryRow(page, failed[1].Id);
            await Assertions.Expect(retried).ToContainTextAsync("receiver_rejected");
            var retryPath = $"/api/webhook-deliveries/{failed[0].Id:D}/retry";
            await retried.GetByRole(AriaRole.Button, new() { Name = "Retry", Exact = true }).DblClickAsync();
            await Assertions.Expect(page.Locator(".alert-success")).ToContainTextAsync("Queued the delivery in a new retry generation");
            await ReceivedAsync(rejectedEndpoint, 3, "the retried delivery");
            Assert.Single(Stack.ApiProxy.Requests, request => request.Method == "POST" && request.PathAndQuery == retryPath);
            await UntilAsync(() => Stack.SetupClient.GetWebhookDeliveryAsync(failed[0].Id),
                item => item.Delivery is { State: WebhookDeliveryStates.Succeeded, RetryGeneration: 2 }, "the retried delivery to succeed in its second generation");
            scenario.ExpectDialogOnce("confirm", "Discard this delivery? It will never be sent.", accept: true);
            await discarded.GetByRole(AriaRole.Button, new() { Name = "Discard", Exact = true }).ClickAsync();
            await Assertions.Expect(page.Locator(".alert-success")).ToContainTextAsync("Discarded the delivery.");
            await Assertions.Expect(discarded.Locator(".status-badge")).ToHaveTextAsync("Discarded");
            await Assertions.Expect(discarded.GetByRole(AriaRole.Button)).ToHaveCountAsync(0);
            await Task.Delay(TimeSpan.FromSeconds(5), ScenarioCancellation.Token);
            Assert.Equal(3, rejectedEndpoint.Requests.Count);
            Assert.Equal(WebhookDeliveryStates.Discarded, (await Stack.SetupClient.GetWebhookDeliveryAsync(failed[1].Id)).Delivery.State);
            await AssertNoHorizontalOverflowAsync(page);
            await CaptureAsync(scenario, "w2-retried-and-discarded");
        });
    }

    /// <summary>W3: bulk retry and bulk discard of a filtered group, each confirmed in the page.</summary>
    [Fact]
    public async Task W3_BulkRetryAndDiscardAFilteredGroup()
    {
        await using var scenario = await Stack.CreateScenario("webhook-w3-1440x900", 1440, 900, scenarioTimeout: ScenarioBudget);
        await scenario.RunAsync("bulk recovery", async () =>
        {
            await Stack.StartWorkerAsync();
            await SetCaptureAsync(true);
            await ApplyIdentityAsync(scenario, "webhook-admin", AdminRoles);
            var family = await PublishFamilyAsync("w3");
            var endpoint = Receiver.Endpoint(Unique("w3"));
            var subscription = await SubscribeAsync(scenario, "W3 bulk", endpoint, InstanceStarted, family.WorkflowKey);

            // Twelve deliveries fail with 400; the filtered bulk Retry confirms the count and retries all twelve.
            endpoint.Script(Enumerable.Repeat(400, 12).ToArray());
            for (var index = 0; index < 12; index++) await Stack.SetupClient.StartInstanceAsync(family.Id);
            await UntilAsync(() => DeliveriesAsync(subscription.Name),
                items => items.Count(item => item.State == WebhookDeliveryStates.Failed) == 12, "twelve failed deliveries");
            var page = await scenario.OpenUiAsync("webhooks");
            await page.Locator("#delivery-subscription").SelectOptionAsync(subscription.Id.ToString("D"));
            await page.Locator("#delivery-failure").FillAsync("receiver_rejected");
            await page.Locator("#delivery-failure").PressAsync("Tab");
            await page.GetByRole(AriaRole.Button, new() { Name = "Apply", Exact = true }).ClickAsync();
            await Assertions.Expect(page.Locator("section[aria-labelledby='webhook-delivery-results-heading']")).ToContainTextAsync("12 matching deliveries");
            await page.GetByRole(AriaRole.Button, new() { Name = "Retry failed…" }).ClickAsync();
            var confirmation = page.Locator("[role='alertdialog']");
            await Assertions.Expect(confirmation).ToBeFocusedAsync();
            await Assertions.Expect(confirmation).ToContainTextAsync($"Retry 12 failed deliveries of {subscription.Name} matching the current filters");
            await CaptureAsync(scenario, "w3-bulk-retry-confirmation");
            await confirmation.GetByRole(AriaRole.Button, new() { Name = "Retry deliveries" }).ClickAsync();
            await Assertions.Expect(page.Locator(".alert-success")).ToContainTextAsync("Retried 12 of 12 matching deliveries.");
            await UntilAsync(() => Task.FromResult(endpoint.SideEffects), count => count == 12, "the receiver to accept all twelve");
            Assert.All(endpoint.Requests, item => Assert.Equal([1], item.VerifiedSecrets));

            // A second group fails and is settled by bulk Discard; the receiver gets nothing more.
            endpoint.Script(Enumerable.Repeat(400, 12).ToArray());
            for (var index = 0; index < 12; index++) await Stack.SetupClient.StartInstanceAsync(family.Id);
            await UntilAsync(() => DeliveriesAsync(subscription.Name),
                items => items.Count(item => item.State == WebhookDeliveryStates.Failed) == 12, "the second group to fail");
            var requestsBefore = endpoint.Requests.Count;
            await RefreshAsync(page);
            await page.GetByRole(AriaRole.Button, new() { Name = "Discard queued and failed…" }).ClickAsync();
            await Assertions.Expect(confirmation).ToBeFocusedAsync();
            await Assertions.Expect(confirmation).ToContainTextAsync($"Discard 12 pending, scheduled, and failed deliveries of {subscription.Name}");
            await confirmation.GetByRole(AriaRole.Button, new() { Name = "Discard deliveries" }).ClickAsync();
            await Assertions.Expect(page.Locator(".alert-success")).ToContainTextAsync("Discarded 12 of 12 matching deliveries.");
            await Task.Delay(TimeSpan.FromSeconds(5), ScenarioCancellation.Token);
            Assert.Equal(requestsBefore, endpoint.Requests.Count);
            var all = await DeliveriesAsync(subscription.Name);
            Assert.Equal((12, 12), (all.Count(item => item.State == WebhookDeliveryStates.Succeeded), all.Count(item => item.State == WebhookDeliveryStates.Discarded)));
            await page.Locator("#delivery-failure").FillAsync(string.Empty);
            await page.Locator("#delivery-failure").PressAsync("Tab");
            await page.Locator("#delivery-state").SelectOptionAsync(WebhookDeliveryStates.Discarded);
            await page.GetByRole(AriaRole.Button, new() { Name = "Apply", Exact = true }).ClickAsync();
            await Assertions.Expect(page.Locator("section[aria-labelledby='webhook-delivery-results-heading']")).ToContainTextAsync("12 matching deliveries");
            await AssertNoHorizontalOverflowAsync(page);
            await CaptureAsync(scenario, "w3-bulk-discarded");
            await page.SetViewportSizeAsync(390, 844);
            await AssertNoHorizontalOverflowAsync(page);
            await CaptureAsync(scenario, "w3-bulk-discarded-390x844");
        });
    }

    /// <summary>W4: a rotation with an overlap signs twice, a second rotation is refused, and revocation leaves one signature.</summary>
    [Fact]
    public async Task W4_RotationSignsTwiceUntilThePreviousKeyIsRevoked()
    {
        await using var scenario = await Stack.CreateScenario("webhook-w4-1440x900", 1440, 900, scenarioTimeout: ScenarioBudget);
        await scenario.RunAsync("rotation and revocation", async () =>
        {
            await Stack.StartWorkerAsync();
            await SetCaptureAsync(true);
            await ApplyIdentityAsync(scenario, "webhook-admin", AdminRoles);
            var family = await PublishFamilyAsync("w4");
            var endpoint = Receiver.Endpoint(Unique("w4"));
            var subscription = await SubscribeAsync(scenario, "W4 rotation", endpoint, InstanceStarted, family.WorkflowKey);
            var page = await scenario.OpenUiAsync("webhooks");
            var row = SubscriptionRow(page, subscription.Name);

            await row.GetByRole(AriaRole.Button, new() { Name = "Rotate secret" }).ClickAsync();
            await Assertions.Expect(page.Locator("#webhook-overlap")).ToBeFocusedAsync();
            await Assertions.Expect(page.Locator("#webhook-overlap")).ToHaveValueAsync("3600");
            await page.GetByRole(AriaRole.Button, new() { Name = "Rotate and reveal secret" }).ClickAsync();
            var secretPanel = page.Locator("section[aria-labelledby='webhook-secret-heading']");
            await Assertions.Expect(secretPanel).ToBeFocusedAsync();
            var rotated = (await page.Locator("#webhook-one-time-secret").InnerTextAsync()).Trim();
            endpoint.AddSecret(rotated);
            await CaptureAsync(scenario, "w4-rotated", page.Locator("#webhook-one-time-secret"));
            await secretPanel.GetByRole(AriaRole.Button, new() { Name = "I saved it" }).ClickAsync();

            // During the overlap a delivery carries two signatures, verified by the old and the new secret.
            await Stack.SetupClient.StartInstanceAsync(family.Id);
            var overlapping = (await ReceivedAsync(endpoint, 1, "a delivery during the overlap"))[0];
            Assert.Equal((2, true), (overlapping.SignatureCount, overlapping.Accepted));
            Assert.Equal([1, 2], overlapping.VerifiedSecrets);

            // A second rotation during the overlap is refused with the conflict message.
            await row.GetByRole(AriaRole.Button, new() { Name = "Rotate secret" }).ClickAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Rotate and reveal secret" }).ClickAsync();
            var rotateForm = page.Locator("section[aria-labelledby='webhook-rotate-heading']");
            await Assertions.Expect(rotateForm.Locator(".alert-danger"))
                .ToContainTextAsync("The previous signing key is still in its overlap window. Revoke it before rotating again.");
            await Assertions.Expect(secretPanel).ToHaveCountAsync(0);
            await CaptureAsync(scenario, "w4-second-rotation-refused");
            await rotateForm.GetByRole(AriaRole.Button, new() { Name = "Cancel" }).ClickAsync();

            // After the previous key is revoked, a delivery carries one signature, which only the new secret verifies.
            scenario.ExpectDialogOnce("confirm", $"Stop signing with the previous key of {subscription.Name} now?", accept: true);
            await row.GetByRole(AriaRole.Button, new() { Name = "Revoke previous key" }).ClickAsync();
            await Assertions.Expect(page.Locator(".alert-success")).ToContainTextAsync($"Revoked the previous signing key of {subscription.Name}.");
            await Assertions.Expect(row.GetByRole(AriaRole.Button, new() { Name = "Revoke previous key" })).ToHaveCountAsync(0);
            await Stack.SetupClient.StartInstanceAsync(family.Id);
            var single = (await ReceivedAsync(endpoint, 2, "a delivery after the revocation"))[1];
            Assert.Equal((1, true), (single.SignatureCount, single.Accepted));
            Assert.Equal([2], single.VerifiedSecrets);
            await AssertNoHorizontalOverflowAsync(page);
        });
    }

    /// <summary>W5: deliveries keep their captured destination, and a pause neither matches new events nor backfills them.</summary>
    [Fact]
    public async Task W5_EditPauseAndCapturedDestinations()
    {
        await using var scenario = await Stack.CreateScenario("webhook-w5-1440x900", 1440, 900, scenarioTimeout: ScenarioBudget);
        await scenario.RunAsync("edit, pause, and captured destinations", async () =>
        {
            await SetCaptureAsync(true);
            await Stack.StartWorkerAsync();
            await ApplyIdentityAsync(scenario, "webhook-admin", AdminRoles);
            var family = await PublishFamilyAsync("w5");
            var oldEndpoint = Receiver.Endpoint(Unique("w5-old"));
            var newEndpoint = Receiver.Endpoint(Unique("w5-new"));
            var subscription = await SubscribeAsync(scenario, "W5 destinations", oldEndpoint, InstanceStarted, family.WorkflowKey);
            foreach (var key in oldEndpoint.Secrets) newEndpoint.AddSecret(key);

            // With the Worker stopped, three instances start, the URL changes, and three more start.
            await Stack.StopWorkerAsync();
            var before = new List<long>();
            for (var index = 0; index < 3; index++) before.Add((await Stack.SetupClient.StartInstanceAsync(family.Id)).Id);
            var page = await scenario.OpenUiAsync("webhooks");
            var row = SubscriptionRow(page, subscription.Name);
            await row.GetByRole(AriaRole.Button, new() { Name = "Edit", Exact = true }).ClickAsync();
            await Assertions.Expect(page.Locator("#webhook-name")).ToBeFocusedAsync();
            await page.Locator("#webhook-url").FillAsync(Receiver.UrlFor(newEndpoint.Name));
            await page.GetByRole(AriaRole.Button, new() { Name = "Save subscription" }).ClickAsync();
            await Assertions.Expect(page.Locator(".alert-success")).ToContainTextAsync($"Saved {subscription.Name}.");
            await Assertions.Expect(row).ToContainTextAsync("revision 2");
            var after = new List<long>();
            for (var index = 0; index < 3; index++) after.Add((await Stack.SetupClient.StartInstanceAsync(family.Id)).Id);

            // Once the Worker starts, the first three arrive at the old endpoint and the next three at the new one.
            await Stack.StartWorkerAsync();
            await ReceivedAsync(oldEndpoint, 3, "the three earlier events at the old endpoint");
            await ReceivedAsync(newEndpoint, 3, "the three later events at the new endpoint");
            Assert.Equal(before.Order(), oldEndpoint.Requests.Select(InstanceOf).Order());
            Assert.Equal(after.Order(), newEndpoint.Requests.Select(InstanceOf).Order());
            Assert.All(oldEndpoint.Requests.Concat(newEndpoint.Requests), item => Assert.True(item.Accepted));

            // While paused, new instances raise no deliveries and a test event is still delivered; after Resume nothing
            // from the pause arrives.
            await row.GetByRole(AriaRole.Button, new() { Name = "Pause" }).ClickAsync();
            await Assertions.Expect(row.Locator(".status-badge")).ToHaveTextAsync("Paused");
            for (var index = 0; index < 2; index++) await Stack.SetupClient.StartInstanceAsync(family.Id);
            await row.GetByRole(AriaRole.Button, new() { Name = "Send test event" }).ClickAsync();
            var test = (await ReceivedAsync(newEndpoint, 4, "the test event while paused"))[3];
            Assert.Equal(LifecycleEventTypes.WebhookTest, test.EventType);
            await row.GetByRole(AriaRole.Button, new() { Name = "Resume" }).ClickAsync();
            await Assertions.Expect(row.Locator(".status-badge")).ToHaveTextAsync("Active");
            await Task.Delay(TimeSpan.FromSeconds(10), ScenarioCancellation.Token);
            Assert.Equal((3, 4), (oldEndpoint.Requests.Count, newEndpoint.Requests.Count));
            Assert.Equal(7, (await DeliveriesAsync(subscription.Name)).Count);
            await AssertNoHorizontalOverflowAsync(page);
            await CaptureAsync(scenario, "w5-captured-destinations");
        });
    }

    /// <summary>W6: a 410 pauses the subscription by itself, and an archive discards what is pending.</summary>
    [Fact]
    public async Task W6_AutomaticPauseAndArchive()
    {
        await using var scenario = await Stack.CreateScenario("webhook-w6-1440x900", 1440, 900, scenarioTimeout: ScenarioBudget);
        await scenario.RunAsync("automatic pause and archive", async () =>
        {
            await SetCaptureAsync(true);
            await Stack.StartWorkerAsync();
            await ApplyIdentityAsync(scenario, "webhook-admin", AdminRoles);
            var family = await PublishFamilyAsync("w6");
            var endpoint = Receiver.Endpoint(Unique("w6"));
            var subscription = await SubscribeAsync(scenario, "W6 gone", endpoint, InstanceStarted, family.WorkflowKey);
            endpoint.Script(410);
            await Stack.SetupClient.StartInstanceAsync(family.Id);
            var gone = await UntilAsync(() => DeliveriesAsync(subscription.Name),
                items => items.Count == 1 && items[0].State == WebhookDeliveryStates.Failed, "the 410 to fail its delivery");
            Assert.Equal("receiver_gone", gone[0].FailureCode);

            var page = await scenario.OpenUiAsync("webhooks");
            var row = SubscriptionRow(page, subscription.Name);
            await Assertions.Expect(row.Locator(".status-badge")).ToHaveTextAsync("Paused: receiver gone (410)");
            await CaptureAsync(scenario, "w6-receiver-gone");
            await row.GetByRole(AriaRole.Button, new() { Name = "Resume" }).ClickAsync();
            await Assertions.Expect(row.Locator(".status-badge")).ToHaveTextAsync("Active");

            // With the Worker stopped and deliveries pending, Archive asks first; the Worker then discards them.
            await Stack.StopWorkerAsync();
            for (var index = 0; index < 2; index++) await Stack.SetupClient.StartInstanceAsync(family.Id);
            var requestsBefore = endpoint.Requests.Count;
            scenario.ExpectDialogOnce("confirm",
                $"Archive {subscription.Name}? Archiving is irreversible: outstanding deliveries are discarded and its keys retire. A request already in flight may still arrive.",
                accept: true);
            await row.GetByRole(AriaRole.Button, new() { Name = "Archive" }).ClickAsync();
            await Assertions.Expect(page.Locator(".alert-success")).ToContainTextAsync($"Archived {subscription.Name}.");
            await Stack.StartWorkerAsync();
            await UntilAsync(() => Stack.SetupClient.GetWebhookSubscriptionAsync(subscription.Id),
                item => item.Subscription.ArchiveSettledAt is not null, "the Worker to settle the archive");
            var deliveries = await UntilAsync(() => DeliveriesAsync(subscription.Name), items => items.Count == 3, "both captured events' deliveries");
            Assert.True(deliveries.Count(item => item.State == WebhookDeliveryStates.Discarded) >= 2, "The deliveries captured before the archive were not discarded.");
            await Task.Delay(TimeSpan.FromSeconds(5), ScenarioCancellation.Token);
            Assert.Equal(requestsBefore, endpoint.Requests.Count);

            // The archived subscription stays listed and offers no edit, test, rotation, or recovery action.
            await RefreshAsync(page);
            await Assertions.Expect(row.Locator(".status-badge")).ToHaveTextAsync("Archived");
            foreach (var action in new[] { "Edit", "Send test event", "Rotate secret", "Resume", "Pause", "Archive" })
            {
                await Assertions.Expect(row.GetByRole(AriaRole.Button, new() { Name = action, Exact = true })).ToHaveCountAsync(0);
            }
            await ShowDeliveriesOfAsync(page, subscription.Name);
            await Assertions.Expect(page.GetByText("This subscription is archived: the Worker discards its outstanding deliveries automatically.")).ToBeVisibleAsync();
            await Assertions.Expect(page.Locator("section[aria-labelledby='webhook-delivery-results-heading'] tbody button")).ToHaveCountAsync(0);
            await AssertNoHorizontalOverflowAsync(page);
            await CaptureAsync(scenario, "w6-archived");
            await page.SetViewportSizeAsync(390, 844);
            await AssertNoHorizontalOverflowAsync(page);
            await CaptureAsync(scenario, "w6-archived-390x844");
            await page.SetViewportSizeAsync(1440, 900);

            // Retention lists the webhook categories.
            await scenario.OpenUiAsync("retention");
            await Assertions.Expect(page.GetByText("Settled webhook deliveries", new() { Exact = true }).First).ToBeVisibleAsync();
            await Assertions.Expect(page.GetByText("Lifecycle events", new() { Exact = true }).First).ToBeVisibleAsync();
            await CaptureAsync(scenario, "w6-retention");
        });
    }

    /// <summary>W7: a signal broadcast's event, the permission message, and a secret removed by an identity change.</summary>
    [Fact]
    public async Task W7_SignalBroadcastEventAndPermissions()
    {
        await using var scenario = await Stack.CreateScenario("webhook-w7-1440x900", 1440, 900, scenarioTimeout: ScenarioBudget);
        await scenario.RunAsync("signal broadcast event and permissions", async () =>
        {
            await SetCaptureAsync(true);
            await Stack.StartWorkerAsync();
            await ApplyIdentityAsync(scenario, "webhook-admin", AdminRoles);
            var page = scenario.Page;

            // A subscription to signalBroadcast.completed without a family receives the broadcast thrown from Signals.
            var endpoint = Receiver.Endpoint(Unique("w7"));
            var subscription = await SubscribeAsync(scenario, "W7 broadcasts", endpoint, [LifecycleEventTypes.SignalBroadcastCompleted], null);
            var (workflow, signal) = await PublishSignalExampleAsync();
            await Stack.SetupClient.StartInstanceAsync(workflow.Id, new Dictionary<string, JsonElement>
            {
                ["claimNumber"] = JsonSerializer.SerializeToElement("W7-001"),
            });
            await scenario.OpenUiAsync("signals");
            await FillSignalAsync(page, signal);
            await page.Locator("#signal-workflow-key").FillAsync(workflow.WorkflowKey);
            await page.Locator("#signal-workflow-key").PressAsync("Tab");
            await page.Locator("#signal-payload").FillAsync("{ \"version\": 7, \"effectiveDate\": \"2026-12-01\" }");
            await page.Locator("#signal-payload").PressAsync("Tab");
            await page.GetByRole(AriaRole.Button, new() { Name = "Review signal" }).ClickAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Throw signal" }).ClickAsync();
            await Assertions.Expect(page.Locator(".alert-success")).ToContainTextAsync(new Regex(@"Broadcast #\d+ froze 1 recipients?"));
            var broadcastId = long.Parse(Regex.Match(await page.Locator(".alert-success").InnerTextAsync(), @"#(\d+)").Groups[1].Value, CultureInfo.InvariantCulture);
            var current = page.Locator("section[aria-labelledby='signal-current-heading']");
            await Assertions.Expect(current.Locator(".status-badge, .badge").First)
                .ToHaveTextAsync("Completed", new() { Timeout = 90_000f });
            var received = (await ReceivedAsync(endpoint, 1, "the broadcast's event"))[0];
            Assert.Equal((LifecycleEventTypes.SignalBroadcastCompleted, true), (received.EventType, received.Accepted));
            using (var body = JsonDocument.Parse(received.Body))
            {
                var data = body.RootElement.GetProperty("data");
                Assert.Equal(broadcastId, data.GetProperty("broadcastId").GetInt64());
                Assert.Equal(signal, data.GetProperty("signalName").GetString());
                Assert.Equal((1, 1, "completed"), (data.GetProperty("totalDeliveryCount").GetInt32(),
                    data.GetProperty("deliveredCount").GetInt32(), data.GetProperty("status").GetString()));
            }
            await Assertions.Expect(current).ToContainTextAsync("Delivered1");
            await Task.Delay(TimeSpan.FromSeconds(3), ScenarioCancellation.Token);
            Assert.Single(endpoint.Requests);

            // With the one-time secret open, an identity change in a second tab removes the secret and the subscriptions.
            page = await scenario.OpenUiAsync("webhooks");
            var row = SubscriptionRow(page, subscription.Name);
            await row.GetByRole(AriaRole.Button, new() { Name = "Rotate secret" }).ClickAsync();
            await page.Locator("#webhook-overlap").FillAsync("0");
            await page.Locator("#webhook-overlap").PressAsync("Tab");
            await page.GetByRole(AriaRole.Button, new() { Name = "Rotate and reveal secret" }).ClickAsync();
            var secret = page.Locator("#webhook-one-time-secret");
            await Assertions.Expect(secret).ToBeVisibleAsync();
            var revealed = (await secret.InnerTextAsync()).Trim();
            var second = await scenario.Context.NewPageAsync();
            await new IdentityScreen(second, Stack.UiBaseAddress).GenerateAndApplyIdentityAsync("webhook-reader", ["User"]);
            await Assertions.Expect(secret).ToHaveCountAsync(0, new() { Timeout = 20_000f });
            await Assertions.Expect(page.Locator(".alert-danger")).ToHaveTextAsync(PermissionMessage);
            await Assertions.Expect(page.Locator("section[aria-labelledby='webhook-subscriptions-heading']")).ToHaveCountAsync(0);
            Assert.DoesNotContain(revealed, await page.ContentAsync(), StringComparison.Ordinal);
            await second.CloseAsync();

            // A user without the settings role sees only the permission message, on Webhooks and at a delivery's address.
            var delivery = (await DeliveriesAsync(subscription.Name)).First();
            foreach (var (width, height) in new[] { (1440, 900), (1024, 768), (390, 844) })
            {
                await page.SetViewportSizeAsync(width, height);
                page = await scenario.OpenUiAsync("webhooks");
                await Assertions.Expect(page.Locator(".alert-danger")).ToHaveTextAsync(PermissionMessage);
                await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Add subscription" })).ToBeDisabledAsync();
                await Assertions.Expect(page.Locator("section[aria-labelledby='webhook-subscriptions-heading']")).ToHaveCountAsync(0);
                await AssertNoHorizontalOverflowAsync(page);
                await CaptureAsync(scenario, $"w7-permission-{width}x{height}");
                page = await scenario.OpenUiAsync($"webhooks/deliveries/{delivery.Id:D}");
                await Assertions.Expect(page.Locator(".alert-danger")).ToContainTextAsync("settings administrator role");
                await Assertions.Expect(page.Locator("#delivery-summary-heading")).ToHaveCountAsync(0);
                await AssertNoHorizontalOverflowAsync(page);
                await CaptureAsync(scenario, $"w7-delivery-permission-{width}x{height}");
            }
        });
    }

    // Setup through HTTP

    private static string Unique(string label) => $"{label}-{Guid.NewGuid().ToString("N")[..8]}";

    private async Task SetCaptureAsync(bool enabled)
    {
        var value = enabled ? "true" : "false";
        var row = Assert.Single(await Stack.SetupClient.ListEngineSettingsAsync(),
            item => item.Namespace == "Webhooks" && item.Key == "CaptureEnabled");
        if (row.Value != value)
            await Stack.SetupClient.UpdateEngineSettingAsync(row.Id, new UpdateEngineSettingRequest(value, row.Description, row.UpdatedAt));
    }

    /// <summary>A family of its own: start #1, user task #2 (REVIEW), and end #3.</summary>
    private Task<WorkflowSummaryDto> PublishFamilyAsync(string label)
    {
        var key = $"webhook-{Unique(label)}";
        return Stack.SetupClient.CreateAndPublishAsync(new WorkflowModel
        {
            Id = key,
            Name = $"Webhook acceptance {key}",
            InitialEventId = 1,
            FlowNodes =
            [
                new FlowNodeModel { Id = 1, Name = "Start", Type = BpmnFlowNodeTypes.StartEvent, X = 40, Y = 60 },
                new FlowNodeModel { Id = 2, Name = "Review", ExternalId = "REVIEW", Type = BpmnFlowNodeTypes.UserTask, X = 160, Y = 40 },
                new FlowNodeModel { Id = 3, Name = "Done", Type = BpmnFlowNodeTypes.EndEvent, X = 420, Y = 60 },
            ],
            SequenceFlows =
            [
                new SequenceFlowModel { Id = 101, SourceRef = 1, TargetRef = 2 },
                new SequenceFlowModel { Id = 201, Name = "Finish", SourceRef = 2, TargetRef = 3 },
            ],
        });
    }

    /// <summary>Signal Example 01 under a family and signal name of its own.</summary>
    private async Task<(WorkflowSummaryDto Workflow, string Signal)> PublishSignalExampleAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var path = Path.Combine(Stack.RepositoryRoot, "examples", "signals", "01-signal-catch-policy-change.json");
        var model = JsonSerializer.Deserialize<WorkflowModel>(
            await File.ReadAllTextAsync(path, ScenarioCancellation.Token), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        model.Id = $"webhook-signal-{suffix}";
        model.FlowNodes.Single(node => node.Id == 2).Signal!.Name = $"accept.webhook-{suffix}";
        return (await Stack.SetupClient.CreateAndPublishAsync(model), model.FlowNodes.Single(node => node.Id == 2).Signal!.Name!);
    }

    /// <summary>
    /// Creates a subscription over HTTP with the given events and family, gives its secret to the endpoint, resumes
    /// it unless asked not to, and archives it when the scenario ends.
    /// </summary>
    private async Task<WebhookSubscriptionDto> SubscribeAsync(
        BrowserScenario scenario,
        string label,
        WebhookEndpoint endpoint,
        IReadOnlyList<string> types,
        string? workflowKey,
        int? concurrency = null,
        bool resume = true)
    {
        var created = await Stack.SetupClient.CreateWebhookSubscriptionAsync(new CreateWebhookSubscriptionRequest(
            $"{label} {Guid.NewGuid().ToString("N")[..6]}", null, Receiver.UrlFor(endpoint.Name), types, workflowKey, concurrency));
        endpoint.AddSecret(created.Secret);
        scenario.OnCleanup(() => ArchiveQuietlyAsync(created.Subscription.Id));
        return resume
            ? await Stack.SetupClient.ResumeWebhookSubscriptionAsync(created.Subscription.Id, created.Subscription.Revision)
            : created.Subscription;
    }

    private async Task ArchiveQuietlyAsync(Guid id)
    {
        try
        {
            var current = await Stack.SetupClient.GetWebhookSubscriptionAsync(id);
            if (current.Subscription.State != WebhookSubscriptionStates.Archived)
                await Stack.SetupClient.ArchiveWebhookSubscriptionAsync(id, current.Subscription.Revision);
        }
        catch (InvalidOperationException)
        {
            // Cleanup never hides the scenario's own failure; a later scenario archives nothing it did not create.
        }
    }

    private async Task ArchiveByNameAsync(string name)
    {
        try
        {
            var page = await Stack.SetupClient.ListWebhookSubscriptionsAsync();
            foreach (var subscription in page.Items.Where(item => item.Name == name))
                await ArchiveQuietlyAsync(subscription.Id);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private async Task<IReadOnlyList<WebhookDeliveryDto>> DeliveriesAsync(string subscriptionName)
    {
        var subscription = (await Stack.SetupClient.ListWebhookSubscriptionsAsync()).Items.Single(item => item.Name == subscriptionName);
        return (await Stack.SetupClient.ListWebhookDeliveriesAsync($"subscriptionId={subscription.Id:D}&page=1&pageSize=100")).Items;
    }

    private static long InstanceOf(ReceivedWebhook request)
    {
        using var body = JsonDocument.Parse(request.Body);
        return body.RootElement.GetProperty("instanceId").GetInt64();
    }

    // Waits

    private static Task<IReadOnlyList<ReceivedWebhook>> ReceivedAsync(
        WebhookEndpoint endpoint, int count, string description, TimeSpan? budget = null) =>
        WebhookReceiverService.UntilAsync(() => endpoint.Requests, requests => requests.Count >= count, description, budget ?? DeliveryBudget);

    private static async Task<T> UntilAsync<T>(Func<Task<T>> read, Func<T, bool> accepted, string description, TimeSpan? timeout = null)
    {
        var timer = Stopwatch.StartNew();
        var budget = timeout ?? DeliveryBudget;
        while (true)
        {
            var value = await read();
            if (accepted(value)) return value;
            if (timer.Elapsed >= budget) throw new TimeoutException($"Timed out after {budget.TotalSeconds:0} s waiting for {description}.");
            await Task.Delay(TimeSpan.FromMilliseconds(500), ScenarioCancellation.Token);
        }
    }

    // Page helpers

    /// <summary>Applies an identity through the real /token screen and clears it when the scenario ends.</summary>
    private async Task ApplyIdentityAsync(BrowserScenario scenario, string user, string[] roles)
    {
        var identity = new IdentityScreen(scenario.Page, Stack.UiBaseAddress);
        await identity.GenerateAndApplyIdentityAsync(user, roles);
        scenario.OnCleanup(identity.ClearIdentityAsync);
    }

    private static Task WaitForInteractiveAsync(IPage page) => Assertions.Expect(page.Locator(".app-shell"))
        .ToHaveAttributeAsync("data-interactive", "true");

    private static ILocator SubscriptionRow(IPage page, string name) =>
        page.Locator("section[aria-labelledby='webhook-subscriptions-heading'] table > tbody > tr",
            new() { Has = page.Locator(".data-title", new() { HasText = name }) }).First;

    private static ILocator DeliveryRow(IPage page, Guid deliveryId) =>
        page.Locator("section[aria-labelledby='webhook-delivery-results-heading'] tbody tr",
            new() { Has = page.Locator($"a[href='webhooks/deliveries/{deliveryId:D}']") });

    private static async Task ShowDeliveriesOfAsync(IPage page, string subscriptionName)
    {
        // A subscription created over HTTP after the page loaded appears after a refresh.
        if (await SubscriptionRow(page, subscriptionName).CountAsync() == 0) await RefreshAsync(page);
        await SubscriptionRow(page, subscriptionName).GetByRole(AriaRole.Button, new() { Name = "Deliveries" }).ClickAsync();
        await Assertions.Expect(page.Locator("#delivery-subscription option:checked")).ToHaveTextAsync(subscriptionName);
    }

    private static async Task RefreshAsync(IPage page)
    {
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = "Refresh" });
        await Assertions.Expect(refresh).ToBeEnabledAsync();
        await refresh.ClickAsync();
        await Assertions.Expect(refresh).ToBeEnabledAsync();
    }

    private static async Task FillSignalAsync(IPage page, string signal)
    {
        // The circuit may not handle the first change yet; type again until the count appears.
        var name = page.Locator("#signal-name");
        var matched = page.GetByText(new Regex("waits? in 1 famil"));
        for (var attempt = 0; attempt < 20 && await matched.CountAsync() == 0; attempt++)
        {
            await name.FillAsync(signal);
            await name.PressAsync("Tab");
            await Task.Delay(1_000, ScenarioCancellation.Token);
        }
        await Assertions.Expect(matched).ToHaveCountAsync(1);
    }

    private static async Task AssertNoHorizontalOverflowAsync(IPage page) =>
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 2"),
            "The page overflows horizontally.");

    /// <summary>A full-page screenshot; <paramref name="masked"/> covers a secret.</summary>
    private static async Task CaptureAsync(BrowserScenario scenario, string name, ILocator? masked = null)
    {
        var page = scenario.Page;
        await PageScrolling.ScrollToTopAsync(page);
        await page.ScreenshotAsync(new PageScreenshotOptions
        {
            Path = Path.Combine(scenario.ArtifactDirectory, name + ".png"),
            FullPage = true,
            Mask = masked is null ? null : [masked],
        });
    }
}

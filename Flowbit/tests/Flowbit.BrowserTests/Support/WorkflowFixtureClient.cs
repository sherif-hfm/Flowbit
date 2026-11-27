using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;
using Flowbit.BrowserTests.Infrastructure;

namespace Flowbit.BrowserTests.Support;

/// <summary>
/// Seeds and inspects runtime state through authenticated HTTP only. Tokens are
/// explicit; changing the UI identity never changes a configured client. No
/// direct database access, no fabricated DTOs, and no application-global
/// JavaScript mutations are used for setup or verification.
/// </summary>
public sealed class WorkflowFixtureClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient http;
    private readonly string runDirectory;
    private readonly string purpose;

    public WorkflowFixtureClient(
        string apiBaseAddress,
        string token,
        string actor,
        string[] roles,
        string purpose,
        string runDirectory)
    {
        ApiBaseAddress = apiBaseAddress.TrimEnd('/');
        Actor = actor;
        Roles = roles;
        this.purpose = purpose;
        this.runDirectory = runDirectory;
        http = new HttpClient
        {
            BaseAddress = new Uri(ApiBaseAddress),
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public string ApiBaseAddress { get; }

    public string Actor { get; }

    public string[] Roles { get; }

    public Task<IReadOnlyList<EngineSettingDto>> ListEngineSettingsAsync() =>
        SendAsync<IReadOnlyList<EngineSettingDto>>(HttpMethod.Get, "/api/engine-settings");

    public Task<EngineSettingDto> UpdateEngineSettingAsync(long id, UpdateEngineSettingRequest request) =>
        SendAsync<EngineSettingDto>(HttpMethod.Put, $"/api/engine-settings/{id}", request);

    public Task DeleteEngineSettingAsync(long id, DateTimeOffset expectedUpdatedAt) =>
        SendAsync(HttpMethod.Delete,
            $"/api/engine-settings/{id}?expectedUpdatedAt={Uri.EscapeDataString(expectedUpdatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture))}");

    public Task<WebhookEventCatalogDto> GetWebhookEventCatalogAsync() =>
        SendAsync<WebhookEventCatalogDto>(HttpMethod.Get, "/api/webhook-event-types");

    public Task<WebhookSecretResultDto> CreateWebhookSubscriptionAsync(CreateWebhookSubscriptionRequest request) =>
        SendAsync<WebhookSecretResultDto>(HttpMethod.Post, "/api/webhook-subscriptions", request);

    /// <summary>The newest 100 subscriptions, archived ones included.</summary>
    public Task<PagedResult<WebhookSubscriptionDto>> ListWebhookSubscriptionsAsync() =>
        SendAsync<PagedResult<WebhookSubscriptionDto>>(HttpMethod.Get, "/api/webhook-subscriptions?page=1&pageSize=100");

    public Task<WebhookSubscriptionDetailDto> GetWebhookSubscriptionAsync(Guid id) =>
        SendAsync<WebhookSubscriptionDetailDto>(HttpMethod.Get, $"/api/webhook-subscriptions/{id:D}");

    public Task<WebhookSubscriptionDto> UpdateWebhookSubscriptionAsync(Guid id, UpdateWebhookSubscriptionRequest request) =>
        SendAsync<WebhookSubscriptionDto>(HttpMethod.Put, $"/api/webhook-subscriptions/{id:D}", request);

    public Task<WebhookSubscriptionDto> ResumeWebhookSubscriptionAsync(Guid id, long expectedRevision) =>
        SendAsync<WebhookSubscriptionDto>(HttpMethod.Post, $"/api/webhook-subscriptions/{id:D}/resume", new WebhookRevisionRequest(expectedRevision));

    public Task<WebhookSubscriptionDto> PauseWebhookSubscriptionAsync(Guid id) =>
        SendAsync<WebhookSubscriptionDto>(HttpMethod.Post, $"/api/webhook-subscriptions/{id:D}/pause");

    public Task ArchiveWebhookSubscriptionAsync(Guid id, long expectedRevision) =>
        SendAsync(HttpMethod.Post, $"/api/webhook-subscriptions/{id:D}/archive", new WebhookRevisionRequest(expectedRevision));

    public Task<WebhookTestResultDto> SendWebhookTestAsync(Guid id) =>
        SendAsync<WebhookTestResultDto>(HttpMethod.Post, $"/api/webhook-subscriptions/{id:D}/test");

    /// <summary>One page of deliveries; <paramref name="query"/> is the route's query string without the leading '?'.</summary>
    public Task<PagedResult<WebhookDeliveryDto>> ListWebhookDeliveriesAsync(string query) =>
        SendAsync<PagedResult<WebhookDeliveryDto>>(HttpMethod.Get, "/api/webhook-deliveries?" + query);

    public Task<WebhookDeliveryDetailDto> GetWebhookDeliveryAsync(Guid id) =>
        SendAsync<WebhookDeliveryDetailDto>(HttpMethod.Get, $"/api/webhook-deliveries/{id:D}");

    /// <summary>The number of open workflow incidents of one instance.</summary>
    public async Task<long> CountOpenIncidentsAsync(long instanceId) =>
        (await SendAsync<PagedResult<JsonElement>>(HttpMethod.Get, $"/api/incidents?instanceId={instanceId}&status=open&page=1&pageSize=50")).TotalCount;

    public Task<PagedResult<WebhookDeliveryAttemptDto>> ListWebhookDeliveryAttemptsAsync(Guid id) =>
        SendAsync<PagedResult<WebhookDeliveryAttemptDto>>(HttpMethod.Get, $"/api/webhook-deliveries/{id:D}/attempts?page=1&pageSize=50");

    public ValueTask DisposeAsync()
    {
        http.Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose() => http.Dispose();

    private async Task<T> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body = null,
        [System.Runtime.CompilerServices.CallerMemberName] string step = "")
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }
        using var response = await http.SendAsync(request, ScenarioCancellation.Token);
        await AssertSuccessAsync(response, step);
        var payload = await response.Content.ReadFromJsonAsync<T>(JsonOptions, ScenarioCancellation.Token);
        return payload!;
    }

    private async Task SendAsync(
        HttpMethod method,
        string path,
        object? body = null,
        [CallerMemberName] string step = "")
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }
        using var response = await http.SendAsync(request, ScenarioCancellation.Token);
        await AssertSuccessAsync(response, step);
    }

    private static async Task AssertSuccessAsync(HttpResponseMessage response, string step)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }
        var bodyText = await response.Content.ReadAsStringAsync();
        throw new InvalidOperationException(
            $"Fixture HTTP {step} failed with {(int)response.StatusCode} {response.StatusCode}: {bodyText}");
    }

    public async Task<IReadOnlyList<WorkflowSummaryDto>> ListWorkflowsAsync() =>
        await SendAsync<IReadOnlyList<WorkflowSummaryDto>>(HttpMethod.Get, "/api/workflows/");

    /// <summary>
    /// Creates and publishes a definition from a fixture JSON file. The
    /// authored <c>id</c> is suffixed with a unique token before POST so
    /// repeated runs cannot collide; checked-in fixture JSON is unchanged.
    /// No other client-side normalization applies.
    /// </summary>
    public async Task<WorkflowSummaryDto> CreateAndPublishAsync(string definitionJsonPath)
    {
        var raw = JsonNode.Parse(await File.ReadAllTextAsync(definitionJsonPath, ScenarioCancellation.Token))
            ?? throw new InvalidOperationException($"Fixture JSON could not be parsed: {definitionJsonPath}");
        if (raw is JsonObject definition)
        {
            var catalogId = definition["id"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(catalogId))
            {
                definition["id"] = $"{catalogId}-{Guid.NewGuid().ToString("N")[..8]}";
            }
        }
        var request = new JsonObject
        {
            ["definition"] = raw,
            ["publish"] = true,
        };
        using var response = await http.PostAsJsonAsync("/api/workflows/", request, JsonOptions, ScenarioCancellation.Token);
        await AssertSuccessAsync(response, "CreateAndPublish");
        var summary = await response.Content.ReadFromJsonAsync<WorkflowSummaryDto>(JsonOptions, ScenarioCancellation.Token);
        return summary!;
    }

    public Task<WorkflowDetailDto> GetWorkflowAsync(long id) =>
        SendAsync<WorkflowDetailDto>(HttpMethod.Get, $"/api/workflows/{id}");

    /// <summary>Publishes an explicit model without changing its stable family key.</summary>
    public Task<WorkflowSummaryDto> CreateAndPublishAsync(WorkflowModel definition) =>
        SendAsync<WorkflowSummaryDto>(HttpMethod.Post, "/api/workflows/",
            new CreateWorkflowRequest(definition, true));

    /// <summary>
    /// Saves an explicit model as an unpublished version. The Worker-free smoke
    /// stack refuses to publish timer definitions, but editing them needs no Worker.
    /// </summary>
    public Task<WorkflowSummaryDto> CreateUnpublishedAsync(WorkflowModel definition) =>
        SendAsync<WorkflowSummaryDto>(HttpMethod.Post, "/api/workflows/",
            new CreateWorkflowRequest(definition, false));

    public Task<SharedVariableMetadataDto> CreateSharedVariableAsync(CreateSharedVariableRequest request) =>
        SendAsync<SharedVariableMetadataDto>(HttpMethod.Post, "/api/shared-variables", request);

    public Task<PagedResult<SharedVariableClientDto>> ListSharedVariableClientsAsync() =>
        SendAsync<PagedResult<SharedVariableClientDto>>(HttpMethod.Get, "/api/shared-variable-clients?page=1&pageSize=200");

    /// <summary>Configures an AI model for the editor assistant, as a settings administrator does on the AI models page.</summary>
    public Task<AiModelSettingDto> CreateAiModelAsync(CreateAiModelRequest request) =>
        SendAsync<AiModelSettingDto>(HttpMethod.Post, "/api/ai-models", request);

    public Task<IReadOnlyList<AiModelSettingDto>> ListAiModelsAsync() =>
        SendAsync<IReadOnlyList<AiModelSettingDto>>(HttpMethod.Get, "/api/ai-models");

    public Task DeleteAiModelAsync(string id, long expectedRevision) =>
        SendAsync(HttpMethod.Delete, $"/api/ai-models/{Uri.EscapeDataString(id)}?expectedRevision={expectedRevision}");

    public Task<IReadOnlyList<BusinessCalendarDto>> ListBusinessCalendarsAsync() =>
        SendAsync<IReadOnlyList<BusinessCalendarDto>>(HttpMethod.Get, "/api/business-calendars");

    public Task DeleteBusinessCalendarAsync(long id, DateTimeOffset expectedUpdatedAt) =>
        SendAsync(
            HttpMethod.Delete,
            $"/api/business-calendars/{id}?expectedUpdatedAt={Uri.EscapeDataString(expectedUpdatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture))}");

    public Task DeleteWorkflowAsync(long id) =>
        SendAsync(HttpMethod.Delete, $"/api/workflows/{id}");

    /// <summary>Creates a signal catalog entry (EVENT-04F), as a settings administrator does on the Signal catalog page.</summary>
    public Task<SignalCatalogEntryDto> CreateSignalCatalogEntryAsync(CreateSignalCatalogEntryRequest request) =>
        SendAsync<SignalCatalogEntryDto>(HttpMethod.Post, "/api/signal-catalog/entries", request);

    /// <summary>A signal catalog entry, or null when the catalog has none for the name.</summary>
    public async Task<SignalCatalogEntryDto?> GetSignalCatalogEntryAsync(string name)
    {
        using var response = await http.GetAsync(SignalCatalogEntryPath(name), ScenarioCancellation.Token);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        await AssertSuccessAsync(response, nameof(GetSignalCatalogEntryAsync));
        return await response.Content.ReadFromJsonAsync<SignalCatalogEntryDto>(JsonOptions, ScenarioCancellation.Token);
    }

    public Task<SignalCatalogEntryDto> ArchiveSignalCatalogEntryAsync(string name, DateTimeOffset expectedUpdatedAt) =>
        SendAsync<SignalCatalogEntryDto>(HttpMethod.Post, SignalCatalogEntryPath(name) + "/archive",
            new SignalCatalogLifecycleRequest(expectedUpdatedAt));

    public Task<SignalCatalogUsageDto> GetSignalCatalogUsageAsync(string name) =>
        SendAsync<SignalCatalogUsageDto>(HttpMethod.Get, SignalCatalogEntryPath(name) + "/usage");

    /// <summary>
    /// Archives an active entry that nothing uses, which is all a scenario can clean up: an entry cannot be deleted,
    /// and one that a published version or an open wait uses cannot be archived. Returns whether it archived.
    /// </summary>
    public async Task<bool> ArchiveSignalCatalogEntryIfUnusedAsync(string name)
    {
        var entry = await GetSignalCatalogEntryAsync(name);
        if (entry is null || entry.Status != SignalCatalogStatuses.Active)
        {
            return false;
        }
        var usage = await GetSignalCatalogUsageAsync(name);
        if (usage.PublishedVersionCount + usage.RunningVersionCount + usage.ActiveWaitCount
            + usage.StartingFamilyCount + usage.DeliveringBroadcastCount > 0)
        {
            return false;
        }
        await ArchiveSignalCatalogEntryAsync(name, entry.UpdatedAt);
        return true;
    }

    private static string SignalCatalogEntryPath(string name) => $"/api/signal-catalog/entries/{Uri.EscapeDataString(name)}";

    public Task<IReadOnlyList<UserDelegationDto>> CreateDelegationAsync(CreateUserDelegationRequest request) =>
        SendAsync<IReadOnlyList<UserDelegationDto>>(HttpMethod.Post, "/api/user-delegations", request);

    public Task<UserDelegationDto> AcceptDelegationAsync(long id, UserDelegationLifecycleRequest request) =>
        SendAsync<UserDelegationDto>(HttpMethod.Post, $"/api/user-delegations/{id}/accept", request);

    public Task<PagedResult<UserDelegationDto>> ListOutgoingDelegationsAsync(string workflowKey) =>
        SendAsync<PagedResult<UserDelegationDto>>(
            HttpMethod.Get,
            $"/api/user-delegations?direction=outgoing&workflowKey={Uri.EscapeDataString(workflowKey)}");

    public Task<PagedResult<UserDelegationDto>> ListManagedDelegationsAsync(string delegator, string workflowKey) =>
        SendAsync<PagedResult<UserDelegationDto>>(
            HttpMethod.Get,
            $"/api/user-delegations/manage?delegator={Uri.EscapeDataString(delegator)}&workflowKey={Uri.EscapeDataString(workflowKey)}");

    public Task<InstanceVersionChangeBatchDetailDto> CreateVersionChangeBatchAsync(CreateInstanceVersionChangeBatchRequest request) =>
        SendAsync<InstanceVersionChangeBatchDetailDto>(HttpMethod.Post, "/api/instance-version-change-batches", request);

    public Task<InstanceVersionChangeBatchDetailDto> GetVersionChangeBatchAsync(long id) =>
        SendAsync<InstanceVersionChangeBatchDetailDto>(HttpMethod.Get, $"/api/instance-version-change-batches/{id}");

    public Task<InstanceVersionChangeBatchDetailDto> ConfirmVersionChangeBatchAsync(long id, ConfirmInstanceVersionChangeBatchRequest request) =>
        SendAsync<InstanceVersionChangeBatchDetailDto>(HttpMethod.Post, $"/api/instance-version-change-batches/{id}/confirm", request);

    public Task<InstanceVariableUpdateBatchDetailDto> CreateVariableUpdateBatchAsync(CreateInstanceVariableUpdateBatchRequest request) =>
        SendAsync<InstanceVariableUpdateBatchDetailDto>(HttpMethod.Post, "/api/instance-variable-update-batches", request);

    public Task<InstanceVariableUpdateBatchDetailDto> GetVariableUpdateBatchAsync(long id) =>
        SendAsync<InstanceVariableUpdateBatchDetailDto>(HttpMethod.Get, $"/api/instance-variable-update-batches/{id}");

    public Task<InstanceVariableUpdateBatchDetailDto> ConfirmVariableUpdateBatchAsync(long id, ConfirmInstanceVariableUpdateBatchRequest request) =>
        SendAsync<InstanceVariableUpdateBatchDetailDto>(HttpMethod.Post, $"/api/instance-variable-update-batches/{id}/confirm", request);

    public Task<StartInstanceResultDto> StartInstanceAsync(
        long workflowId, Dictionary<string, JsonElement>? variables = null, int? startEventId = null) =>
        SendAsync<StartInstanceResultDto>(HttpMethod.Post, "/api/instances/", new
        {
            workflowId,
            startEventId,
            variables,
        });

    public Task<InstanceDetailDto> GetInstanceAsync(long id) =>
        SendAsync<InstanceDetailDto>(HttpMethod.Get, $"/api/instances/{id}");

    public Task<IReadOnlyList<SequenceFlowModel>> GetAvailableFlowsAsync(long id) =>
        SendAsync<IReadOnlyList<SequenceFlowModel>>(HttpMethod.Get, $"/api/instances/{id}/flows");

    public Task ClaimInstanceAsync(long instanceId) =>
        SendAsync(HttpMethod.Post, $"/api/instances/{instanceId}/claim");

    public Task UnclaimInstanceAsync(long instanceId) =>
        SendAsync(HttpMethod.Post, $"/api/instances/{instanceId}/unclaim");

    public Task TakeInstanceFlowAsync(long instanceId, int flowId, Dictionary<string, JsonElement>? variables = null) =>
        SendAsync(HttpMethod.Post, $"/api/instances/{instanceId}/flows/{flowId}", new { variables });

    public async Task<IReadOnlyList<InboxItemDto>> GetInboxAsync(long? instanceId = null)
    {
        var path = instanceId is null ? "/api/instances/inbox" : $"/api/instances/inbox?instanceId={instanceId}";
        var page = await SendAsync<PagedResult<InboxItemDto>>(HttpMethod.Get, path);
        return page.Items;
    }

    public Task<UserTaskDto> GetUserTaskAsync(long taskId) =>
        SendAsync<UserTaskDto>(HttpMethod.Get, $"/api/user-tasks/{taskId}");

    public Task<IReadOnlyList<SequenceFlowModel>> GetUserTaskFlowsAsync(long taskId) =>
        SendAsync<IReadOnlyList<SequenceFlowModel>>(HttpMethod.Get, $"/api/user-tasks/{taskId}/flows");

    public Task<UserTaskDto> ClaimUserTaskAsync(long taskId) =>
        SendAsync<UserTaskDto>(HttpMethod.Post, $"/api/user-tasks/{taskId}/claim");

    public Task<UserTaskActionAckDto> TakeUserTaskFlowAsync(
        long taskId, int flowId, Dictionary<string, JsonElement>? variables = null) =>
        SendAsync<UserTaskActionAckDto>(
            HttpMethod.Post,
            $"/api/user-tasks/{taskId}/flows/{flowId}",
            new { variables });

    public Task<PagedResult<InstanceSummaryDto>> ListInstancesAsync(
        string? status = null, long? instanceId = null, long? workflowId = null)
    {
        var query = new List<string>();
        if (status is not null) query.Add($"status={Uri.EscapeDataString(status)}");
        if (instanceId is not null) query.Add($"instanceId={instanceId}");
        if (workflowId is not null) query.Add($"workflowId={workflowId}");
        var path = "/api/instances/" + (query.Count > 0 ? "?" + string.Join("&", query) : string.Empty);
        return SendAsync<PagedResult<InstanceSummaryDto>>(HttpMethod.Get, path);
    }

    /// <summary>Reads one administrative batch audit for rendered-content verification.</summary>
    public Task<AdministrativeActionBatchDetailDto> GetAdministrativeActionBatchAsync(long batchId) =>
        SendAsync<AdministrativeActionBatchDetailDto>(HttpMethod.Get, $"/api/administrative-action-batches/{batchId}");

    /// <summary>Reads one administrative batch's item page for rendered-content verification.</summary>
    public Task<PagedResult<AdministrativeActionBatchItemDto>> GetAdministrativeActionBatchItemsAsync(
        long batchId, string? status = null, int page = 1, int pageSize = 50)
    {
        var query = new List<string> { $"page={page}", $"pageSize={pageSize}" };
        if (!string.IsNullOrWhiteSpace(status)) query.Add($"status={Uri.EscapeDataString(status)}");
        return SendAsync<PagedResult<AdministrativeActionBatchItemDto>>(
            HttpMethod.Get,
            $"/api/administrative-action-batches/{batchId}/items?{string.Join("&", query)}");
    }

    /// <summary>Reads the recent administrative batch list for rendered-content verification.</summary>
    public Task<PagedResult<AdministrativeActionBatchSummaryDto>> GetAdministrativeActionBatchesAsync(
        string? status = null, int page = 1, int pageSize = 25)
    {
        var query = new List<string> { $"page={page}", $"pageSize={pageSize}" };
        if (!string.IsNullOrWhiteSpace(status)) query.Add($"status={Uri.EscapeDataString(status)}");
        return SendAsync<PagedResult<AdministrativeActionBatchSummaryDto>>(
            HttpMethod.Get,
            $"/api/administrative-action-batches?{string.Join("&", query)}");
    }

    /// <summary>
    /// Finds the active user-task work item for a given collection item index
    /// through the actor's inbox (used to drive child completion over HTTP).
    /// </summary>
    public async Task<long> FindInboxTaskIdByItemIndexAsync(long instanceId, int itemIndex)
    {
        var inbox = await GetInboxAsync(instanceId);
        var match = inbox.FirstOrDefault(item => item.ItemIndex == itemIndex);
        if (match is null)
        {
            throw new InvalidOperationException(
                $"Inbox for '{Actor}' has no active item #{itemIndex} in instance {instanceId}. " +
                $"Rows: {inbox.Count}");
        }
        return match.UserTaskId;
    }

    /// <summary>Saves a diagnostic record (without secrets) to the run directory.</summary>
    public async Task WriteDiagnosticsAsync(string name, string content)
    {
        var path = Path.Combine(runDirectory, $"{purpose}-{WorkflowFixtureSanitize(name)}.txt");
        await File.WriteAllTextAsync(path, content, Encoding.UTF8);
    }

    private static string WorkflowFixtureSanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }
}

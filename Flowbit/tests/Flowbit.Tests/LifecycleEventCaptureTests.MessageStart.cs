using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Flowbit.Tests;

/// <summary>
/// INT-02 producer cases P1 to P9: a message start or a message delivery records the instance and task events of
/// the changes it commits, and a refused, duplicate, or rolled-back request records nothing.
/// </summary>
public sealed partial class LifecycleEventCaptureTests
{
    private const string MessageClientId = "capture-message-client";
    private const string MessageClientSecret = "capture-message-secret-7f3a";
    private const string MessageHeaderName = "X-Capture-Correlation";
    private const string MessageHeaderValue = "capture-header-value-91c2";

    /// <summary>P1.</summary>
    [Fact]
    public async Task MessageStartToAUserTask_RecordsStartedThenCreatedForTheAcknowledgedInstance()
    {
        var model = MessageStartModel();
        await WithCaptureAsync(model.Id, AllTypes, async revision =>
        {
            var workflowId = await CreateWorkflowAsync(model);
            var ack = await MessageStartAsync(model.Id, new { caseNumber = "CASE-P1-0042" });
            Assert.Equal("running", ack.Status);

            var events = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            Assert.Equal([LifecycleEventTypes.InstanceStarted, LifecycleEventTypes.TaskCreated], events.Select(item => item.Type));
            Assert.All(events, item => Assert.Equal(ack.InstanceId, item.InstanceId));
            var task = Assert.Single(await TasksAsync(ack.InstanceId));
            Assert.Equal(task.Id, events[1].SourceId);
            Assert.Empty(events[1].RecipientUserIds);
            var started = LifecycleEventBodies.Deserialize<LifecycleEventEnvelopeDto<InstanceLifecycleEventDataDto>>(events[0].Body);
            Assert.Equal(("running", workflowId, 1), (started.Data.Status, started.WorkflowDefinitionId, started.WorkflowVersion));
            var created = LifecycleEventBodies.Deserialize<LifecycleEventEnvelopeDto<TaskLifecycleEventDataDto>>(events[1].Body);
            Assert.Equal(("REVIEW", "active"), (created.Data.NodeExternalId, created.Data.TaskStatus));
            await AssertProducerIdentitiesAsync(events, MessageSecrets("CASE-P1-0042"));
        });
    }

    /// <summary>P2.</summary>
    [Fact]
    public async Task MessageStartWhoseMappedValueAssignsTheTask_RecordsCreatedThenAssignedWithAnInternalRecipient()
    {
        var model = MessageStartModel();
        model.FlowNodes.Single(node => node.Id == 2).AssigneeExpression = "approver";
        await WithCaptureAsync(model.Id, AllTypes, async revision =>
        {
            await CreateWorkflowAsync(model);
            var ack = await MessageStartAsync(model.Id, new { caseNumber = "CASE-P2-0042", approver = "p2-approver" });

            var events = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            Assert.Equal(
                [LifecycleEventTypes.InstanceStarted, LifecycleEventTypes.TaskCreated, LifecycleEventTypes.TaskAssigned],
                events.Select(item => item.Type));
            var task = Assert.Single(await TasksAsync(ack.InstanceId));
            Assert.Equal("p2-approver", task.Assignee);
            Assert.All(events.Skip(1), item => Assert.Equal(["p2-approver"], item.RecipientUserIds));
            var assigned = LifecycleEventBodies.Deserialize<LifecycleEventEnvelopeDto<TaskAssignedEventDataDto>>(events[2].Body);
            Assert.Equal(("assigned", "active", task.Id), (assigned.Data.AssignmentOperation, assigned.Data.TaskStatus, assigned.Data.UserTaskId));
            await AssertProducerIdentitiesAsync(events, MessageSecrets("CASE-P2-0042", "p2-approver"));
        });
    }

    /// <summary>P3 and P4.</summary>
    [Theory]
    [InlineData(BpmnFlowNodeTypes.EndEvent, LifecycleEventTypes.InstanceCompleted, "completed")]
    [InlineData(BpmnFlowNodeTypes.ErrorEndEvent, LifecycleEventTypes.InstanceFaulted, "faulted")]
    public async Task MessageStartStraightToAnEnd_RecordsStartedThenItsTerminalEvent(string endType, string terminalType, string status)
    {
        var model = MessageStartModel();
        model.FlowNodes.RemoveAll(node => node.Id is 2 or 3);
        model.FlowNodes.Add(new FlowNodeModel
        {
            Id = 3,
            Name = "Closed",
            Type = endType,
            ErrorCode = endType == BpmnFlowNodeTypes.ErrorEndEvent ? "CASE_REJECTED" : null
        });
        model.SequenceFlows.RemoveAll(flow => flow.Id == 201);
        model.SequenceFlows.Single(flow => flow.Id == 101).TargetRef = 3;
        await WithCaptureAsync(model.Id, AllTypes, async revision =>
        {
            await CreateWorkflowAsync(model);
            var ack = await MessageStartAsync(model.Id, new { caseNumber = "CASE-P3-0042" });
            Assert.Equal(status, ack.Status);

            var events = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            Assert.Equal([LifecycleEventTypes.InstanceStarted, terminalType], events.Select(item => item.Type));
            Assert.All(events, item => Assert.Equal(ack.InstanceId, item.InstanceId));
            var terminal = LifecycleEventBodies.Deserialize<LifecycleEventEnvelopeDto<InstanceLifecycleEventDataDto>>(events[1].Body);
            Assert.Equal(status, terminal.Data.Status);
            Assert.Empty(await TasksAsync(ack.InstanceId));
            await AssertProducerIdentitiesAsync(events, MessageSecrets("CASE-P3-0042"));
        });
    }

    /// <summary>P5.</summary>
    [Fact]
    public async Task MessageStartBesideANewerPublishedVersion_NamesTheDefaultDefinitionAndVersion()
    {
        var model = MessageStartModel();
        var newer = JsonSerializer.Deserialize<WorkflowModel>(JsonSerializer.Serialize(model, JsonOptions), JsonOptions)!;
        newer.FlowNodes.Single(node => node.Id == 2).ExternalId = "REVIEW_V2";
        await WithCaptureAsync(model.Id, AllTypes, async revision =>
        {
            var first = await CreateWorkflowDetailAsync(model);
            var second = await CreateWorkflowDetailAsync(newer);
            Assert.Equal((true, false, 1, 2), (first.IsDefault, second.IsDefault, first.Version, second.Version));

            var ack = await MessageStartAsync(model.Id, new { caseNumber = "CASE-P5-0042" });
            var events = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            Assert.Equal([LifecycleEventTypes.InstanceStarted, LifecycleEventTypes.TaskCreated], events.Select(item => item.Type));
            Assert.All(events, item =>
            {
                using var body = JsonDocument.Parse(item.Body);
                Assert.Equal(first.Id, body.RootElement.GetProperty("workflowDefinitionId").GetInt64());
                Assert.Equal(1, body.RootElement.GetProperty("workflowVersion").GetInt32());
            });
            Assert.Equal("REVIEW", events[1].Data.GetProperty("nodeExternalId").GetString());
            Assert.Equal(ack.InstanceId, events[0].InstanceId);
            await AssertProducerIdentitiesAsync(events, MessageSecrets("CASE-P5-0042"));
        });
    }

    /// <summary>P6.</summary>
    [Fact]
    public async Task RepeatedIdempotencyAndBusinessKeys_AreRefusedEachTimeAndRecordNothing()
    {
        var model = MessageStartModel();
        var start = model.FlowNodes.Single(node => node.Id == 1);
        start.Idempotency = new IdempotencyModel { HeaderName = IdempotencyHeaders.Standard, Variable = "requestId" };
        start.BusinessKey = new BusinessKeyModel { Variable = "caseNumber", Uniqueness = BusinessKeyUniqueness.All };
        await WithCaptureAsync(model.Id, AllTypes, async revision =>
        {
            await CreateWorkflowAsync(model);
            var ack = await MessageStartAsync(model.Id, new { caseNumber = "CASE-P6-0042" }, "P6-REQUEST-0001");
            var first = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            Assert.Equal([LifecycleEventTypes.InstanceStarted, LifecycleEventTypes.TaskCreated], first.Select(item => item.Type));

            for (var attempt = 0; attempt < 2; attempt++)
            {
                using (var repeatedRequest = await SendMessageStartAsync(model.Id, new { caseNumber = "CASE-P6-0042" }, "P6-REQUEST-0001"))
                {
                    await AssertStartConflictAsync(repeatedRequest, "idempotency_conflict", ack.InstanceId);
                }
                using (var repeatedCase = await SendMessageStartAsync(model.Id, new { caseNumber = "CASE-P6-0042" }, $"P6-REQUEST-100{attempt}"))
                {
                    await AssertStartConflictAsync(repeatedCase, "business_key_conflict", ack.InstanceId);
                }
            }

            var events = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            Assert.Equal(first.Select(item => item.Id), events.Select(item => item.Id));
            Assert.Equal(1, await InstanceCountAsync(model.Id));
            await AssertProducerIdentitiesAsync(events,
                MessageSecrets("CASE-P6-0042", "P6-REQUEST-0001", "P6-REQUEST-1000", "P6-REQUEST-1001"));
        });
    }

    /// <summary>P7.</summary>
    [Fact]
    public async Task RefusedMessageStarts_RecordNothing()
    {
        var model = MessageStartModel();
        await WithCaptureAsync(model.Id, AllTypes, async revision =>
        {
            await CreateWorkflowAsync(model);
            var refusals = new (string Name, Func<Task<HttpResponseMessage>> Send, HttpStatusCode Expected)[]
            {
                ("wrong client secret",
                    () => SendMessageStartAsync(model.Id, new { caseNumber = "CASE-P7-0001" }, clientSecret: "wrong-secret"),
                    HttpStatusCode.Unauthorized),
                ("missing header",
                    () => SendMessageStartAsync(model.Id, new { caseNumber = "CASE-P7-0002" }, headerValue: null),
                    HttpStatusCode.BadRequest),
                ("wrong header",
                    () => SendMessageStartAsync(model.Id, new { caseNumber = "CASE-P7-0003" }, headerValue: "wrong-header-value"),
                    HttpStatusCode.BadRequest),
                ("missing required mapping",
                    () => SendMessageStartAsync(model.Id, new { approver = "p7-approver" }),
                    HttpStatusCode.BadRequest),
                ("mapping of the wrong type",
                    () => SendMessageStartAsync(model.Id, new { caseNumber = 7 }),
                    HttpStatusCode.BadRequest),
                ("unknown start selector",
                    () => SendMessageStartAsync(model.Id, new { caseNumber = "CASE-P7-0006" }, selector: "MISSING"),
                    HttpStatusCode.BadRequest)
            };
            foreach (var (name, send, expected) in refusals)
            {
                using var response = await send();
                Assert.True(expected == response.StatusCode,
                    $"{name}: expected {(int)expected} but received {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            }

            Assert.Empty(await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision));
            Assert.Equal(0, await InstanceCountAsync(model.Id));
        });
    }

    /// <summary>P8.</summary>
    [Fact]
    public async Task MessageStartRolledBackByAFailingScript_RecordsNothing()
    {
        var model = MessageStartModel();
        var script = model.FlowNodes.Single(node => node.Id == 2);
        script.Name = "Failing script";
        script.ExternalId = "FAILING_SCRIPT";
        script.Type = BpmnFlowNodeTypes.ScriptTask;
        script.ScriptFormat = ScriptFormats.JavaScript;
        script.Script = "throw new Error('capture rollback probe');";
        await WithCaptureAsync(model.Id, AllTypes, async revision =>
        {
            await CreateWorkflowAsync(model);
            using (var response = await SendMessageStartAsync(model.Id, new { caseNumber = "CASE-P8-0042" }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            }

            Assert.Empty(await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision));
            Assert.Equal(0, await InstanceCountAsync(model.Id));
        });
    }

    /// <summary>P9, beyond the criterion: a delivery to an intermediate catch, then a reused key and a refused caller.</summary>
    [Fact]
    public async Task MessageDeliveryToACatch_RecordsTheNextTaskOnce_AndARepeatOrARefusedCallerNothing()
    {
        var model = MessageCatchModel();
        await WithCaptureAsync(model.Id, AllTypes, async revision =>
        {
            var started = await StartAsync(await CreateWorkflowAsync(model));
            Assert.Equal([LifecycleEventTypes.InstanceStarted],
                (await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision)).Select(item => item.Type));

            using (var refusedWhileWaiting = await SendMessageAsync(started.Id, new { decision = "approved-p9" }, "P9-DELIVERY-0002",
                       clientSecret: "wrong-secret"))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, refusedWhileWaiting.StatusCode);
            }
            using (var delivered = await SendMessageAsync(started.Id, new { decision = "approved-p9" }, "P9-DELIVERY-0001"))
            {
                Assert.True(delivered.StatusCode == HttpStatusCode.OK, await delivered.Content.ReadAsStringAsync());
            }
            using (var repeated = await SendMessageAsync(started.Id, new { decision = "approved-p9" }, "P9-DELIVERY-0001"))
            {
                Assert.Equal(HttpStatusCode.Conflict, repeated.StatusCode);
            }
            // The used key names its catch, so a wrong secret is refused as unauthenticated. A new key after the
            // catch has passed finds no waiting catch whose credentials could be checked, and is refused as such.
            using (var refusedRepeat = await SendMessageAsync(started.Id, new { decision = "approved-p9" }, "P9-DELIVERY-0001",
                       clientSecret: "wrong-secret"))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, refusedRepeat.StatusCode);
            }
            using (var refusedAfter = await SendMessageAsync(started.Id, new { decision = "approved-p9" }, "P9-DELIVERY-0003",
                       clientSecret: "wrong-secret"))
            {
                Assert.Equal(HttpStatusCode.BadRequest, refusedAfter.StatusCode);
            }

            var events = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            Assert.Equal([LifecycleEventTypes.InstanceStarted, LifecycleEventTypes.TaskCreated], events.Select(item => item.Type));
            var task = Assert.Single(await TasksAsync(started.Id));
            Assert.Equal((3, task.Id), (task.NodeId, events[1].SourceId));
            await AssertProducerIdentitiesAsync(events, MessageSecrets("approved-p9", "P9-DELIVERY-0001", "P9-DELIVERY-0002", "P9-DELIVERY-0003"));
        });
    }

    // Message models and requests

    private static string[] MessageSecrets(params string[] values) =>
        [MessageClientId, MessageClientSecret, MessageHeaderValue, .. values];

    private static MessageCatchModel CaptureMessage(List<MessageOutputMappingModel> mappings, bool deliveryIdempotency = false) => new()
    {
        ClientId = MessageClientId,
        ClientSecret = MessageClientSecret,
        HeaderName = MessageHeaderName,
        HeaderValue = MessageHeaderValue,
        DeliveryIdempotency = deliveryIdempotency,
        OutputMappings = mappings
    };

    private static MessageOutputMappingModel StringMapping(string name, bool required) => new()
    {
        Variable = name,
        Path = name,
        DataType = WorkflowVariableTypes.String,
        IsArray = false,
        Required = required
    };

    /// <summary>
    /// Message start #1 (INTAKE) mapping the required caseNumber and the optional approver, user task #2 (REVIEW),
    /// and end #3.
    /// </summary>
    private static WorkflowModel MessageStartModel()
    {
        var suffix = Guid.NewGuid().ToString("N");
        return new WorkflowModel
        {
            Id = "webhook-message-start-" + suffix,
            Name = "Webhook message start " + suffix,
            InitialEventId = null,
            FlowNodes =
            [
                new FlowNodeModel
                {
                    Id = 1,
                    Name = "Case received",
                    ExternalId = "INTAKE",
                    Type = BpmnFlowNodeTypes.MessageStartEvent,
                    Message = CaptureMessage([StringMapping("caseNumber", true), StringMapping("approver", false)])
                },
                new FlowNodeModel { Id = 2, Name = "Review", ExternalId = "REVIEW", Type = BpmnFlowNodeTypes.UserTask },
                new FlowNodeModel { Id = 3, Name = "Done", Type = BpmnFlowNodeTypes.EndEvent }
            ],
            SequenceFlows =
            [
                new SequenceFlowModel { Id = 101, SourceRef = 1, TargetRef = 2 },
                new SequenceFlowModel { Id = 201, Name = "Finish", SourceRef = 2, TargetRef = 3 }
            ]
        };
    }

    /// <summary>Start #1, message catch #2 with permanent delivery receipts, user task #3 (FOLLOW_UP), and end #4.</summary>
    private static WorkflowModel MessageCatchModel()
    {
        var suffix = Guid.NewGuid().ToString("N");
        return new WorkflowModel
        {
            Id = "webhook-message-catch-" + suffix,
            Name = "Webhook message catch " + suffix,
            InitialEventId = 1,
            FlowNodes =
            [
                new FlowNodeModel { Id = 1, Name = "Start", Type = BpmnFlowNodeTypes.StartEvent },
                new FlowNodeModel
                {
                    Id = 2,
                    Name = "Wait for the decision",
                    ExternalId = "WAIT_DECISION",
                    Type = BpmnFlowNodeTypes.IntermediateMessageCatchEvent,
                    Message = CaptureMessage([StringMapping("decision", true)], deliveryIdempotency: true)
                },
                new FlowNodeModel { Id = 3, Name = "Follow up", ExternalId = "FOLLOW_UP", Type = BpmnFlowNodeTypes.UserTask },
                new FlowNodeModel { Id = 4, Name = "Done", Type = BpmnFlowNodeTypes.EndEvent }
            ],
            SequenceFlows =
            [
                new SequenceFlowModel { Id = 101, SourceRef = 1, TargetRef = 2 },
                new SequenceFlowModel { Id = 201, SourceRef = 2, TargetRef = 3 },
                new SequenceFlowModel { Id = 301, Name = "Close", SourceRef = 3, TargetRef = 4 }
            ]
        };
    }

    private async Task<WorkflowDetailDto> CreateWorkflowDetailAsync(WorkflowModel model)
    {
        using var response = await SendAsync(HttpMethod.Post, "/api/workflows", new CreateWorkflowRequest(model, true));
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await ReadAsync<WorkflowDetailDto>(response);
    }

    private async Task<MessageStartAckDto> MessageStartAsync(string workflowKey, object payload, string? idempotencyKey = null)
    {
        using var response = await SendMessageStartAsync(workflowKey, payload, idempotencyKey);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await ReadAsync<MessageStartAckDto>(response);
    }

    private async Task<HttpResponseMessage> SendMessageStartAsync(
        string workflowKey,
        object payload,
        string? idempotencyKey = null,
        string clientSecret = MessageClientSecret,
        string? headerValue = MessageHeaderValue,
        string? selector = null)
    {
        var path = "/api/workflows/" + Uri.EscapeDataString(workflowKey) + "/message-start"
            + (selector is null ? string.Empty : "?startEvent=" + Uri.EscapeDataString(selector));
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(payload, payload.GetType(), options: JsonOptions)
        };
        AddMessageHeaders(request, clientSecret, headerValue, idempotencyKey);
        return await fixture.Client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> SendMessageAsync(
        long instanceId,
        object payload,
        string idempotencyKey,
        string clientSecret = MessageClientSecret)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/instances/{instanceId}/message")
        {
            Content = JsonContent.Create(payload, payload.GetType(), options: JsonOptions)
        };
        AddMessageHeaders(request, clientSecret, MessageHeaderValue, idempotencyKey);
        return await fixture.Client.SendAsync(request);
    }

    private static void AddMessageHeaders(HttpRequestMessage request, string clientSecret, string? headerValue, string? idempotencyKey)
    {
        request.Headers.Add("X-Client-Id", MessageClientId);
        request.Headers.Add("X-Client-Secret", clientSecret);
        if (headerValue is not null)
        {
            request.Headers.Add(MessageHeaderName, headerValue);
        }
        if (idempotencyKey is not null)
        {
            request.Headers.Add(IdempotencyHeaders.Standard, idempotencyKey);
        }
    }

    private static async Task AssertStartConflictAsync(HttpResponseMessage response, string code, long instanceId)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(code, body.RootElement.GetProperty("code").GetString());
        Assert.Equal(instanceId, body.RootElement.GetProperty("instanceId").GetInt64());
        Assert.Equal($"/api/instances/{instanceId}", response.Headers.Location?.OriginalString);
    }

    private async Task<int> InstanceCountAsync(string workflowKey)
    {
        await using var db = fixture.CreateDbContext();
        return await db.WorkflowInstances.CountAsync(instance => instance.WorkflowKey == workflowKey);
    }
}

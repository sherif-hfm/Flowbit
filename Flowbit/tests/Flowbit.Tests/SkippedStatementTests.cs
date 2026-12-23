using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Flowbit.Infrastructure.Repositories;
using Flowbit.Service.Models;
using Flowbit.Service.Services;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Flowbit.Tests;

/// <summary>
/// PERF-01 phase 5 step 6: the engine leaves out a statement that has nothing to do for a
/// definition, a node, or a task. Each test holds one skip's boundary case, the case beside
/// it where the statement must still run, and what keeps the skip true. The last tests show
/// that the checked mode (<c>WorkflowDiagnostics:VerifySkips</c>) refuses a skip that would
/// have left a row or work behind, so a suite run with it on is evidence.
/// </summary>
[Collection(PostgresApiCollection.Name)]
public sealed class SkippedStatementTests(PostgresApiFixture fixture)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private const string TimerSubscriptions = "UPDATE flowbit.timer_subscriptions";
    private const string ConditionalSubscriptions = "UPDATE flowbit.conditional_boundary_subscriptions";
    private const string SignalSubscriptions = "UPDATE flowbit.signal_subscriptions";
    private const string Jobs = "UPDATE flowbit.workflow_jobs";

    [Fact]
    public void FactsFollowTheDefinition()
    {
        var plain = new DefinitionRuntimeFacts(Model(
            [Node(1, BpmnFlowNodeTypes.StartEvent), Node(2, BpmnFlowNodeTypes.UserTask), Node(3, BpmnFlowNodeTypes.EndEvent)],
            [Flow(101, 1, 2), Flow(201, 2, 3)]));
        Assert.False(plain.HasClaimInheritance);
        Assert.False(plain.HasAssignmentInheritance);
        Assert.False(plain.HasMultiInstanceUserTasks);
        Assert.False(plain.HasInclusiveMerges);
        Assert.False(plain.HasConditionalBoundaries);
        Assert.False(plain.HasSignalWaits);
        Assert.All(new[] { 1, 2, 3 }, nodeId => Assert.False(plain.MayOwnTimers(nodeId)));

        var claim = Node(2, BpmnFlowNodeTypes.UserTask);
        claim.RequiresClaim = true;
        claim.ClaimMode = ClaimModes.Previous;
        var assignment = Node(3, BpmnFlowNodeTypes.UserTask);
        assignment.RequiresAssignment = true;
        assignment.AssignmentMode = AssignmentModes.FromNode;
        assignment.InheritAssignmentFromNodeId = 2;
        var voting = Node(4, BpmnFlowNodeTypes.UserTask);
        voting.MultiInstance = new MultiInstanceModel();
        var timerBoundary = Node(6, BpmnFlowNodeTypes.TimerBoundaryEvent);
        timerBoundary.AttachedToRef = 2;
        var conditionalBoundary = Node(7, BpmnFlowNodeTypes.ConditionalBoundaryEvent);
        conditionalBoundary.AttachedToRef = 3;
        var full = new DefinitionRuntimeFacts(Model(
            [
                Node(1, BpmnFlowNodeTypes.StartEvent), claim, assignment, voting,
                Node(5, BpmnFlowNodeTypes.InclusiveGateway), timerBoundary, conditionalBoundary,
                Node(8, BpmnFlowNodeTypes.IntermediateTimerCatchEvent),
                Node(9, BpmnFlowNodeTypes.IntermediateSignalCatchEvent),
                Node(10, BpmnFlowNodeTypes.InclusiveGateway),
                Node(11, BpmnFlowNodeTypes.EndEvent)
            ],
            // Gateway 5 merges: one outgoing flow. Gateway 10 splits: two.
            [Flow(501, 5, 11), Flow(1001, 10, 2), Flow(1002, 10, 3)]));
        Assert.True(full.HasClaimInheritance);
        Assert.True(full.HasAssignmentInheritance);
        Assert.True(full.HasMultiInstanceUserTasks);
        Assert.True(full.HasInclusiveMerges);
        Assert.True(full.HasConditionalBoundaries);
        Assert.True(full.HasSignalWaits);
        // The host of a timer boundary, the boundary, and a timer catch; nothing else.
        Assert.Equal([2, 6, 8], Enumerable.Range(1, 11).Where(full.MayOwnTimers));

        // A split alone is no merge, and a task that requires assignment inherits no claim.
        var claimWithAssignment = Node(2, BpmnFlowNodeTypes.UserTask);
        claimWithAssignment.ClaimMode = ClaimModes.Previous;
        claimWithAssignment.RequiresAssignment = true;
        var none = new DefinitionRuntimeFacts(Model(
            [claimWithAssignment, Node(10, BpmnFlowNodeTypes.InclusiveGateway)],
            [Flow(1001, 10, 2), Flow(1002, 10, 2)]));
        Assert.False(none.HasClaimInheritance);
        Assert.False(none.HasAssignmentInheritance);
        Assert.False(none.HasInclusiveMerges);
    }

    [Fact]
    public async Task ATokenCancelsItsTimerOnlyWhenItLeavesANodeThatCanOwnOne()
    {
        using var client = Client(Host(verifySkips: false));
        var workflowId = await PublishAsync(client, TwoStepApproval("skip-timer"));
        var instanceId = await StartAsync(client, workflowId);

        // The first task hosts no timer boundary, and the definition has no conditional
        // boundary and no signal wait: leaving it sends no cancellation at all.
        var leftPlainTask = await CapturedAsync(() => TakeAsync(client, instanceId, 102));
        Assert.DoesNotContain(leftPlainTask, sql => sql.Contains(TimerSubscriptions, StringComparison.Ordinal));
        Assert.DoesNotContain(leftPlainTask, sql => sql.Contains(ConditionalSubscriptions, StringComparison.Ordinal));
        Assert.DoesNotContain(leftPlainTask, sql => sql.Contains(SignalSubscriptions, StringComparison.Ordinal));
        Assert.DoesNotContain(leftPlainTask, sql => sql.Contains(Jobs, StringComparison.Ordinal));
        Assert.Equal(["active"], await TimerStatusesAsync(instanceId));
        Assert.Equal(["queued"], await TimerJobStatusesAsync(instanceId));

        // The second task hosts a timer boundary: leaving it cancels the subscription and its job.
        var leftTimedTask = await CapturedAsync(() => TakeAsync(client, instanceId, 103));
        Assert.Contains(leftTimedTask, sql => sql.Contains(TimerSubscriptions, StringComparison.Ordinal));
        Assert.Contains(leftTimedTask, sql => sql.Contains(Jobs, StringComparison.Ordinal));
        Assert.DoesNotContain(leftTimedTask, sql => sql.Contains(ConditionalSubscriptions, StringComparison.Ordinal));
        Assert.Equal(["cancelled"], await TimerStatusesAsync(instanceId));
        Assert.Equal(["cancelled"], await TimerJobStatusesAsync(instanceId));
    }

    [Fact]
    public async Task ADefinitionWithAConditionalBoundaryStillCancelsItsSubscription()
    {
        using var client = Client(Host(verifySkips: false));
        var workflowId = await PublishAsync(client, ConditionalBoundaryWorkflow("skip-conditional"));
        var instanceId = await StartAsync(client, workflowId);
        Assert.Equal(["active"], await ConditionalStatusesAsync(instanceId));

        var left = await CapturedAsync(() => TakeAsync(client, instanceId, 201));

        Assert.Contains(left, sql => sql.Contains(ConditionalSubscriptions, StringComparison.Ordinal));
        // The task hosts no timer boundary, so the timer statements are still left out.
        Assert.DoesNotContain(left, sql => sql.Contains(TimerSubscriptions, StringComparison.Ordinal));
        Assert.Equal(["cancelled"], await ConditionalStatusesAsync(instanceId));
    }

    [Fact]
    public async Task AVersionChangeIsRefusedWhileASubscriptionsBoundaryIsMissing()
    {
        // What keeps both stored-row skips true: an instance cannot move to a version in
        // which the boundary of one of its open subscriptions is gone, so a token never owns
        // a subscription that its definition's facts do not know of.
        using var client = Client(Host(verifySkips: false));

        var timed = TwoStepApproval("skip-version-timer");
        var timedId = await PublishAsync(client, timed);
        var timedInstance = await StartAsync(client, timedId);
        await TakeAsync(client, timedInstance, 102);
        Assert.Equal(["active"], await TimerStatusesAsync(timedInstance));
        var withoutTimer = timed.DeepClone();
        Remove(withoutTimer["flowNodes"]!.AsArray(), node => node["id"]!.GetValue<int>() == 5);
        Remove(withoutTimer["sequenceFlows"]!.AsArray(), flow => flow["id"]!.GetValue<int>() == 105);
        var timerPreview = await PreviewAsync(client, timedInstance, await PublishVersionAsync(client, timedId, withoutTimer));
        Assert.False(timerPreview.Compatible);
        Assert.Contains(timerPreview.Blockers, blocker => blocker.Code == WorkflowVersionCompatibilityCodes.OpenTimerNodeMissing);
        Assert.Contains(timerPreview.Blockers, blocker => blocker.Code == WorkflowVersionCompatibilityCodes.AttachedTimerContractChanged);

        var conditional = ConditionalBoundaryWorkflow("skip-version-conditional");
        var conditionalId = await PublishAsync(client, conditional);
        var conditionalInstance = await StartAsync(client, conditionalId);
        var withoutBoundary = conditional.DeepClone();
        Remove(withoutBoundary["flowNodes"]!.AsArray(), node => node["id"]!.GetValue<int>() is 4 or 5);
        Remove(withoutBoundary["sequenceFlows"]!.AsArray(), flow => flow["id"]!.GetValue<int>() == 401);
        var conditionalPreview = await PreviewAsync(
            client, conditionalInstance, await PublishVersionAsync(client, conditionalId, withoutBoundary));
        Assert.False(conditionalPreview.Compatible);
        Assert.Contains(
            conditionalPreview.Blockers,
            blocker => blocker.Code == WorkflowVersionCompatibilityCodes.OpenConditionalBoundaryNodeMissing);
        Assert.Contains(
            conditionalPreview.Blockers,
            blocker => blocker.Code == WorkflowVersionCompatibilityCodes.AttachedConditionalBoundaryContractChanged);
    }

    [Fact]
    public async Task ATaskWithoutAVisibilityConditionSkipsTheCheckAndOneWithItRunsIt()
    {
        using var client = Client(Host(verifySkips: false));
        var workflowId = await PublishAsync(client, VisibilityWorkflow("skip-visibility"));
        var instanceId = await StartAsync(client, workflowId, new { visible = false });
        var open = await UserTaskId(instanceId, nodeId: 3);
        var conditioned = await UserTaskId(instanceId, nodeId: 4);

        fixture.CommandCounter.Reset(captureReaderCommandTexts: true);
        using (var response = await client.GetAsync($"/api/user-tasks/{open}/flows"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        Assert.DoesNotContain(fixture.CommandCounter.ReaderCommandTexts, IsVisibilityCheck);

        fixture.CommandCounter.Reset(captureReaderCommandTexts: true);
        using (var response = await client.GetAsync($"/api/user-tasks/{conditioned}/flows"))
        {
            // Its condition is false, and only the statement can say so.
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        Assert.Single(fixture.CommandCounter.ReaderCommandTexts, IsVisibilityCheck);
        fixture.CommandCounter.Reset();

        // The action re-checks under its lock: hidden for the conditioned task, taken for the other.
        using (var hidden = await client.PostAsJsonAsync(
                   $"/api/user-tasks/{conditioned}/flows/401", new { variables = new { } }))
        {
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        }
        using var taken = await client.PostAsJsonAsync($"/api/user-tasks/{open}/flows/301", new { variables = new { } });
        Assert.True(taken.IsSuccessStatusCode, await taken.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task TheCheckedModeRefusesASkippedCancellationThatWouldHaveChangedARow()
    {
        var workflowKey = $"skip-checked-timer-{Guid.NewGuid():N}";
        using var checkedClient = Client(Host(verifySkips: true));
        using var plainClient = Client(Host(verifySkips: false));
        var workflowId = await PublishAsync(plainClient, TwoStepApproval(workflowKey, unique: false));
        var instanceId = await StartAsync(plainClient, workflowId);
        // A row the engine never writes: a timer subscription owned by a token that rests
        // on a task without a timer boundary.
        await AddStrayTimerSubscriptionAsync(workflowId, workflowKey, instanceId);

        var verifiedBefore = SkipVerification.Verified;
        var violationsBefore = SkipVerification.Violations;
        var refused = await Assert.ThrowsAsync<SkippedStatementException>(() => TakeAsync(checkedClient, instanceId, 102));
        Assert.Contains("timer subscription", refused.Message, StringComparison.Ordinal);
        Assert.True(SkipVerification.Verified > verifiedBefore);
        Assert.Equal(violationsBefore + 1, SkipVerification.Violations);
        // The request rolled back: the token still rests on the first task.
        Assert.Equal([2], await ActiveTaskNodesAsync(instanceId));
        Assert.Equal(["active"], await TimerStatusesAsync(instanceId));

        // The control: without the check the action succeeds and leaves the stray row, which
        // is what a wrong skip would cost. The second task's own subscription is beside it.
        await TakeAsync(plainClient, instanceId, 102);
        Assert.Equal([3], await ActiveTaskNodesAsync(instanceId));
        Assert.Equal(["active", "active"], await TimerStatusesAsync(instanceId));
    }

    [Fact]
    public async Task TheCheckedModeRefusesASkippedReadThatWouldHaveLedToWork()
    {
        using var checkedClient = Client(Host(verifySkips: true));
        var definition = TwoStepApproval("skip-checked-read");
        var second = definition["flowNodes"]!.AsArray().Single(node => node!["id"]!.GetValue<int>() == 3)!;
        second["requiresClaim"] = true;
        second["claimMode"] = ClaimModes.Previous;
        var workflowId = await PublishAsync(checkedClient, definition);
        // Facts that deny what the definition has, as a wrong pairing of a definition with
        // another definition's id would give. Nothing has asked for this id's facts yet.
        var wrongFacts = DefinitionRuntimeFactsCache.Get(workflowId, Model([], []));
        Assert.False(wrongFacts.HasClaimInheritance);

        var violationsBefore = SkipVerification.Violations;
        var refused = await Assert.ThrowsAsync<SkippedStatementException>(() => StartAndTakeAsync(checkedClient, workflowId));

        Assert.Contains("claim inheritance", refused.Message, StringComparison.Ordinal);
        Assert.Equal(violationsBefore + 1, SkipVerification.Violations);
    }

    [Fact]
    public async Task TheCheckedModeAcceptsEverySkipOfAnOrdinaryRun()
    {
        using var client = Client(Host(verifySkips: true));
        var workflowId = await PublishAsync(client, TwoStepApproval("skip-checked-run"));
        var verifiedBefore = SkipVerification.Verified;
        var violationsBefore = SkipVerification.Violations;

        var instanceId = await StartAsync(client, workflowId);
        var sent = await CapturedAsync(() => TakeAsync(client, instanceId, 102));
        await TakeAsync(client, instanceId, 103);

        // The mode sends the statements the plain host leaves out, and none changed a row.
        Assert.Contains(sent, sql => sql.Contains(TimerSubscriptions, StringComparison.Ordinal));
        Assert.Contains(sent, sql => sql.Contains(ConditionalSubscriptions, StringComparison.Ordinal));
        Assert.Contains(sent, sql => sql.Contains(SignalSubscriptions, StringComparison.Ordinal));
        Assert.True(SkipVerification.Verified >= verifiedBefore + 10, $"{SkipVerification.Verified - verifiedBefore} verified");
        Assert.Equal(violationsBefore, SkipVerification.Violations);
        Assert.Equal(["cancelled"], await TimerStatusesAsync(instanceId));
    }

    // ---------------------------------------------------------------- hosts and requests

    private WebApplicationFactory<Program> Host(bool verifySkips) =>
        fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton(new WorkflowDiagnosticsOptions { VerifySkips = verifySkips })));

    private static HttpClient Client(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User", "skip-admin");
        client.DefaultRequestHeaders.Add("X-Test-Roles", "admin");
        return client;
    }

    private async Task<IReadOnlyList<string>> CapturedAsync(Func<Task> request)
    {
        fixture.CommandCounter.Reset(captureReaderCommandTexts: true);
        try
        {
            await request();
            return fixture.CommandCounter.NonQueryCommandTexts;
        }
        finally
        {
            fixture.CommandCounter.Reset();
        }
    }

    private static bool IsVisibilityCheck(string sql) =>
        sql.Contains("evaluate_inbox_visibility_condition", StringComparison.Ordinal);

    private static async Task<long> PublishAsync(HttpClient client, JsonNode definition) =>
        (await PostAsync(client, "/api/workflows", new { definition, publish = true }, HttpStatusCode.Created))["id"]!
        .GetValue<long>();

    private static async Task<long> PublishVersionAsync(HttpClient client, long sourceId, JsonNode definition)
    {
        using var response = await client.PutAsJsonAsync($"/api/workflows/{sourceId}", new { definition, publish = true });
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        return JsonNode.Parse(text)!["id"]!.GetValue<long>();
    }

    private static async Task<long> StartAsync(HttpClient client, long workflowId, object? variables = null) =>
        (await PostAsync(client, "/api/instances", new { workflowId, variables = variables ?? new { } }, null))["id"]!
        .GetValue<long>();

    private static Task TakeAsync(HttpClient client, long instanceId, int flowId) =>
        PostAsync(client, $"/api/instances/{instanceId}/flows/{flowId}", new { variables = new { } }, null);

    private static async Task StartAndTakeAsync(HttpClient client, long workflowId)
    {
        var instanceId = await StartAsync(client, workflowId);
        await TakeAsync(client, instanceId, 102);
    }

    private static async Task<InstanceVersionChangePreviewDto> PreviewAsync(
        HttpClient client, long instanceId, long targetWorkflowId)
    {
        using var response = await client.PostAsJsonAsync(
            $"/api/instances/{instanceId}/version-change/preview",
            new PreviewInstanceVersionChangeRequest(targetWorkflowId));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        return JsonSerializer.Deserialize<InstanceVersionChangePreviewDto>(text, Json)!;
    }

    private static async Task<JsonNode> PostAsync(HttpClient client, string path, object body, HttpStatusCode? expected)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(
            expected is { } status ? response.StatusCode == status : response.IsSuccessStatusCode,
            $"{path}: {(int)response.StatusCode} {text}");
        return JsonNode.Parse(text)!;
    }

    // ---------------------------------------------------------------- stored rows

    private async Task<IReadOnlyList<string>> TimerStatusesAsync(long instanceId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.TimerSubscriptions.AsNoTracking()
            .Where(subscription => subscription.InstanceId == instanceId)
            .OrderBy(subscription => subscription.Id)
            .Select(subscription => subscription.Status)
            .ToListAsync();
    }

    private async Task<IReadOnlyList<string>> TimerJobStatusesAsync(long instanceId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.WorkflowJobs.AsNoTracking()
            .Where(job => job.InstanceId == instanceId && job.TimerSubscriptionId != null)
            .OrderBy(job => job.Id)
            .Select(job => job.Status)
            .ToListAsync();
    }

    private async Task<IReadOnlyList<string>> ConditionalStatusesAsync(long instanceId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.ConditionalBoundarySubscriptions.AsNoTracking()
            .Where(subscription => subscription.InstanceId == instanceId)
            .OrderBy(subscription => subscription.Id)
            .Select(subscription => subscription.Status)
            .ToListAsync();
    }

    private async Task<IReadOnlyList<int>> ActiveTaskNodesAsync(long instanceId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.UserTasks.AsNoTracking()
            .Where(task => task.InstanceId == instanceId && task.Status == UserTaskRecordStatuses.Active)
            .OrderBy(task => task.Id)
            .Select(task => task.NodeId)
            .ToListAsync();
    }

    private async Task<long> UserTaskId(long instanceId, int nodeId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.UserTasks.AsNoTracking()
            .Where(task => task.InstanceId == instanceId && task.NodeId == nodeId)
            .Select(task => task.Id)
            .SingleAsync();
    }

    private async Task AddStrayTimerSubscriptionAsync(long workflowId, string workflowKey, long instanceId)
    {
        await using var db = fixture.CreateDbContext();
        var token = await db.ExecutionTokens.AsNoTracking().SingleAsync(token => token.InstanceId == instanceId);
        Assert.Equal(2, token.NodeId);
        var dueAt = DateTimeOffset.UtcNow.AddHours(1);
        await new TimerSubscriptionRepository(db).CreateAsync(
            new TimerSubscriptionCreateRecord
            {
                InstanceId = instanceId,
                WorkflowDefinitionId = workflowId,
                WorkflowKey = workflowKey,
                TokenId = token.Id,
                ActivationId = token.ActivationId,
                TimerNodeId = 5,
                TimerNodeName = "approval2 timer",
                AttachedToNodeId = 3,
                ScheduleKind = TimerScheduleKinds.Duration,
                ScheduleExpression = "PT1H",
                NextDueAt = dueAt,
                CancelActivity = true
            },
            default);
    }

    // ---------------------------------------------------------------- definitions

    private static JsonNode TwoStepApproval(string key, bool unique = true)
    {
        // Task 2 hosts nothing; task 3 hosts a one-minute timer boundary (node 5).
        var definition = JsonNode.Parse(ExampleWorkflowData.Read("examples/basics/02-two-step-approval.json"))!;
        definition["id"] = unique ? $"{key}-{Guid.NewGuid():N}" : key;
        return definition;
    }

    private static JsonNode ConditionalBoundaryWorkflow(string key) => JsonNode.Parse(
        $$"""
        {
          "id": "{{key}}-{{Guid.NewGuid():N}}",
          "name": "Conditional boundary skip",
          "initialEventId": 1,
          "variables": [
            { "id": 1, "name": "flag", "dataType": "boolean", "isArray": false, "defaultValue": false }
          ],
          "lanes": [],
          "flowNodes": [
            { "id": 1, "name": "start", "type": "startEvent", "x": 40, "y": 60 },
            { "id": 2, "name": "work", "type": "userTask", "x": 200, "y": 40 },
            { "id": 3, "name": "done", "type": "endEvent", "x": 480, "y": 60 },
            { "id": 4, "name": "flagged", "type": "conditionalBoundaryEvent", "attachedToRef": 2,
              "conditional": { "condition": "flag == true" }, "x": 280, "y": 110 },
            { "id": 5, "name": "flagged end", "type": "endEvent", "x": 480, "y": 180 }
          ],
          "sequenceFlows": [
            { "id": 101, "name": "", "sourceRef": 1, "targetRef": 2 },
            { "id": 201, "name": "finish", "sourceRef": 2, "targetRef": 3 },
            { "id": 401, "name": "", "sourceRef": 4, "targetRef": 5 }
          ]
        }
        """)!;

    private static JsonNode VisibilityWorkflow(string key) => JsonNode.Parse(
        $$"""
        {
          "id": "{{key}}-{{Guid.NewGuid():N}}",
          "name": "Visibility skip",
          "initialEventId": 1,
          "variables": [],
          "lanes": [],
          "flowNodes": [
            { "id": 1, "name": "start", "type": "startEvent", "x": 40, "y": 100,
              "variables": [ { "id": 1, "name": "visible", "dataType": "boolean", "isArray": false, "required": true } ] },
            { "id": 2, "name": "both", "type": "parallelGateway", "x": 160, "y": 94 },
            { "id": 3, "name": "open task", "type": "userTask", "x": 300, "y": 20 },
            { "id": 4, "name": "conditioned task", "type": "userTask", "x": 300, "y": 160,
              "inboxVisibilityCondition": "[visible] == true" },
            { "id": 5, "name": "open done", "type": "endEvent", "x": 560, "y": 32 },
            { "id": 6, "name": "conditioned done", "type": "endEvent", "x": 560, "y": 172 }
          ],
          "sequenceFlows": [
            { "id": 101, "name": "", "sourceRef": 1, "targetRef": 2 },
            { "id": 201, "name": "", "sourceRef": 2, "targetRef": 3 },
            { "id": 202, "name": "", "sourceRef": 2, "targetRef": 4 },
            { "id": 301, "name": "finish", "sourceRef": 3, "targetRef": 5 },
            { "id": 401, "name": "finish", "sourceRef": 4, "targetRef": 6 }
          ]
        }
        """)!;

    private static void Remove(JsonArray array, Func<JsonNode, bool> match)
    {
        foreach (var item in array.Where(item => match(item!)).ToArray())
        {
            array.Remove(item);
        }
    }

    private static WorkflowModel Model(IReadOnlyList<FlowNodeModel> nodes, IReadOnlyList<SequenceFlowModel> flows) => new()
    {
        Id = "skip-facts",
        Name = "Skip facts",
        FlowNodes = [.. nodes],
        SequenceFlows = [.. flows]
    };

    private static FlowNodeModel Node(int id, string type) => new() { Id = id, Name = $"node {id}", Type = type };

    private static SequenceFlowModel Flow(int id, int source, int target) =>
        new() { Id = id, SourceRef = source, TargetRef = target };
}

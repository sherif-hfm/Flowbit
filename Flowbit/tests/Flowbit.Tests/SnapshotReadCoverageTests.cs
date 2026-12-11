using System.Data;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Flowbit.Service.Models;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;
using Xunit;

namespace Flowbit.Tests;

/// <summary>
/// Every read that builds one response from several statements runs them in one repeatable-read
/// transaction. <see cref="InstanceProjectionTests"/> shows what a mixed read looks like for
/// detail and the list; these tests hold each route to the rule, so a statement added outside
/// the snapshot, or a route moved off it, fails here.
/// </summary>
[Collection(PostgresApiCollection.Name)]
public sealed class SnapshotReadCoverageTests(PostgresApiFixture fixture)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const string ClientId = "snapshot-distributor";
    private const string ClientSecret = "snapshot-distributor-secret";
    private const string ManagerRole = "SnapshotManager";

    [Fact]
    public async Task EveryMultiStatementReadRunsInOneRepeatableReadTransaction()
    {
        var workflow = await CreateWorkflowAsync();
        var instance = await StartAsync(workflow.Id);
        var key = Uri.EscapeDataString(workflow.WorkflowKey);

        await AssertOneSnapshotAsync(
            "instance detail",
            () => SendJwtAsync(HttpMethod.Get, $"/api/instances/{instance.Id}"),
            async response => Assert.Equal(instance.Id, (await ReadAsync<InstanceDetailDto>(response)).Id));

        await AssertOneSnapshotAsync(
            "instance list",
            () => SendJwtAsync(HttpMethod.Get, $"/api/instances?instanceId={instance.Id}&includeVariables=true"),
            async response => Assert.Single((await ReadAsync<PagedResult<InstanceSummaryDto>>(response)).Items));
        await AssertOneSnapshotAsync(
            "instance search",
            () => SendJwtAsync(
                HttpMethod.Post, "/api/instances/search", new { instanceId = instance.Id, includeVariables = true }),
            async response => Assert.Single((await ReadAsync<PagedResult<InstanceSummaryDto>>(response)).Items));

        await AssertOneSnapshotAsync(
            "task management list",
            () => SendJwtAsync(HttpMethod.Get, $"/api/user-tasks/manage?instanceId={instance.Id}"),
            async response => Assert.Single((await ReadAsync<PagedResult<ManagedUserTaskDto>>(response)).Items));
        await AssertOneSnapshotAsync(
            "task management search",
            () => SendJwtAsync(HttpMethod.Post, "/api/user-tasks/manage/search", new { instanceId = instance.Id }),
            async response => Assert.Single((await ReadAsync<PagedResult<ManagedUserTaskDto>>(response)).Items));

        await AssertOneSnapshotAsync(
            "task distribution list",
            () => SendDistributorAsync(
                HttpMethod.Get,
                $"/api/task-distribution/workflows/{key}/tasks?instanceId={instance.Id}&includeVariables=true"),
            async response => Assert.Single((await ReadAsync<PagedResult<ManagedUserTaskDto>>(response)).Items));
        await AssertOneSnapshotAsync(
            "task distribution search",
            () => SendDistributorAsync(
                HttpMethod.Post,
                $"/api/task-distribution/workflows/{key}/tasks/search",
                new { instanceId = instance.Id, includeVariables = true }),
            async response => Assert.Single((await ReadAsync<PagedResult<ManagedUserTaskDto>>(response)).Items));

        long executionId = 0;
        await AssertOneSnapshotAsync(
            "node-execution list",
            () => SendJwtAsync(HttpMethod.Get, $"/api/node-executions?instanceId={instance.Id}"),
            async response =>
            {
                var page = await ReadAsync<PagedResult<NodeExecutionSummaryDto>>(response);
                Assert.NotEmpty(page.Items);
                executionId = page.Items[0].Id;
            });
        await AssertOneSnapshotAsync(
            "node-execution search",
            () => SendJwtAsync(HttpMethod.Post, "/api/node-executions/search", new { instanceId = instance.Id }),
            async response => Assert.NotEmpty((await ReadAsync<PagedResult<NodeExecutionSummaryDto>>(response)).Items));
        await AssertOneSnapshotAsync(
            "node-execution detail",
            () => SendJwtAsync(HttpMethod.Get, $"/api/node-executions/{executionId}"),
            async response => Assert.Equal(executionId, (await ReadAsync<NodeExecutionDetailDto>(response)).Id));
    }

    [Fact]
    public async Task ACommandReadsItsDetailResponseInOneSnapshotAfterItsCommit()
    {
        var workflow = await CreateWorkflowAsync();
        var instance = await StartAsync(workflow.Id);

        fixture.CommandCounter.Reset(captureReaderCommandTexts: true);
        using var response = await SendJwtAsync(
            HttpMethod.Post, $"/api/instances/{instance.Id}/flows/201", new TakeFlowRequest(null), "worker", "Worker");
        var commands = fixture.CommandCounter.ReaderCommandTransactions;
        fixture.CommandCounter.Reset();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(WorkflowInstanceStatuses.Completed, (await ReadAsync<InstanceDetailDto>(response)).Status);

        // The command's own statements run in its locking transaction. The detail it returns is
        // read afterwards: the last statements of the request, all in one snapshot.
        var detail = commands.Reverse()
            .TakeWhile(command => command?.IsolationLevel == IsolationLevel.RepeatableRead)
            .ToArray();
        Assert.True(detail.Length >= 10, $"Only {detail.Length} trailing statements ran in a snapshot.");
        Assert.All(detail, command => Assert.Same(detail[0]!.Transaction, command!.Transaction));
        Assert.Contains(commands, command => command is { IsolationLevel: IsolationLevel.ReadCommitted });
    }

    // From its first statement inside a transaction, the read stays inside that one transaction,
    // which is repeatable read. What precedes it is authorization, read before the snapshot.
    private async Task AssertOneSnapshotAsync(
        string read,
        Func<Task<HttpResponseMessage>> send,
        Func<HttpResponseMessage, Task> check)
    {
        fixture.CommandCounter.Reset(captureReaderCommandTexts: true);
        using var response = await send();
        var commands = fixture.CommandCounter.ReaderCommandTransactions;
        var texts = fixture.CommandCounter.ReaderCommandTexts;
        fixture.CommandCounter.Reset();

        Assert.True(response.StatusCode == HttpStatusCode.OK, $"The {read} returned {(int)response.StatusCode}.");
        await check(response);

        var first = commands.ToList().FindIndex(command => command is not null);
        Assert.True(first >= 0, $"The {read} ran no statement in a transaction.");
        var snapshot = commands[first]!;
        Assert.True(
            snapshot.IsolationLevel == IsolationLevel.RepeatableRead,
            $"The {read} read at {snapshot.IsolationLevel}.");
        for (var index = first; index < commands.Count; index++)
        {
            Assert.True(
                commands[index] is { } command && ReferenceEquals(command.Transaction, snapshot.Transaction),
                $"The {read} ran a statement outside its snapshot: {texts[index]}");
        }

        Assert.True(
            commands.Count - first >= 2,
            $"The {read} ran {commands.Count - first} statement in its snapshot; the test needs a read of several.");
    }

    private async Task<WorkflowDetailDto> CreateWorkflowAsync()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var model = new WorkflowModel
        {
            Id = $"tests-snapshot-reads-{suffix}",
            Name = $"Tests snapshot reads {suffix}",
            InitialEventId = 1,
            TaskAssignmentRoles = [ManagerRole],
            TaskDistribution = new TaskDistributionModel { ClientId = ClientId, ClientSecret = ClientSecret },
            FlowNodes =
            [
                new FlowNodeModel
                {
                    Id = 1,
                    Name = "Start",
                    Type = BpmnFlowNodeTypes.StartEvent,
                    Variables =
                    [
                        new VariableModel
                        {
                            Id = 1,
                            Name = "region",
                            DataType = WorkflowVariableTypes.String,
                            Required = false
                        }
                    ]
                },
                new FlowNodeModel
                {
                    Id = 2,
                    Name = "Review",
                    Type = BpmnFlowNodeTypes.UserTask,
                    Roles = ["Worker"]
                },
                new FlowNodeModel { Id = 3, Name = "Done", Type = BpmnFlowNodeTypes.EndEvent }
            ],
            SequenceFlows =
            [
                new SequenceFlowModel { Id = 101, SourceRef = 1, TargetRef = 2 },
                new SequenceFlowModel { Id = 201, Name = "Complete", SourceRef = 2, TargetRef = 3 }
            ]
        };
        using var response = await SendJwtAsync(HttpMethod.Post, "/api/workflows", new CreateWorkflowRequest(model, true));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await ReadAsync<WorkflowDetailDto>(response);
    }

    private async Task<InstanceDetailDto> StartAsync(long workflowId)
    {
        var variables = new Dictionary<string, JsonElement>
        {
            ["region"] = JsonSerializer.SerializeToElement("north")
        };
        using var response = await SendJwtAsync(
            HttpMethod.Post,
            "/api/instances?detail=full",
            new StartInstanceRequest(workflowId, null, null, variables),
            "starter",
            "Worker");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await ReadAsync<InstanceDetailDto>(response);
    }

    private async Task<HttpResponseMessage> SendDistributorAsync(HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        request.Headers.Add("X-Client-Id", ClientId);
        request.Headers.Add("X-Client-Secret", ClientSecret);
        return await fixture.Client.SendAsync(request);
    }

    // The default caller holds the list role and the workflow's manager role, which also grants
    // node-activity reads whatever another test left in NodeExecution.RequiredRole.
    private async Task<HttpResponseMessage> SendJwtAsync(
        HttpMethod method,
        string path,
        object? body = null,
        string user = "snapshot-reader",
        params string[] roles)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        ApiTestAuth.Authorize(request, user, roles.Length == 0 ? ["admin", ManagerRole] : roles);
        return await fixture.Client.SendAsync(request);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<T>(JsonOptions)
        ?? throw new InvalidOperationException("Response body was empty.");
}

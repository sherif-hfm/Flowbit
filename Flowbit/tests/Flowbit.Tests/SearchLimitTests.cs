using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Serilog.Core;
using Serilog.Events;
using Flowbit.Infrastructure.Data;
using Flowbit.Infrastructure.Repositories;
using Flowbit.Service.Abstractions;
using Flowbit.Service.Models;
using Flowbit.Service.Services;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;
using Xunit;

namespace Flowbit.Tests;

/// <summary>
/// The search limit of PERF-01 phase 2: a search that runs past
/// <see cref="WorkflowSearchOptions.TimeoutSeconds"/> is answered <c>400</c> with the code
/// <c>search_too_broad</c>, not <c>500</c>. Each test makes a read wait by holding an
/// <c>ACCESS EXCLUSIVE</c> lock on a table it uses, with the limit at one second.
/// </summary>
[Collection(PostgresApiCollection.Name)]
public sealed class SearchLimitTests(PostgresApiFixture fixture)
{
    private const string ClientId = "search-limit-distributor";
    private const string ClientSecret = "search-limit-distributor-secret";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static TheoryData<string> Reads => new()
    {
        "inbox", "task management", "task distribution", "instances", "node executions"
    };

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task ASearchPastItsLimitIsRefusedAsTooBroadAndTheConnectionStillWorks(string read)
    {
        var marker = $"TOO-BROAD-{Guid.NewGuid():N}";
        var workflowKey = await CreateDistributedWorkflowAsync();
        var logs = new CapturingSink();
        await using var factory = fixture.Factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton(new WorkflowSearchOptions { TimeoutSeconds = 1 });
                services.AddSingleton<ILogEventSink>(logs);
            }));
        using var client = factory.CreateClient();
        var (table, route) = read switch
        {
            "inbox" => ("user_tasks", "/api/instances/inbox/search"),
            "task management" => ("user_tasks", "/api/user-tasks/manage"),
            "task distribution" => ("user_tasks", "/api/task-distribution/workflows/{workflowKey}/tasks/search"),
            "instances" => ("workflow_instances", "/api/instances/"),
            _ => ("node_executions", "/api/node-executions/search")
        };

        await using (var holder = await fixture.DataSource.OpenConnectionAsync())
        await using (var transaction = await holder.BeginTransactionAsync())
        {
            await using (var lockTable = new NpgsqlCommand($"LOCK TABLE flowbit.{table} IN ACCESS EXCLUSIVE MODE", holder, transaction))
            {
                await lockTable.ExecuteNonQueryAsync();
            }

            using var refused = await SendAsync(client, read, workflowKey, marker);
            var body = await refused.Content.ReadAsStringAsync();
            Assert.True(refused.StatusCode == HttpStatusCode.BadRequest, $"{read}: {(int)refused.StatusCode} {body}");
            using var document = JsonDocument.Parse(body);
            Assert.Equal(WorkflowSearchTooBroadException.Code, document.RootElement.GetProperty("code").GetString());
            Assert.Equal(
                "The search did not finish within 1 second. Narrow it with more filters or a shorter time range, or try again.",
                document.RootElement.GetProperty("error").GetString());
            await transaction.RollbackAsync();
        }

        // The warning names the route and the limit, and no log entry holds a filter value.
        var warning = Assert.Single(logs.Events, item =>
            item.MessageTemplate.Text.StartsWith("A search on", StringComparison.Ordinal));
        Assert.Equal(LogEventLevel.Warning, warning.Level);
        Assert.Equal(route, Scalar(warning, "Route"));
        Assert.Equal(1, Scalar(warning, "TimeoutSeconds"));
        Assert.Null(warning.Exception);
        Assert.DoesNotContain(logs.Events, item =>
            item.RenderMessage().Contains(marker, StringComparison.Ordinal)
            || item.Exception?.ToString().Contains(marker, StringComparison.Ordinal) == true);

        // The pooled connection that ran the cancelled statement serves the next search.
        using var accepted = await SendAsync(client, read, workflowKey, marker);
        Assert.True(accepted.StatusCode == HttpStatusCode.OK,
            $"{read}: {(int)accepted.StatusCode} {await accepted.Content.ReadAsStringAsync()}");
    }

    [Fact]
    public async Task ACancelledSearchIsACancellationNotATooBroadSearch()
    {
        await using (var holder = await fixture.DataSource.OpenConnectionAsync())
        await using (var transaction = await holder.BeginTransactionAsync())
        {
            await using (var lockTable = new NpgsqlCommand(
                             "LOCK TABLE flowbit.workflow_instances IN ACCESS EXCLUSIVE MODE", holder, transaction))
            {
                await lockTable.ExecuteNonQueryAsync();
            }

            await using var db = fixture.CreateDbContext();
            var repository = new WorkflowRuntimeRepository(db, searchOptions: new WorkflowSearchOptions { TimeoutSeconds = 10 });
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            var exception = await Assert.ThrowsAnyAsync<Exception>(() => repository.ListInstancesAsync(
                null, null, null, null, null, null, null, null, [],
                new InstanceListAuthorization(true, []), null, false, 1, 50, cancellation.Token));
            Assert.IsNotType<WorkflowSearchTooBroadException>(exception);
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            await transaction.RollbackAsync();
        }
    }

    [Fact]
    public async Task TheScopeRunsItsReadInItsOwnTransactionOrSetsTheLimitBackInACallersTransaction()
    {
        var options = new WorkflowSearchOptions { TimeoutSeconds = 7 };
        await using var db = fixture.CreateDbContext();
        await db.Database.OpenConnectionAsync();
        try
        {
            var (inside, hadTransaction) = await SearchReadScope.RunAsync(db, options, async _ =>
                (await ShowStatementTimeoutAsync(db), db.Database.CurrentTransaction is not null),
                CancellationToken.None);
            Assert.Equal("7s", inside);
            Assert.True(hadTransaction);
            Assert.Null(db.Database.CurrentTransaction);
            Assert.Equal("0", await ShowStatementTimeoutAsync(db));

            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                Assert.Equal("7s", await SearchReadScope.RunAsync(db, options, _ => ShowStatementTimeoutAsync(db), CancellationToken.None));
                Assert.Same(transaction, db.Database.CurrentTransaction);
                Assert.Equal("0", await ShowStatementTimeoutAsync(db));

                // A read that fails keeps its own error; the caller's transaction is then aborted.
                var failed = await Assert.ThrowsAnyAsync<Exception>(() =>
                    SearchReadScope.RunAsync(db, options, ct => db.Database.ExecuteSqlRawAsync("SELECT 1 / 0", ct), CancellationToken.None));
                Assert.IsNotType<WorkflowSearchTooBroadException>(failed);
                await transaction.RollbackAsync();
            }

            Assert.Equal("0", await ShowStatementTimeoutAsync(db));
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    [Theory]
    [InlineData(15, 30, true)]
    [InlineData(25, 0, true)]
    [InlineData(1, 2, true)]
    [InlineData(0, 30, false)]
    [InlineData(26, 0, false)]
    [InlineData(15, 15, false)]
    [InlineData(20, 10, false)]
    public void TheLimitIsFromOneToTwentyFiveSecondsAndBelowTheCommandTimeout(
        int timeoutSeconds,
        int commandTimeoutSeconds,
        bool accepted)
    {
        var options = new WorkflowSearchOptions { TimeoutSeconds = timeoutSeconds };
        var exception = Record.Exception(() => options.Validate(commandTimeoutSeconds));
        if (accepted)
        {
            Assert.Null(exception);
        }
        else
        {
            Assert.IsType<InvalidOperationException>(exception);
            Assert.Contains("WorkflowSearch:TimeoutSeconds", exception.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheCommandTimeoutIsReadFromTheConnectionString()
    {
        Assert.Equal(30, FlowbitConnectionDefaults.CommandTimeoutSeconds("Host=localhost"));
        Assert.Equal(12, FlowbitConnectionDefaults.CommandTimeoutSeconds("Host=localhost;Command Timeout=12"));
        Assert.Equal(0, FlowbitConnectionDefaults.CommandTimeoutSeconds("Host=localhost;CommandTimeout=0"));
    }

    private static async Task<string> ShowStatementTimeoutAsync(AppDbContext db) =>
        await db.Database.SqlQueryRaw<string>("SELECT current_setting('statement_timeout') AS \"Value\"").SingleAsync();

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, string read, string workflowKey, string marker)
    {
        var request = read switch
        {
            "inbox" => Post("/api/instances/inbox/search", new { businessKey = marker, page = 1, pageSize = 20 }),
            "task management" => new HttpRequestMessage(HttpMethod.Get,
                $"/api/user-tasks/manage?businessKey={marker}&page=1&pageSize=20"),
            "task distribution" => Post(
                $"/api/task-distribution/workflows/{Uri.EscapeDataString(workflowKey)}/tasks/search",
                new { businessKey = marker, page = 1, pageSize = 20 }),
            "instances" => new HttpRequestMessage(HttpMethod.Get, $"/api/instances?businessKey={marker}&page=1&pageSize=20"),
            _ => Post("/api/node-executions/search", new { businessKey = marker, page = 1, pageSize = 20 })
        };
        if (read == "task distribution")
        {
            request.Headers.Add("X-Client-Id", ClientId);
            request.Headers.Add("X-Client-Secret", ClientSecret);
        }
        else
        {
            ApiTestAuth.Authorize(request, "search-limit", "admin", "Worker");
        }

        return client.SendAsync(request);

        static HttpRequestMessage Post(string path, object body) =>
            new(HttpMethod.Post, path) { Content = JsonContent.Create(body, options: JsonOptions) };
    }

    // A published workflow whose task distribution authenticates the distribution search.
    private async Task<string> CreateDistributedWorkflowAsync()
    {
        var key = $"search-limit-{Guid.NewGuid():N}";
        var model = new WorkflowModel
        {
            Id = key,
            Name = "Search limit",
            InitialEventId = 1,
            TaskAssignmentRoles = ["Worker"],
            TaskDistribution = new TaskDistributionModel { ClientId = ClientId, ClientSecret = ClientSecret },
            FlowNodes =
            [
                new FlowNodeModel { Id = 1, Name = "Start", Type = BpmnFlowNodeTypes.StartEvent },
                new FlowNodeModel { Id = 2, Name = "Review", Type = BpmnFlowNodeTypes.UserTask, Roles = ["Worker"] },
                new FlowNodeModel { Id = 3, Name = "Done", Type = BpmnFlowNodeTypes.EndEvent }
            ],
            SequenceFlows =
            [
                new SequenceFlowModel { Id = 101, SourceRef = 1, TargetRef = 2 },
                new SequenceFlowModel { Id = 201, Name = "Complete", SourceRef = 2, TargetRef = 3 }
            ]
        };
        using var create = new HttpRequestMessage(HttpMethod.Post, "/api/workflows")
        {
            Content = JsonContent.Create(new CreateWorkflowRequest(model, true), options: JsonOptions)
        };
        ApiTestAuth.Authorize(create, "search-limit", "admin");
        using var created = await fixture.Client.SendAsync(create);
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return key;
    }

    private static object? Scalar(LogEvent logEvent, string property) =>
        logEvent.Properties.TryGetValue(property, out var value) && value is ScalarValue scalar ? scalar.Value : null;

    private sealed class CapturingSink : ILogEventSink
    {
        private readonly ConcurrentQueue<LogEvent> events = new();

        public IReadOnlyCollection<LogEvent> Events => events.ToArray();

        public void Emit(LogEvent logEvent) => events.Enqueue(logEvent);
    }
}

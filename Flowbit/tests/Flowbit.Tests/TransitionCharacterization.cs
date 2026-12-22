using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Flowbit.Infrastructure.Data;
using Flowbit.Service.Abstractions;
using Flowbit.Service.Models;
using Flowbit.Service.Services;
using Flowbit.Shared.Dtos;
using Xunit;

namespace Flowbit.Tests;

/// <summary>A caller of the characterization: a user name and the roles its requests carry.</summary>
internal sealed record CharacterizationActor(string Name, params string[] Roles)
{
    public static readonly CharacterizationActor Admin = new("char-admin", "admin");
}

/// <summary>A definition the run imported, with its node and flow ids by external id.</summary>
/// <summary>One Worker job a run processed, and its database work.</summary>
internal sealed record CharacterizedJob(string Kind, string Phase, string NodeType, DatabaseRoundTrips Work);

internal sealed class CharacterizedWorkflow(long id, int version, JsonNode definition)
{
    public long Id { get; } = id;

    public int Version { get; } = version;

    public string Key { get; } = definition["id"]!.GetValue<string>();

    public JsonNode Definition { get; } = definition;

    public int Node(string externalId) =>
        Definition["flowNodes"]!.AsArray()
            .Single(node => node!["externalId"]?.GetValue<string>() == externalId)!["id"]!.GetValue<int>();

    public int Flow(string externalId) =>
        Definition["sequenceFlows"]!.AsArray()
            .Single(flow => flow!["externalId"]?.GetValue<string>() == externalId)!["id"]!.GetValue<int>();
}

/// <summary>
/// One scenario of the transition characterization (PERF-01 phase 5). The scenario runs against a database of its
/// own, cloned from a migrated template with lifecycle capture on and a subscription to every event type, through
/// an API host whose Worker jobs this run leases and processes one at a time. <see cref="VerifyAsync"/> then
/// compares every response and every row the scenario left with the record committed beside the tests.
/// </summary>
/// <remarks>
/// Ids are kept as they are: in a database of its own each table's ids follow the order of its inserts, so they
/// change only when the rows a transition writes, or their order within a table, change. Times become
/// <c>&lt;time&gt;</c>, uuids their order of first appearance, and a definition document a short hash. Set
/// FLOWBIT_RECORD_CHARACTERIZATION=1 to write the records again; that is a change of what transitions write, and
/// its diff is reviewed as one.
/// </remarks>
internal sealed class CharacterizationRun : IAsyncDisposable
{
    public const string RecordVariable = "FLOWBIT_RECORD_CHARACTERIZATION";

    private const string TimerKinds = "'timer', 'timerBoundary', 'timerStart'";

    // Tables of the harness's own setup, and keys and salts that differ on every run.
    private static readonly HashSet<string> ExcludedTables = new(StringComparer.Ordinal)
    {
        "__EFMigrationsHistory",
        "webhook_data_protection_keys",
        "webhook_signing_keys",
        "webhook_subscriptions",
        "webhook_subscription_revisions",
        "webhook_subscription_dispatch_state",
        "webhook_management_audit"
    };

    // Order of rows whose key is a random uuid: the order the commits recorded them in.
    private static readonly Dictionary<string, string> RowOrders = new(StringComparer.Ordinal)
    {
        ["lifecycle_events"] = "t.\"OccurredAt\", t.\"SourceTable\", t.\"SourceId\", t.\"Type\", t.\"Body\""
    };

    private static readonly SemaphoreSlim TemplateGate = new(1, 1);
    private static string? templateName;
    private static Dictionary<string, string>? templateTables;
    private static List<(string Table, string Order)>? tables;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string scenario;
    private readonly string recordsDirectory;
    private readonly string adminConnection;
    private readonly string databaseName;
    private readonly long definitionBase;
    private readonly WebApplicationFactory<Program> factory;
    private readonly HttpClient client;
    private readonly DatabaseRoundTripCounter counter;
    private readonly List<(string Request, string Body)> responses = [];
    private readonly List<CharacterizedJob> jobs = [];

    private CharacterizationRun(
        string scenario,
        string recordsDirectory,
        string adminConnection,
        string databaseName,
        long definitionBase,
        NpgsqlDataSource dataSource,
        WebApplicationFactory<Program> factory,
        CharacterizationServices services,
        DatabaseRoundTripCounter counter)
    {
        this.scenario = scenario;
        this.recordsDirectory = recordsDirectory;
        this.adminConnection = adminConnection;
        this.databaseName = databaseName;
        this.definitionBase = definitionBase;
        DataSource = dataSource;
        this.factory = factory;
        Services = services;
        this.counter = counter;
        client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    public NpgsqlDataSource DataSource { get; }

    /// <summary>The REST calls service tasks made, and the answers they get.</summary>
    public CharacterizationServices Services { get; }

    public IServiceProvider HostServices => factory.Services;

    /// <summary>
    /// Every Worker job the run processed, in order, with the connections it took from the pool and its round
    /// trips. A job runs here as the Worker's dispatcher runs it: one scope and the job processor. The lease round
    /// and the lease guard are the dispatcher's own and are not counted.
    /// </summary>
    public IReadOnlyList<CharacterizedJob> Jobs => jobs;

    /// <summary>
    /// Clones the template into a database of the scenario's own and starts an API host on it. The scenario's
    /// number gives its definitions ids no other database of this process uses, because two engine caches are
    /// keyed by the definition id alone.
    /// </summary>
    public static async Task<CharacterizationRun> StartAsync(
        PostgresApiFixture fixture, string scenario, int number, string recordsDirectory)
    {
        var template = await TemplateAsync(fixture.ConnectionString);
        var admin = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = "postgres", Pooling = false }
            .ConnectionString;
        var databaseName = $"char_{number:D3}_{Guid.NewGuid():N}";
        await ExecuteAdminAsync(admin, $"CREATE DATABASE \"{databaseName}\" TEMPLATE \"{template}\"");

        var connection = FlowbitConnectionDefaults.Apply(
            new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = databaseName }.ConnectionString);
        var dataSource = BuildDataSource(connection);
        var definitionBase = 900_000_000L + number * 1_000L;
        await using (var command = dataSource.CreateCommand(
                         $"ALTER TABLE flowbit.workflow_definitions ALTER COLUMN \"Id\" RESTART WITH {definitionBase}"))
        {
            await command.ExecuteNonQueryAsync();
        }

        var services = new CharacterizationServices();
        var counter = new DatabaseRoundTripCounter();
        var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(collection =>
        {
            collection.AddDbContext<AppDbContext>((_, options) => options.AddInterceptors(counter.Interceptors));
            // The API reads its connection string while it registers services, so the pools are replaced here.
            collection.RemoveAll<NpgsqlDataSource>();
            collection.AddSingleton(_ => BuildDataSource(connection));
            collection.RemoveAll<RetentionDataSource>();
            collection.AddSingleton(_ => new RetentionDataSource(connection));
            collection.RemoveAll<WebhookDataSource>();
            collection.AddSingleton(provider =>
                new WebhookDataSource(connection, provider.GetRequiredService<WebhookOptions>().ConnectionPoolSize));

            var context = collection.Last(item => item.ServiceType == typeof(WorkflowContextOptions))
                .ImplementationInstance as WorkflowContextOptions ?? new WorkflowContextOptions();
            var config = new Dictionary<string, string>(context.Config, StringComparer.OrdinalIgnoreCase)
            {
                ["exampleApiBaseUrl"] = CharacterizationServices.BaseUrl,
                ["exampleApiToken"] = "characterization-token",
                ["exampleMessageClientSecret"] = CharacterizationServices.MessageClientSecret,
                ["exampleDistributorClientId"] = CharacterizationServices.DistributorClientId,
                ["exampleDistributorSecret"] = CharacterizationServices.DistributorSecret
            };
            collection.RemoveAll<WorkflowContextOptions>();
            collection.AddSingleton(new WorkflowContextOptions
            {
                Config = config,
                AllowedClaims = [.. context.AllowedClaims.Append("depId").Distinct(StringComparer.Ordinal)]
            });
            collection.RemoveAll<IServiceTaskInvoker>();
            collection.AddSingleton<IServiceTaskInvoker>(services);
        }));

        return new CharacterizationRun(
            scenario, recordsDirectory, admin, databaseName, definitionBase, dataSource, factory, services, counter);
    }

    // ---------------------------------------------------------------- requests

    /// <summary>Sends a request as the actor, records its status and body, and checks the status.</summary>
    public async Task<JsonNode?> SendAsync(
        CharacterizationActor actor,
        HttpMethod method,
        string path,
        object? body = null,
        HttpStatusCode? expect = null,
        IReadOnlyDictionary<string, string>? headers = null,
        IReadOnlyDictionary<string, string>? claims = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = body is HttpContent content ? content : JsonContent.Create(body, options: Json);
        }
        // Routes that name the JWT scheme read the token; the others read the test principal of the headers.
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token(actor));
        request.Headers.Add("X-Test-User", actor.Name);
        request.Headers.Add("X-Test-Roles", string.Join(',', actor.Roles));
        request.Headers.Add("X-Test-Suppress-Admin", "true");
        foreach (var claim in claims ?? new Dictionary<string, string>())
        {
            request.Headers.Add($"X-Test-Claim-{claim.Key}", claim.Value);
        }
        foreach (var header in headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        responses.Add(($"{method} {path} as {actor.Name} -> {(int)response.StatusCode}", text));
        if (expect is { } expected)
        {
            Assert.True(response.StatusCode == expected,
                $"{scenario}: {method} {path} as {actor.Name} returned {(int)response.StatusCode}, not {(int)expected}: {text}");
        }
        else
        {
            Assert.True(response.IsSuccessStatusCode,
                $"{scenario}: {method} {path} as {actor.Name} returned {(int)response.StatusCode}: {text}");
        }
        try
        {
            return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Token(CharacterizationActor actor)
    {
        var claims = new List<System.Security.Claims.Claim>
        {
            new(System.Security.Claims.ClaimTypes.Name, actor.Name),
            new(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Sub, actor.Name)
        };
        claims.AddRange(actor.Roles.Select(role => new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, role)));
        var credentials = new Microsoft.IdentityModel.Tokens.SigningCredentials(
            new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(Encoding.UTF8.GetBytes(ApiTestAuth.Key)),
            Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256);
        return new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().WriteToken(
            new System.IdentityModel.Tokens.Jwt.JwtSecurityToken(
                ApiTestAuth.Issuer, ApiTestAuth.Audience, claims,
                DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(30), credentials));
    }

    /// <summary>Imports an example of the catalog, or a definition of the test's own, and publishes it.</summary>
    public async Task<CharacterizedWorkflow> ImportAsync(string example, Action<JsonNode>? edit = null) =>
        await ImportDefinitionAsync(JsonNode.Parse(ExampleWorkflowData.Read($"examples/{example}"))!, edit);

    public async Task<CharacterizedWorkflow> ImportDefinitionAsync(JsonNode definition, Action<JsonNode>? edit = null)
    {
        edit?.Invoke(definition);
        var created = await SendAsync(CharacterizationActor.Admin, HttpMethod.Post, "/api/workflows",
            new { definition, publish = true }, HttpStatusCode.Created);
        var id = created!["id"]!.GetValue<long>();
        // Proves the host writes to this scenario's database and not to the collection's.
        Assert.True(id >= definitionBase, $"{scenario}: definition #{id} was not created in the scenario's database.");
        return new CharacterizedWorkflow(id, created["version"]!.GetValue<int>(), created["definition"]!);
    }

    /// <summary>Saves and publishes a new version of an imported workflow.</summary>
    public async Task<CharacterizedWorkflow> NewVersionAsync(CharacterizedWorkflow workflow, Action<JsonNode> edit)
    {
        var definition = workflow.Definition.DeepClone();
        edit(definition);
        var updated = await SendAsync(CharacterizationActor.Admin, HttpMethod.Put, $"/api/workflows/{workflow.Id}",
            new { definition, publish = true });
        return new CharacterizedWorkflow(updated!["id"]!.GetValue<long>(), updated["version"]!.GetValue<int>(), updated["definition"]!);
    }

    /// <summary>Starts an instance through POST /api/instances and returns its id.</summary>
    public async Task<long> StartAsync(
        CharacterizationActor actor,
        CharacterizedWorkflow workflow,
        object? variables = null,
        string? startEvent = null,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        var started = await SendAsync(actor, HttpMethod.Post, "/api/instances", new
        {
            workflowId = workflow.Id,
            startEventId = startEvent is null ? (int?)null : workflow.Node(startEvent),
            variables
        }, HttpStatusCode.Created, headers);
        return started!["id"]!.GetValue<long>();
    }

    /// <summary>The id of the instance's oldest active user task at the node.</summary>
    public async Task<long> TaskAsync(long instanceId, int nodeId) =>
        await ScalarAsync<long>(
            """
            SELECT "Id" FROM flowbit.user_tasks
            WHERE "InstanceId" = @instance AND "NodeId" = @node AND "Status" = 'active'
            ORDER BY "Id" LIMIT 1
            """,
            ("instance", instanceId), ("node", nodeId));

    /// <summary>Takes a flow of the task at the node through the task-addressed route.</summary>
    public Task<JsonNode?> ActAsync(
        CharacterizationActor actor,
        CharacterizedWorkflow workflow,
        long instanceId,
        string node,
        string flow,
        object? variables = null,
        HttpStatusCode? expect = null,
        IReadOnlyDictionary<string, string>? claims = null) =>
        ActAsync(actor, instanceId, workflow.Node(node), workflow.Flow(flow), variables, expect, claims);

    public async Task<JsonNode?> ActAsync(
        CharacterizationActor actor,
        long instanceId,
        int nodeId,
        int flowId,
        object? variables = null,
        HttpStatusCode? expect = null,
        IReadOnlyDictionary<string, string>? claims = null)
    {
        var taskId = await TaskAsync(instanceId, nodeId);
        return await SendAsync(actor, HttpMethod.Post, $"/api/user-tasks/{taskId}/flows/{flowId}",
            new { variables = variables ?? new { } }, expect, claims: claims);
    }

    public Task<JsonNode?> ClaimAsync(CharacterizationActor actor, CharacterizedWorkflow workflow, long instanceId, string node) =>
        ClaimAsync(actor, instanceId, workflow.Node(node));

    public async Task<JsonNode?> ClaimAsync(CharacterizationActor actor, long instanceId, int nodeId) =>
        await SendAsync(actor, HttpMethod.Post, $"/api/user-tasks/{await TaskAsync(instanceId, nodeId)}/claim");

    public async Task<JsonNode?> UnclaimAsync(CharacterizationActor actor, CharacterizedWorkflow workflow, long instanceId, string node) =>
        await SendAsync(actor, HttpMethod.Post,
            $"/api/user-tasks/{await TaskAsync(instanceId, workflow.Node(node))}/unclaim");

    /// <summary>Assigns the task at the node through task management.</summary>
    public Task<JsonNode?> AssignAsync(
        CharacterizationActor manager, CharacterizedWorkflow workflow, long instanceId, string node, string assignee) =>
        AssignAsync(manager, instanceId, workflow.Node(node), assignee);

    public async Task<JsonNode?> AssignAsync(CharacterizationActor manager, long instanceId, int nodeId, string assignee)
    {
        var taskId = await TaskAsync(instanceId, nodeId);
        return await SendAsync(manager, HttpMethod.Post, $"/api/user-tasks/{taskId}/assign",
            new { actorId = assignee, expectedUpdatedAt = await TaskUpdatedAtAsync(taskId), reason = "characterization" });
    }

    public async Task<JsonNode?> UnassignAsync(CharacterizationActor manager, long instanceId, int nodeId)
    {
        var taskId = await TaskAsync(instanceId, nodeId);
        return await SendAsync(manager, HttpMethod.Post, $"/api/user-tasks/{taskId}/unassign",
            new { expectedUpdatedAt = await TaskUpdatedAtAsync(taskId), reason = "characterization" });
    }

    /// <summary>Throws a signal through the API as an administrator, then delivers it.</summary>
    public async Task<JsonNode?> ThrowSignalAsync(object request)
    {
        var broadcast = await SendAsync(CharacterizationActor.Admin, HttpMethod.Post, "/api/signal-broadcasts", request,
            HttpStatusCode.Accepted);
        await DrainAsync();
        return broadcast;
    }

    public async Task<JsonNode?> DetailAsync(long instanceId) =>
        await SendAsync(CharacterizationActor.Admin, HttpMethod.Get, $"/api/instances/{instanceId}");

    private async Task<DateTimeOffset> TaskUpdatedAtAsync(long taskId) =>
        await ScalarAsync<DateTimeOffset>("SELECT \"UpdatedAt\" FROM flowbit.user_tasks WHERE \"Id\" = @id", ("id", taskId));

    // ---------------------------------------------------------------- Worker jobs

    /// <summary>
    /// Leases and processes every runnable job other than a timer, one at a time, until none is left, as a Worker
    /// would. Each job is made due at one fixed time first, so the order of their ids decides which goes first.
    /// Timers stay where they are until <see cref="FireTimerAsync"/> fires one.
    /// </summary>
    public async Task<int> DrainAsync(int maxJobs = 300)
    {
        for (var processed = 0; processed <= maxJobs; processed++)
        {
            var lease = await LeaseAsync(null);
            if (lease is null)
            {
                return processed;
            }
            await ProcessAsync(lease);
        }

        throw new InvalidOperationException($"{scenario}: jobs were still runnable after {maxJobs}.");
    }

    /// <summary>Fires the instance's next timer at the node now, then drains what it led to.</summary>
    public async Task FireTimerAsync(long instanceId, int nodeId)
    {
        await DrainAsync();
        var jobId = await ScalarAsync<long>(
            $"""
             SELECT "Id" FROM flowbit.workflow_jobs
             WHERE "InstanceId" = @instance AND "NodeId" = @node AND "Kind" IN ({TimerKinds})
               AND "Status" IN ('queued', 'retry')
             ORDER BY "Id" LIMIT 1
             """,
            ("instance", instanceId), ("node", nodeId));
        var lease = await LeaseAsync(jobId);
        Assert.True(lease?.Job.Id == jobId, $"{scenario}: timer job #{jobId} was not leased.");
        await ProcessAsync(lease!);
        await DrainAsync();
    }

    /// <summary>Fires a timer start's next occurrence, which has no instance yet.</summary>
    public async Task FireTimerStartAsync(long workflowId)
    {
        await DrainAsync();
        var jobId = await ScalarAsync<long>(
            """
            SELECT "Id" FROM flowbit.workflow_jobs
            WHERE "WorkflowDefinitionId" = @workflow AND "Kind" = 'timerStart' AND "Status" IN ('queued', 'retry')
            ORDER BY "Id" LIMIT 1
            """,
            ("workflow", workflowId));
        var lease = await LeaseAsync(jobId);
        Assert.True(lease?.Job.Id == jobId, $"{scenario}: timer-start job #{jobId} was not leased.");
        await ProcessAsync(lease!);
        await DrainAsync();
    }

    private async Task<WorkflowJobLeaseRecord?> LeaseAsync(long? timerJobId)
    {
        await using (var command = DataSource.CreateCommand(
                         $"""
                          UPDATE flowbit.workflow_jobs SET "DueAt" = '2999-01-01T00:00:00Z'
                          WHERE "Status" IN ('queued', 'retry') AND "Kind" IN ({TimerKinds})
                            AND "Id" IS DISTINCT FROM @target;
                          UPDATE flowbit.workflow_jobs SET "DueAt" = '2000-01-01T00:00:00Z'
                          WHERE "Status" IN ('queued', 'retry')
                            AND ("Kind" NOT IN ({TimerKinds}) OR "Id" IS NOT DISTINCT FROM @target);
                          """))
        {
            command.Parameters.Add(new NpgsqlParameter("target", NpgsqlTypes.NpgsqlDbType.Bigint)
            {
                Value = (object?)timerJobId ?? DBNull.Value
            });
            await command.ExecuteNonQueryAsync();
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var leases = await scope.ServiceProvider.GetRequiredService<IWorkflowJobRepository>().LeaseRunnableAsync(
            new WorkflowJobLeaseRequest(
                "characterization",
                MaxCount: 1,
                MaxActivityCount: 1,
                MaxPerInstance: 4,
                LeaseDuration: TimeSpan.FromMinutes(10)),
            CancellationToken.None);
        return leases.SingleOrDefault();
    }

    private async Task ProcessAsync(WorkflowJobLeaseRecord lease)
    {
        counter.Reset();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IWorkflowJobProcessor>()
                .ProcessAsync(lease, CancellationToken.None);
        }

        var job = new CharacterizedJob(lease.Job.Kind, lease.Job.Phase, lease.Job.NodeType, counter.Read());
        jobs.Add(job);
        // FLOWBIT_JOB_PROFILE names a file that collects every job of a run of the scenarios, to survey what each
        // kind of job costs: scenario, kind, phase, node type, connections, commands, savepoints, commits, rollbacks.
        if (Environment.GetEnvironmentVariable("FLOWBIT_JOB_PROFILE") is { Length: > 0 } profile)
        {
            var work = job.Work;
            await File.AppendAllTextAsync(
                profile,
                $"{scenario}|{job.Kind}|{job.Phase}|{job.NodeType}|{work.Connections}|{work.Commands}|{work.Savepoints}|{work.Commits}|{work.Rollbacks}\n");
        }
    }

    // ---------------------------------------------------------------- checks

    public async Task<T> ScalarAsync<T>(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var command = DataSource.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        var result = await command.ExecuteScalarAsync();
        Assert.True(result is not null and not DBNull, $"{scenario}: no value for: {sql}");
        if (typeof(T) == typeof(DateTimeOffset) && result is DateTime time)
        {
            return (T)(object)new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc));
        }
        return (T)Convert.ChangeType(result, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), CultureInfo.InvariantCulture);
    }

    public Task<long> CountAsync(string sql, params (string Name, object? Value)[] parameters) =>
        ScalarAsync<long>($"SELECT count(*) FROM ({sql}) AS counted", parameters);

    public Task<string> InstanceStatusAsync(long instanceId) =>
        ScalarAsync<string>("SELECT \"Status\" FROM flowbit.workflow_instances WHERE \"Id\" = @id", ("id", instanceId));

    /// <summary>Asserts that the instance's history has a row with the note, which shows the scenario reached it.</summary>
    public async Task ExpectHistoryAsync(long instanceId, string note)
    {
        var count = await CountAsync(
            "SELECT 1 FROM flowbit.instance_history WHERE \"InstanceId\" = @id AND \"Note\" = @note",
            ("id", instanceId), ("note", note));
        Assert.True(count > 0, $"{scenario}: instance #{instanceId} has no '{note}' history.");
    }

    /// <summary>Asserts that the instance visited the node and the visit ended with the reason.</summary>
    public async Task ExpectVisitAsync(long instanceId, int nodeId, string? completionReason = null)
    {
        var count = await CountAsync(
            """
            SELECT 1 FROM flowbit.node_executions
            WHERE "InstanceId" = @id AND "NodeId" = @node AND (@reason::text IS NULL OR "CompletionReason" = @reason)
            """,
            ("id", instanceId), ("node", nodeId), ("reason", completionReason));
        Assert.True(count > 0,
            $"{scenario}: instance #{instanceId} has no visit of node #{nodeId}{(completionReason is null ? "" : " ending with " + completionReason)}.");
    }

    public async Task ExpectStatusAsync(long instanceId, string status) =>
        Assert.Equal(status, await InstanceStatusAsync(instanceId));

    // ---------------------------------------------------------------- the record

    /// <summary>
    /// Holds every job the run processed to the connections its kind takes from the pool, as counted in PERF-01
    /// phase 5 step 5. A job whose work is one transaction takes one. A script or REST job stages, runs, and
    /// finalizes in separate transactions with reads between them: up to four. A call's two messages take two,
    /// and a multi-instance script item three. A signal delivery job with one recipient takes nine to eleven:
    /// two for each page read, the empty page after the last included, about two for a delivery, one for each
    /// recount, and one to complete. A held connection for a job was measured and not adopted: it took these to
    /// one or two but gave no more jobs a second. A change that needs more raises a budget here.
    /// </summary>
    public void AssertJobConnections()
    {
        static int Budget(CharacterizedJob job) => job.Kind switch
        {
            WorkflowJobKinds.SignalBroadcastDeliver => 11,
            WorkflowJobKinds.AsyncBefore => 4,
            WorkflowJobKinds.MultiInstanceItem => 3,
            WorkflowJobKinds.CallStart or WorkflowJobKinds.CallResume => 2,
            _ => 1
        };

        var over = jobs
            .Where(job => job.Work.Connections > Budget(job))
            .Select(job => $"{job.Kind} at a {job.NodeType}: {job.Work}; budget {Budget(job)} connections")
            .ToList();
        Assert.True(over.Count == 0, $"{scenario}: jobs over their connection budget:\n" + string.Join('\n', over));
    }

    /// <summary>Compares the responses and the database with the scenario's record, or writes the record.</summary>
    public async Task VerifyAsync()
    {
        AssertJobConnections();
        var actual = await RenderAsync();
        var path = Path.Combine(recordsDirectory, scenario + ".txt");
        if (Environment.GetEnvironmentVariable(RecordVariable) == "1")
        {
            Directory.CreateDirectory(recordsDirectory);
            await File.WriteAllTextAsync(path, actual, new UTF8Encoding(false));
            return;
        }

        Assert.True(File.Exists(path),
            $"{scenario}: no record at {path}. Run with {RecordVariable}=1 at the commit whose writes are the reference.");
        var expected = (await File.ReadAllTextAsync(path)).Replace("\r\n", "\n");
        if (expected == actual)
        {
            return;
        }

        var actualPath = Path.Combine(AppContext.BaseDirectory, "characterization-actual", scenario + ".txt");
        Directory.CreateDirectory(Path.GetDirectoryName(actualPath)!);
        await File.WriteAllTextAsync(actualPath, actual, new UTF8Encoding(false));
        var expectedLines = expected.Split('\n');
        var actualLines = actual.Split('\n');
        var line = 0;
        while (line < expectedLines.Length && line < actualLines.Length && expectedLines[line] == actualLines[line])
        {
            line++;
        }
        Assert.Fail(
            $"{scenario}: what the scenario wrote differs from its record from line {line + 1}.\n" +
            $"Record: {Excerpt(expectedLines, line)}\nNow:    {Excerpt(actualLines, line)}\n" +
            $"Record file: {path}\nThis run: {actualPath}");
    }

    private static string Excerpt(string[] lines, int line) =>
        line < lines.Length ? (lines[line].Length > 600 ? lines[line][..600] + "..." : lines[line]) : "(end of file)";

    private async Task<string> RenderAsync()
    {
        var normalizer = new CharacterizationNormalizer();
        var output = new StringBuilder();
        output.Append("# ").Append(scenario).Append('\n');
        output.Append("## responses\n");
        foreach (var (request, body) in responses)
        {
            output.Append(request).Append('\n');
            output.Append(normalizer.Text(body)).Append('\n');
        }

        foreach (var (table, json) in await DumpAsync(DataSource))
        {
            if (templateTables!.TryGetValue(table, out var original) && original == json)
            {
                continue;
            }
            output.Append("## ").Append(table).Append('\n');
            foreach (var row in JsonNode.Parse(json)!.AsArray())
            {
                output.Append(normalizer.Node(row)?.ToJsonString(CharacterizationNormalizer.Output) ?? "null").Append('\n');
            }
        }
        return output.ToString();
    }

    private static async Task<List<(string Table, string Json)>> DumpAsync(NpgsqlDataSource dataSource)
    {
        tables ??= await ReadTablesAsync(dataSource);
        var result = new List<(string, string)>();
        foreach (var (table, order) in tables)
        {
            await using var command = dataSource.CreateCommand(
                $"SELECT coalesce(json_agg(row_to_json(t) ORDER BY {order}), '[]'::json)::text FROM flowbit.\"{table}\" t");
            result.Add((table, (string)(await command.ExecuteScalarAsync())!));
        }
        return result;
    }

    private static async Task<List<(string Table, string Order)>> ReadTablesAsync(NpgsqlDataSource dataSource)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT c.relname,
                   (SELECT string_agg('t.' || quote_ident(a.attname), ', ' ORDER BY array_position(i.indkey, a.attnum))
                    FROM pg_index i JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = ANY(i.indkey)
                    WHERE i.indrelid = c.oid AND i.indisprimary)
            FROM pg_class c
            WHERE c.relnamespace = 'flowbit'::regnamespace AND c.relkind = 'r'
            ORDER BY c.relname COLLATE "C"
            """);
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<(string, string)>();
        while (await reader.ReadAsync())
        {
            var table = reader.GetString(0);
            if (ExcludedTables.Contains(table))
            {
                continue;
            }
            var order = RowOrders.GetValueOrDefault(table)
                        ?? (reader.IsDBNull(1) ? throw new InvalidOperationException($"Table {table} has no primary key.") : reader.GetString(1));
            result.Add((table, order));
        }
        return result;
    }

    // ---------------------------------------------------------------- the template

    private static async Task<string> TemplateAsync(string serverConnection)
    {
        await TemplateGate.WaitAsync();
        try
        {
            if (templateName is not null)
            {
                return templateName;
            }

            var admin = new NpgsqlConnectionStringBuilder(serverConnection) { Database = "postgres", Pooling = false }
                .ConnectionString;
            var name = $"char_template_{Guid.NewGuid():N}";
            await ExecuteAdminAsync(admin, $"CREATE DATABASE \"{name}\"");
            var connection = new NpgsqlConnectionStringBuilder(serverConnection) { Database = name }.ConnectionString;
            await using (var dataSource = BuildDataSource(connection))
            {
                await using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                                 .UseNpgsql(dataSource, FlowbitDatabase.ConfigureProvider).Options))
                {
                    await db.Database.MigrateAsync();
                }
                await WebhookTestDatabase.CreateSubscriptionAsync(
                    dataSource, LifecycleEventTypes.Subscribable, null, name: "characterization");
                await WebhookTestDatabase.SetCaptureAsync(dataSource, true);
                templateTables = (await DumpAsync(dataSource)).ToDictionary(item => item.Table, item => item.Json, StringComparer.Ordinal);
            }

            // A template must have no session open while it is copied.
            NpgsqlConnection.ClearAllPools();
            templateName = name;
            return name;
        }
        finally
        {
            TemplateGate.Release();
        }
    }

    private static NpgsqlDataSource BuildDataSource(string connection)
    {
        var builder = new NpgsqlDataSourceBuilder(connection);
        builder.EnableDynamicJson();
        return builder.Build();
    }

    private static async Task ExecuteAdminAsync(string adminConnection, string sql)
    {
        await using var connection = new NpgsqlConnection(adminConnection);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        await factory.DisposeAsync();
        await DataSource.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await ExecuteAdminAsync(adminConnection, $"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)");
    }
}

/// <summary>
/// Turns a response or a row into text that is the same on every run of the same writes: times become
/// <c>&lt;time&gt;</c>, uuids their order of first appearance, bytes that are not JSON their length, a trace id
/// <c>&lt;trace&gt;</c>, a snapshot's <c>sys.today</c> <c>&lt;date&gt;</c>, a byte count of stored JSON <c>&lt;size&gt;</c>, and a whole
/// definition document a short hash of it.
/// </summary>
internal sealed partial class CharacterizationNormalizer
{
    // Keeps <time> and quotes readable in the record.
    public static readonly JsonSerializerOptions Output = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly Dictionary<string, int> uuids = new(StringComparer.OrdinalIgnoreCase);

    public string Text(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "(empty)";
        }
        try
        {
            return Node(JsonNode.Parse(body))?.ToJsonString(Output) ?? "null";
        }
        catch (JsonException)
        {
            return String(body).ToJsonString(Output);
        }
    }

    public JsonNode? Node(JsonNode? node) => node switch
    {
        null => null,
        JsonObject definition when definition.ContainsKey("flowNodes") && definition.ContainsKey("sequenceFlows") =>
            JsonValue.Create($"<definition:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(definition.ToJsonString())))[..12]}>"),
        JsonObject value => new JsonObject(value.Select(pair => KeyValuePair.Create(pair.Key, Property(pair.Key, pair.Value)))),
        JsonArray array => new JsonArray(array.Select(Node).ToArray()),
        JsonValue value when value.TryGetValue<string>(out var text) => String(text),
        _ => node.DeepClone()
    };

    private JsonNode? Property(string key, JsonNode? value) => key switch
    {
        // A job's snapshot of the context holds the day it ran; dates of the examples' data stay as they are.
        "sys.today" when value is JsonValue => JsonValue.Create("<date>"),
        // Byte counts of stored JSON that holds times, whose printed length follows the clock's fraction of a
        // second. The JSON they count is in the record itself.
        "SizeBytes" or "ResultBytes" when value is JsonValue => JsonValue.Create("<size>"),
        _ => Node(value)
    };

    private JsonNode String(string text)
    {
        if (UuidPattern().IsMatch(text))
        {
            return JsonValue.Create(Uuid(text));
        }
        if (text.StartsWith("\\x", StringComparison.Ordinal) && HexPattern().IsMatch(text))
        {
            var bytes = Convert.FromHexString(text[2..]);
            try
            {
                return Node(JsonNode.Parse(Encoding.UTF8.GetString(bytes))) ?? JsonValue.Create("<bytes:null>");
            }
            catch (JsonException)
            {
                return JsonValue.Create($"<bytes:{bytes.Length}>");
            }
        }
        if (TimePattern().IsMatch(text))
        {
            return JsonValue.Create("<time>");
        }
        if (TracePattern().IsMatch(text))
        {
            return JsonValue.Create("<trace>");
        }
        var inner = EmbeddedUuidPattern().Replace(text, match => Uuid(match.Value));
        inner = EmbeddedTimePattern().Replace(inner, "<time>");
        return JsonValue.Create(inner);
    }

    private string Uuid(string text)
    {
        if (!uuids.TryGetValue(text, out var number))
        {
            number = uuids.Count + 1;
            uuids[text] = number;
        }
        return $"<uuid:{number}>";
    }

    [GeneratedRegex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")]
    private static partial Regex UuidPattern();

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex EmbeddedUuidPattern();

    [GeneratedRegex("^\\\\x([0-9a-fA-F]{2})*$")]
    private static partial Regex HexPattern();

    [GeneratedRegex("^\\d{4}-\\d{2}-\\d{2}[T ]\\d{2}:\\d{2}(:\\d{2}(\\.\\d+)?)?(Z|[+-]\\d{2}(:?\\d{2})?)?$")]
    private static partial Regex TimePattern();

    [GeneratedRegex("\\d{4}-\\d{2}-\\d{2}[T ]\\d{2}:\\d{2}:\\d{2}(\\.\\d+)?(Z|[+-]\\d{2}:\\d{2})?")]
    private static partial Regex EmbeddedTimePattern();

    [GeneratedRegex("^00-[0-9a-f]{32}-[0-9a-f]{16}-0[0-9a-f]$")]
    private static partial Regex TracePattern();
}

/// <summary>
/// The REST services of the catalog's examples, answered in memory with fixed bodies, so a service task's mapped
/// values are the same on every run. A path the examples do not call gets 404.
/// </summary>
internal sealed class CharacterizationServices : IServiceTaskInvoker
{
    public const string BaseUrl = "https://services.characterization.test";
    public const string MessageClientSecret = "characterization-message-secret";
    public const string DistributorClientId = "characterization-distributor";
    public const string DistributorSecret = "characterization-distributor-secret";

    private readonly Dictionary<string, int> calls = new(StringComparer.Ordinal);
    private readonly object gate = new();

    /// <summary>
    /// Answers for a path that override the built-in ones: a status and a body. Status 0 is no response at all,
    /// as after a timeout.
    /// </summary>
    public Dictionary<string, (int Status, string? Body)> Overrides { get; } = new(StringComparer.Ordinal);

    public List<string> Requests { get; } = [];

    /// <summary>Runs at the start of every call, while the caller waits for its answer.</summary>
    public Func<Task>? DuringCall { get; set; }

    public async Task<ServiceTaskResult> InvokeAsync(ServiceTaskRequest request, CancellationToken cancellationToken)
    {
        if (DuringCall is { } duringCall)
        {
            await duringCall();
        }

        return await AnswerAsync(request);
    }

    private Task<ServiceTaskResult> AnswerAsync(ServiceTaskRequest request)
    {
        var path = new Uri(request.Url).AbsolutePath;
        int call;
        lock (gate)
        {
            call = calls[path] = calls.GetValueOrDefault(path) + 1;
            Requests.Add($"{request.Method} {path}");
        }

        if (Overrides.TryGetValue(path, out var answer))
        {
            return Task.FromResult(answer.Status == 0
                ? new ServiceTaskResult(false, 0, null, "Request timed out after 5s.")
                : new ServiceTaskResult(true, answer.Status, answer.Body, null));
        }

        // Durable-jobs example 02: a fail-once scenario fails its first call; its retry succeeds.
        if (path == "/retry")
        {
            return Task.FromResult(request.Body?.Contains("fail-once", StringComparison.Ordinal) == true && call == 1
                ? new ServiceTaskResult(true, 503, """{"ok":false}""", null)
                : new ServiceTaskResult(true, 200, """{"ok":true}""", null));
        }

        // Durable-jobs example 04 names the status it wants in the path.
        if (path.StartsWith("/stock/", StringComparison.Ordinal)
            && int.TryParse(path["/stock/".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var status))
        {
            return Task.FromResult(new ServiceTaskResult(true, status, status < 300 ? "{}" : null, null));
        }

        var body = path switch
        {
            _ when path.StartsWith("/orders/", StringComparison.Ordinal) && !path.Contains("/reservations", StringComparison.Ordinal)
                                                                        && !path.EndsWith("/submit", StringComparison.Ordinal) =>
                """{"data":{"order":{"id":"ORD-CHAR-1"},"accepted":true,"total":42,"labels":["characterization"],"shipDate":"2027-01-15","receivedAt":"2027-01-12T10:00:00Z"},"meta":{"traceId":"trace-char","warnings":[]}}""",
            _ when path.StartsWith("/stock/", StringComparison.Ordinal) => "{}",
            _ => null
        };
        return Task.FromResult(body is null
            ? new ServiceTaskResult(true, 404, null, "No characterization answer for this path.")
            : new ServiceTaskResult(true, 200, body, null));
    }

    public int Calls(string path)
    {
        lock (gate)
        {
            return calls.GetValueOrDefault(path);
        }
    }
}

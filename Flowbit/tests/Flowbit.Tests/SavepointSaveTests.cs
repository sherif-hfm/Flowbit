using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Flowbit.Infrastructure.Data;
using Flowbit.Infrastructure.Entities;
using Flowbit.Infrastructure.Repositories;
using Flowbit.Service.Models;
using Flowbit.Shared.Models;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Flowbit.Tests;

/// <summary>
/// PERF-01 phase 5 turned EF's automatic savepoints off. A save inside a transaction sends its
/// batches and nothing else, so a failed save fails its transaction, and only the three saves that
/// read the existing row after a duplicate ask for a savepoint.
/// </summary>
[Collection(PostgresApiCollection.Name)]
public sealed class SavepointSaveTests(PostgresApiFixture fixture)
{
    [Fact]
    public async Task DuplicateSavesReturnTheExistingRowAndKeepTheirTransaction()
    {
        var workflowKey = $"savepoint-duplicates-{Guid.NewGuid():N}";
        var (definition, instance, token) = await CreateTokenAsync(workflowKey);
        var counter = new DatabaseRoundTripCounter();
        await using (var db = CountingContext(counter))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var timers = new TimerSubscriptionRepository(db);
            var conditionals = new ConditionalBoundarySubscriptionRepository(db);
            var jobs = new WorkflowJobRepository(db, fixture.DataSource);
            var timerCreate = TimerCreate(definition, instance, token);
            var conditionalCreate = ConditionalCreate(definition, instance, token);

            var timer = await timers.CreateAsync(timerCreate, default);
            var conditional = Assert.Single(await conditionals.CreateManyAsync([conditionalCreate], default));
            var dueAt = DateTimeOffset.UtcNow.AddHours(1);
            var timerJobCreate = JobCreate(definition, instance, token) with
            {
                Kind = WorkflowJobKinds.TimerBoundary,
                TimerSubscriptionId = timer.Id,
                ScheduledOccurrenceAt = dueAt
            };
            var conditionalJobCreate = JobCreate(definition, instance, token) with
            {
                Kind = WorkflowJobKinds.ConditionalWake,
                ConditionalBoundarySubscriptionId = conditional.Id,
                ConditionalBoundaryOccurrence = 1
            };
            var timerJob = await jobs.EnqueueAsync(timerJobCreate, default);
            var conditionalJob = await jobs.EnqueueAsync(conditionalJobCreate, default);
            Assert.Equal(4, counter.Read().Savepoints);

            // Each duplicate fails inside its savepoint and reads the row the first insert wrote.
            Assert.Equal(timer.Id, (await timers.CreateAsync(timerCreate, default)).Id);
            Assert.Equal(
                conditional.Id,
                Assert.Single(await conditionals.CreateManyAsync([conditionalCreate], default)).Id);
            Assert.Equal(timerJob.Id, (await jobs.EnqueueAsync(timerJobCreate, default)).Id);
            Assert.Equal(conditionalJob.Id, (await jobs.EnqueueAsync(conditionalJobCreate, default)).Id);
            Assert.Equal(8, counter.Read().Savepoints);

            // A job without an occurrence has no key to collide on and saves without a savepoint.
            await jobs.EnqueueAsync(JobCreate(definition, instance, token), default);
            Assert.Equal(8, counter.Read().Savepoints);

            await transaction.CommitAsync();
        }

        await using var verify = fixture.CreateDbContext();
        Assert.Equal(1, await verify.TimerSubscriptions.CountAsync(row => row.InstanceId == instance));
        Assert.Equal(1, await verify.ConditionalBoundarySubscriptions.CountAsync(row => row.InstanceId == instance));
        Assert.Equal(3, await verify.WorkflowJobs.CountAsync(row => row.InstanceId == instance));
    }

    [Fact]
    public async Task AnOrdinarySaveThatFailsFailsItsTransaction()
    {
        var workflowKey = $"savepoint-ordinary-{Guid.NewGuid():N}";
        var (definition, instance, token) = await CreateTokenAsync(workflowKey);
        var counter = new DatabaseRoundTripCounter();
        await using var db = CountingContext(counter);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await new TimerSubscriptionRepository(db).CreateAsync(TimerCreate(definition, instance, token), default);
        var create = TimerCreate(definition, instance, token);
        db.TimerSubscriptions.Add(new TimerSubscriptionEntity
        {
            InstanceId = create.InstanceId,
            WorkflowDefinitionId = create.WorkflowDefinitionId,
            WorkflowKey = create.WorkflowKey,
            TokenId = create.TokenId,
            ActivationId = create.ActivationId,
            TimerNodeId = create.TimerNodeId,
            TimerNodeName = create.TimerNodeName,
            AttachedToNodeId = create.AttachedToNodeId,
            ScheduleKind = create.ScheduleKind,
            ScheduleExpression = create.ScheduleExpression,
            CancelActivity = create.CancelActivity,
            Status = TimerSubscriptionStatuses.Active,
            NextDueAt = create.NextDueAt,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        var savepointsBefore = counter.Read().Savepoints;

        var duplicate = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(
            PostgresErrorCodes.UniqueViolation,
            Assert.IsType<PostgresException>(duplicate.InnerException).SqlState);
        Assert.Equal(savepointsBefore, counter.Read().Savepoints);

        // Without a savepoint PostgreSQL has marked the transaction failed at that statement.
        var next = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlRawAsync("SELECT 1"));
        Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, next.SqlState);
    }

    [Fact]
    public async Task ATaskActionUpdatesItsRowsUnderItsOwnTransactionId()
    {
        var rows = await TakeFirstActionAsync(fixture.Factory, savepoints: false);

        // One transaction wrote the last version of the task, the token, and the instance, and
        // none of them carries a lock from another transaction id.
        Assert.Single(rows.Select(row => row.Xmin).Distinct());
        Assert.All(rows, row => Assert.True(row.Xmax is "0" || row.Xmax == row.Xmin, row.ToString()));
    }

    [Fact]
    public async Task ATaskActionWithSavepointsLeavesSubtransactionVersions()
    {
        // The control for the test above: with EF's savepoints back on, each save writes under a
        // subtransaction id while the outer transaction holds the row lock, so the check can fail.
        var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddDbContext<AppDbContext>((_, options) => options.AddInterceptors(new SavepointsOn()))));
        var rows = await TakeFirstActionAsync(factory, savepoints: true);

        Assert.Contains(rows, row => row.Xmax != "0" && row.Xmax != row.Xmin);
    }

    private async Task<IReadOnlyList<RowVersion>> TakeFirstActionAsync(
        WebApplicationFactory<Program> factory,
        bool savepoints)
    {
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User", "savepoint-admin");
        client.DefaultRequestHeaders.Add("X-Test-Roles", "admin");

        // The two-step approval without its timer boundary, so no save of the action asks for a
        // savepoint of its own.
        var definition = JsonNode.Parse(ExampleWorkflowData.Read("examples/basics/02-two-step-approval.json"))!;
        definition["id"] = $"savepoint-action-{(savepoints ? "on" : "off")}-{Guid.NewGuid():N}";
        Remove(definition["flowNodes"]!.AsArray(), node => node["type"]!.GetValue<string>() == "timerBoundaryEvent");
        Remove(definition["sequenceFlows"]!.AsArray(), flow => flow["sourceRef"]!.GetValue<int>() == 5);

        var created = await PostAsync(client, "/api/workflows", new { definition, publish = true }, HttpStatusCode.Created);
        var started = await PostAsync(
            client,
            "/api/instances",
            new { workflowId = created["id"]!.GetValue<long>() },
            null);
        var instanceId = started["id"]!.GetValue<long>();
        await PostAsync(client, $"/api/instances/{instanceId}/flows/102", new { variables = new { } }, null);

        await using var db = fixture.CreateDbContext();
        var versions = await db.Database.SqlQuery<RowVersion>(
                $"""
                SELECT 'task' AS "Row", "xmin"::text AS "Xmin", "xmax"::text AS "Xmax"
                FROM flowbit.user_tasks WHERE "InstanceId" = {instanceId} AND "NodeId" = 2
                UNION ALL
                SELECT 'token', "xmin"::text, "xmax"::text
                FROM flowbit.execution_tokens WHERE "InstanceId" = {instanceId}
                UNION ALL
                SELECT 'instance', "xmin"::text, "xmax"::text
                FROM flowbit.workflow_instances WHERE "Id" = {instanceId}
                """)
            .ToListAsync();
        Assert.Equal(["task", "token", "instance"], versions.Select(row => row.Row));
        return versions;
    }

    private static async Task<JsonNode> PostAsync(
        HttpClient client,
        string path,
        object body,
        HttpStatusCode? expected)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        var text = await response.Content.ReadAsStringAsync();
        if (expected is { } status)
        {
            Assert.True(response.StatusCode == status, $"{path}: {(int)response.StatusCode} {text}");
        }
        else
        {
            Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode} {text}");
        }
        return JsonNode.Parse(text)!;
    }

    private static void Remove(JsonArray array, Func<JsonNode, bool> match)
    {
        foreach (var item in array.Where(item => match(item!)).ToArray())
        {
            array.Remove(item);
        }
    }

    private async Task<(WorkflowDefinitionEntity Definition, long Instance, ExecutionTokenEntity Token)> CreateTokenAsync(
        string workflowKey)
    {
        var now = DateTimeOffset.UtcNow;
        await using var setup = fixture.CreateDbContext();
        var definition = new WorkflowDefinitionEntity
        {
            Name = workflowKey,
            WorkflowKey = workflowKey,
            Version = 1,
            IsPublished = true,
            Definition = new WorkflowModel { Id = workflowKey, Name = workflowKey },
            CreatedAt = now
        };
        setup.WorkflowDefinitions.Add(definition);
        await setup.SaveChangesAsync();
        var instance = new WorkflowInstanceEntity
        {
            WorkflowDefinitionId = definition.Id,
            WorkflowKey = workflowKey,
            Status = "running",
            CreatedAt = now,
            UpdatedAt = now
        };
        setup.WorkflowInstances.Add(instance);
        await setup.SaveChangesAsync();
        var token = new ExecutionTokenEntity
        {
            InstanceId = instance.Id,
            NodeId = 1,
            NodeName = "Review",
            NodeType = BpmnFlowNodeTypes.UserTask,
            Status = ExecutionTokenStatuses.Active,
            CreatedAt = now,
            UpdatedAt = now
        };
        setup.ExecutionTokens.Add(token);
        await setup.SaveChangesAsync();
        return (definition, instance.Id, token);
    }

    private static TimerSubscriptionCreateRecord TimerCreate(
        WorkflowDefinitionEntity definition,
        long instanceId,
        ExecutionTokenEntity token) =>
        new()
        {
            InstanceId = instanceId,
            WorkflowDefinitionId = definition.Id,
            WorkflowKey = definition.WorkflowKey,
            TokenId = token.Id,
            ActivationId = token.ActivationId,
            TimerNodeId = 10,
            TimerNodeName = "Timeout",
            AttachedToNodeId = 1,
            ScheduleKind = TimerScheduleKinds.Duration,
            ScheduleExpression = "PT1H",
            CancelActivity = true,
            NextDueAt = DateTimeOffset.UtcNow.AddHours(1)
        };

    private static ConditionalBoundarySubscriptionCreateRecord ConditionalCreate(
        WorkflowDefinitionEntity definition,
        long instanceId,
        ExecutionTokenEntity token) =>
        new()
        {
            InstanceId = instanceId,
            WorkflowDefinitionId = definition.Id,
            WorkflowKey = definition.WorkflowKey,
            HostTokenId = token.Id,
            HostActivationId = token.ActivationId,
            BoundaryNodeId = 11,
            BoundaryNodeName = "Changed",
            AttachedToNodeId = 1,
            OutgoingFlowId = 1101,
            Condition = "approved == true",
            DeliveryMode = ConditionalEventDeliveryModes.DurableAsync,
            CancelActivity = true
        };

    private static WorkflowJobCreateRecord JobCreate(
        WorkflowDefinitionEntity definition,
        long instanceId,
        ExecutionTokenEntity token) =>
        new()
        {
            InstanceId = instanceId,
            WorkflowDefinitionId = definition.Id,
            WorkflowKey = definition.WorkflowKey,
            TokenId = token.Id,
            ActivationId = token.ActivationId,
            NodeId = 1,
            NodeName = "Review",
            NodeType = BpmnFlowNodeTypes.UserTask,
            Kind = WorkflowJobKinds.AsyncBefore,
            QueueClass = WorkflowJobClasses.Control,
            Phase = "before",
            DueAt = DateTimeOffset.UtcNow.AddHours(1)
        };

    private AppDbContext CountingContext(DatabaseRoundTripCounter counter) =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(fixture.DataSource, FlowbitDatabase.ConfigureProvider)
            .AddInterceptors(counter.Interceptors)
            .Options);

    private sealed record RowVersion(string Row, string Xmin, string Xmax);

    private sealed class SavepointsOn : SaveChangesInterceptor
    {
        public override InterceptionResult<int> SavingChanges(
            DbContextEventData eventData,
            InterceptionResult<int> result)
        {
            eventData.Context!.Database.AutoSavepointsEnabled = true;
            return result;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            eventData.Context!.Database.AutoSavepointsEnabled = true;
            return ValueTask.FromResult(result);
        }
    }
}

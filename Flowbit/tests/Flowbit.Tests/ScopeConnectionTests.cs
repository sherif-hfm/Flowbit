using System.Collections.Concurrent;
using System.Data;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Flowbit.Infrastructure.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Flowbit.Tests;

/// <summary>
/// PERF-01 phase 5 step 4: an API request holds its scope's database connection while its handler
/// runs, so it takes one connection from the pool, and gives it back before its response starts.
/// </summary>
[Collection(PostgresApiCollection.Name)]
public sealed class ScopeConnectionTests(PostgresApiFixture fixture)
{
    [Fact]
    public async Task ARequestTakesOneConnectionAndReturnsItBeforeItsResponseStarts()
    {
        var counter = new DatabaseRoundTripCounter();
        var observed = new ConcurrentQueue<ConnectionState>();
        var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddDbContext<AppDbContext>((_, options) => options.AddInterceptors(counter.Interceptors));
            services.AddSingleton<IStartupFilter>(new ResponseStartProbe(observed));
        }));
        using var client = Client(factory);
        var workflowId = await PublishAsync(client);
        Assert.Equal(ConnectionState.Closed, Assert.Single(Drain(observed)));

        // A write that answers 201 with a body.
        counter.Reset();
        var started = await SendAsync(client, HttpMethod.Post, "/api/instances", new { workflowId }, HttpStatusCode.Created);
        var instanceId = started["id"]!.GetValue<long>();
        Assert.Equal(1, counter.Read().Connections);
        Assert.Equal(ConnectionState.Closed, Assert.Single(Drain(observed)));

        // A read made of several statements in one snapshot.
        counter.Reset();
        await SendAsync(client, HttpMethod.Get, $"/api/instances/{instanceId}", null, HttpStatusCode.OK);
        Assert.Equal(1, counter.Read().Connections);
        Assert.Equal(ConnectionState.Closed, Assert.Single(Drain(observed)));

        // A handler that throws after it used the database: the error middleware writes the
        // response after the filter has given the connection back.
        counter.Reset();
        await SendAsync(client, HttpMethod.Post, $"/api/instances/{instanceId}/flows/999999", new { }, HttpStatusCode.BadRequest);
        Assert.Equal(1, counter.Read().Connections);
        Assert.Equal(ConnectionState.Closed, Assert.Single(Drain(observed)));
    }

    [Fact]
    public async Task EightRequestsAtOnceCompleteWithAPoolOfTwo()
    {
        // A request that took a second connection while it held its first could wait for a
        // connection that another such request holds; with two connections and eight requests,
        // two of them would wait on each other until the pool's timeout.
        var connection = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            MaxPoolSize = 2,
            Timeout = 5
        }.ConnectionString;
        var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<NpgsqlDataSource>();
            services.AddSingleton(_ =>
            {
                var dataSource = new NpgsqlDataSourceBuilder(connection);
                dataSource.EnableDynamicJson();
                return dataSource.Build();
            });
        }));
        using var client = Client(factory);
        var workflowId = await PublishAsync(client);
        var waiting = new List<long>();
        for (var index = 0; index < 4; index++)
        {
            var started = await SendAsync(client, HttpMethod.Post, "/api/instances", new { workflowId }, HttpStatusCode.Created);
            waiting.Add(started["id"]!.GetValue<long>());
        }

        var requests = new Func<Task>[]
        {
            () => SendAsync(client, HttpMethod.Post, "/api/instances", new { workflowId }, HttpStatusCode.Created),
            () => SendAsync(client, HttpMethod.Post, "/api/instances", new { workflowId }, HttpStatusCode.Created),
            () => SendAsync(client, HttpMethod.Post, $"/api/instances/{waiting[0]}/flows/102", new { variables = new { } }, HttpStatusCode.OK),
            () => SendAsync(client, HttpMethod.Post, $"/api/instances/{waiting[1]}/flows/102", new { variables = new { } }, HttpStatusCode.OK),
            () => SendAsync(client, HttpMethod.Get, $"/api/instances/{waiting[2]}", null, HttpStatusCode.OK),
            () => SendAsync(client, HttpMethod.Post, "/api/instances/inbox/search", new { pageSize = 20 }, HttpStatusCode.OK),
            // The statistics read used a connection of its own beside the request's: two of them
            // holding both connections would each wait for a third.
            () => SendAsync(client, HttpMethod.Get, "/api/jobs/statistics", null, HttpStatusCode.OK),
            () => SendAsync(client, HttpMethod.Get, "/api/jobs/statistics", null, HttpStatusCode.OK),
            () => SendAsync(client, HttpMethod.Get, "/api/jobs/statistics", null, HttpStatusCode.OK)
        };
        var all = Task.WhenAll(requests.Select(request => Task.Run(request)));
        Assert.Same(all, await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(60))));
        await all;
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User", "scope-connection-admin");
        client.DefaultRequestHeaders.Add("X-Test-Roles", "admin");
        return client;
    }

    // The two-step approval without its timer boundary.
    private static async Task<long> PublishAsync(HttpClient client)
    {
        var definition = JsonNode.Parse(ExampleWorkflowData.Read("examples/basics/02-two-step-approval.json"))!;
        definition["id"] = $"scope-connection-{Guid.NewGuid():N}";
        var nodes = definition["flowNodes"]!.AsArray();
        foreach (var node in nodes.Where(node => node!["type"]!.GetValue<string>() == "timerBoundaryEvent").ToArray())
        {
            nodes.Remove(node);
        }
        var flows = definition["sequenceFlows"]!.AsArray();
        foreach (var flow in flows.Where(flow => flow!["sourceRef"]!.GetValue<int>() == 5).ToArray())
        {
            flows.Remove(flow);
        }
        var created = await SendAsync(client, HttpMethod.Post, "/api/workflows", new { definition, publish = true }, HttpStatusCode.Created);
        return created["id"]!.GetValue<long>();
    }

    private static async Task<JsonNode> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        object? body,
        HttpStatusCode expected)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{method} {path}: {(int)response.StatusCode} {text}");
        return string.IsNullOrEmpty(text) ? new JsonObject() : JsonNode.Parse(text)!;
    }

    private static List<ConnectionState> Drain(ConcurrentQueue<ConnectionState> queue)
    {
        var items = new List<ConnectionState>();
        while (queue.TryDequeue(out var item))
        {
            items.Add(item);
        }
        return items;
    }

    // Records the state of the request scope's connection when the response starts, which is
    // when its headers and the first part of its body are about to be sent.
    private sealed class ResponseStartProbe(ConcurrentQueue<ConnectionState> observed) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Path.StartsWithSegments("/api"))
                {
                    context.Response.OnStarting(() =>
                    {
                        var dbContext = context.RequestServices.GetRequiredService<AppDbContext>();
                        observed.Enqueue(dbContext.Database.GetDbConnection().State);
                        return Task.CompletedTask;
                    });
                }
                await nextMiddleware();
            });
            next(app);
        };
    }
}

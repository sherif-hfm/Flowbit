using System.Net;
using System.Text.Json;
using Flowbit.Api.Endpoints;
using Flowbit.Api.OpenApi;
using Flowbit.Service.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Flowbit.Tests;

[Collection(InstanceDetailApiContractCollection.Name)]
public sealed class OpenApiContractTests
{
    private static readonly HashSet<string> HttpMethods =
        new(StringComparer.OrdinalIgnoreCase) { "get", "post", "put", "patch", "delete" };

    [Fact]
    public async Task AutomaticItemReadRoutesDescribeSettledBodiesAndKeepPayloadSeparate()
    {
        await using var factory = new WorkflowInstanceDetailEndpointTests.DetailApiFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1");
        var document = await provider.GetOpenApiDocumentAsync();
        foreach (var path in new[] { "/api/multi-instance-executions/{executionId}/items",
                     "/api/multi-instance-executions/{executionId}/items/{itemId}" })
        {
            var operation = document.Paths[path].Operations![HttpMethod.Get];
            var execution = operation.Parameters!.Single(parameter => parameter.Name == "executionId");
            Assert.Equal("The numeric identifier of an active or settled automatic multi-instance execution.", execution.Description);
            Assert.Equal("int64", execution.Schema!.Format);
            Assert.Equal(["200", "400", "401", "403", "404"], operation.Responses!.Keys.Order());
            Assert.Equal("Bearer", Assert.Single(Assert.Single(operation.Security!)).Key.Reference.Id);
        }
        var human = document.Paths["/api/multi-instance-executions/{executionId}/flows"].Operations![HttpMethod.Get];
        Assert.Equal("The numeric identifier of the active multi-instance execution.",
            human.Parameters!.Single(parameter => parameter.Name == "executionId").Description);
        var schemas = document.Components!.Schemas!;
        var progress = schemas["AutomaticMultiInstanceProgressDto"].Properties!;
        Assert.Equal("int64", progress["controlJobId"].Format);
        Assert.Equal("int64", progress["controlIncidentId"].Format);
        Assert.Contains("controlIncidentType", progress.Keys);
        Assert.DoesNotContain("candidate", progress.Keys);
        Assert.DoesNotContain("variables", progress.Keys);
        var summary = schemas["AutomaticMultiInstanceItemSummaryDto"].Properties!;
        Assert.Contains("canReadPayload", summary.Keys);
        Assert.DoesNotContain("item", summary.Keys);
        Assert.DoesNotContain("variables", summary.Keys);
        Assert.Equal(new[] { "errorCode", "errorDescription", "item", "summary", "variables" },
            schemas["AutomaticMultiInstanceItemDetailDto"].Properties!.Keys.Order());
    }

    [Fact]
    public async Task InstanceDetailRetainsItsProductionOpenApiContract()
    {
        await using var factory = new WorkflowInstanceDetailEndpointTests.DetailApiFactory();
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        // Generate with Program's actual transformers, including bearer security,
        // even though the Testing environment does not expose the document route.
        var provider = scope.ServiceProvider.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1");
        var document = await provider.GetOpenApiDocumentAsync();
        var operation = document.Paths["/api/instances/{id}"].Operations![HttpMethod.Get];

        Assert.Equal("getInstancesById", operation.OperationId);
        Assert.Null(operation.RequestBody);
        var parameter = Assert.Single(operation.Parameters!);
        Assert.Equal("id", parameter.Name);
        Assert.Equal(Microsoft.OpenApi.ParameterLocation.Path, parameter.In);
        Assert.True(parameter.Required);
        Assert.Equal(["200", "401", "403", "404"], operation.Responses!.Keys.Order().ToArray());
        var schema = operation.Responses["200"].Content!["application/json"].Schema;
        Assert.Equal("InstanceDetailDto", Assert.IsType<Microsoft.OpenApi.OpenApiSchemaReference>(schema).Reference.Id);
        var security = Assert.Single(operation.Security!);
        Assert.Equal("Bearer", Assert.Single(security).Key.Reference.Id);
        var historyOperation = document.Paths["/api/instances/{id}/diagram-history"].Operations![HttpMethod.Get];
        var historySecurity = Assert.Single(historyOperation.Security!);
        Assert.Equal("Bearer", Assert.Single(historySecurity).Key.Reference.Id);
        Assert.DoesNotContain(document.Components!.Schemas!.Keys,
            name => name.Contains("IWorkflow", StringComparison.Ordinal));
        Assert.Empty(factory.Projection.Reads);
    }

    [Fact]
    public async Task RoleManagementRetainsItsProductionOpenApiContract()
    {
        await using var factory = new UserTaskRoleManagementEndpointTests.RoleApiFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1");
        var document = await provider.GetOpenApiDocumentAsync();

        AssertRoleOperation(document, "/api/user-tasks/{taskId}/roles", HttpMethod.Get,
            "getUserTasksByTaskIdRoles", "User Tasks", false, ["200", "401", "403", "404", "409"]);
        AssertRoleOperation(document, "/api/user-tasks/{taskId}/roles", HttpMethod.Post,
            "postUserTasksByTaskIdRoles", "User Tasks", true, ["200", "400", "401", "403", "404", "409"]);
        AssertRoleOperation(document, "/api/multi-instance-executions/{executionId}/roles", HttpMethod.Get,
            "getMultiInstanceExecutionsByExecutionIdRoles", "Multi-Instance Executions", false,
            ["200", "401", "403", "404", "409"]);
        AssertRoleOperation(document, "/api/multi-instance-executions/{executionId}/roles", HttpMethod.Post,
            "postMultiInstanceExecutionsByExecutionIdRoles", "Multi-Instance Executions", true,
            ["200", "400", "401", "403", "404", "409"]);
        Assert.DoesNotContain(document.Components!.Schemas!.Keys,
            name => name.Contains("IUserTaskRoleManagement", StringComparison.Ordinal)
                || name.Contains("IWorkflow", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiagramHistoryDocumentsInstanceReadBoundaryAndInt64Counts()
    {
        await using var app = await CreateDocumentationHostAsync();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        var operation = root.GetProperty("paths").GetProperty("/api/instances/{id}/diagram-history").GetProperty("get");
        Assert.False(operation.TryGetProperty("requestBody", out _));
        var parameter = Assert.Single(operation.GetProperty("parameters").EnumerateArray());
        Assert.Equal("id", parameter.GetProperty("name").GetString());
        Assert.Equal("int64", parameter.GetProperty("schema").GetProperty("format").GetString());
        Assert.Equal(["200", "401", "403", "404"], operation.GetProperty("responses").EnumerateObject().Select(item => item.Name).Order());
        Assert.Contains("instance detail", operation.GetProperty("description").GetString());
        var schemas = root.GetProperty("components").GetProperty("schemas");
        var count = schemas.GetProperty("InstanceDiagramHistoryFlowDto").GetProperty("properties").GetProperty("traversalCount");
        var countType = count.GetProperty("type");
        if (countType.ValueKind == JsonValueKind.Array)
            Assert.Contains(countType.EnumerateArray(), type => type.GetString() == "integer");
        else
            Assert.Equal("integer", countType.GetString());
        Assert.Equal("int64", count.GetProperty("format").GetString());
        Assert.Contains("activation", count.GetProperty("description").GetString());
        var fields = schemas.GetProperty("InstanceDiagramHistoryDto").GetProperty("properties").EnumerateObject().Select(item => item.Name).ToArray();
        Assert.Equal(["instanceId", "workflowId", "workflowVersion", "instanceUpdatedAt", "asOf", "scope", "coverage", "nodes", "flows"], fields);
    }

    [Fact]
    public async Task EngineSettingActorMetadataIsServerManagedInOpenApi()
    {
        await using var factory = new WorkflowInstanceDetailEndpointTests.DetailApiFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1");
        var document = await provider.GetOpenApiDocumentAsync();
        var schemas = document.Components!.Schemas!;
        var setting = schemas["EngineSettingDto"];
        Assert.Contains("historical attribution is unknown", setting.Properties!["createdBy"].Description);
        Assert.Contains("historical attribution is unknown", setting.Properties["updatedBy"].Description);
        foreach (var request in new[] { "CreateEngineSettingRequest", "UpdateEngineSettingRequest" })
        {
            Assert.DoesNotContain("createdBy", schemas[request].Properties!.Keys);
            Assert.DoesNotContain("updatedBy", schemas[request].Properties!.Keys);
        }
    }

    [Fact]
    public async Task ErrorBoundaryMatcherSchemasDescribeThePublicContract()
    {
        await using var factory = new WorkflowInstanceDetailEndpointTests.DetailApiFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1");
        var document = await provider.GetOpenApiDocumentAsync();
        var schemas = document.Components!.Schemas!;

        var range = schemas["HttpStatusRangeModel"];
        Assert.Equal(["from", "to"], range.Required!.Order());
        Assert.Equal("An inclusive HTTP status range.", range.Description);
        Assert.Equal("First status, from 100 through 599 and below to.", range.Properties!["from"].Description);
        Assert.Equal("Last status, from 100 through 599.", range.Properties!["to"].Description);

        var matcher = schemas["ErrorBoundaryMatchModel"];
        Assert.Equal("The HTTP statuses an error boundary catches.", matcher.Description);
        Assert.Empty(matcher.Required ?? new HashSet<string>());
        Assert.False(matcher.AdditionalPropertiesAllowed);
    }

    [Fact]
    public async Task SignalScopeFieldsAndSummaryFiltersAreDocumented()
    {
        await using var factory = new WorkflowInstanceDetailEndpointTests.DetailApiFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1");
        var document = await provider.GetOpenApiDocumentAsync();
        var schemas = document.Components!.Schemas!;

        var request = schemas["ThrowSignalRequest"];
        Assert.Equal(
            ["allWorkflows", "businessKey", "expiresAfter", "idempotencyKey", "instanceId", "name", "payload", "workflowKey"],
            request.Properties!.Keys.Order().ToArray());
        Assert.Contains("workflowKey", request.Properties["businessKey"].Description);
        Assert.Contains("whole scope", request.Properties["instanceId"].Description);
        foreach (var name in new[] { "SignalBroadcastSummaryDto", "SignalBroadcastDetailDto" })
        {
            Assert.Contains("business-key scope", schemas[name].Properties!["businessKey"].Description);
            Assert.Contains("instance scope", schemas[name].Properties!["instanceId"].Description);
            Assert.Contains("family of the scope's instance", schemas[name].Properties!["workflowKey"].Description);
        }

        var summary = document.Paths["/api/signal-subscriptions/summary"].Operations![HttpMethod.Get];
        Assert.Equal(
            ["businessKey", "instanceId", "name", "workflowKey"],
            summary.Parameters!.Select(parameter => parameter.Name!).Order().ToArray());
        Assert.Equal(["200", "400", "401", "403"], summary.Responses!.Keys.Order().ToArray());
    }

    [Fact]
    public async Task RetentionPositionIsDocumented()
    {
        await using var factory = new WorkflowInstanceDetailEndpointTests.DetailApiFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1");
        var document = await provider.GetOpenApiDocumentAsync();

        var processedThrough = document.Components!.Schemas!["RetentionPolicyDto"].Properties!["processedThrough"];
        Assert.Contains("finish time", processedThrough.Description, StringComparison.Ordinal);
        Assert.True(processedThrough.Type!.Value.HasFlag(Microsoft.OpenApi.JsonSchemaType.Null),
            "A category without a position has a null processedThrough.");
    }

    [Fact]
    public async Task SignalExpiryMembersAreDocumented()
    {
        await using var factory = new WorkflowInstanceDetailEndpointTests.DetailApiFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1");
        var document = await provider.GetOpenApiDocumentAsync();
        var schemas = document.Components!.Schemas!;

        var expiresAfter = schemas["ThrowSignalRequest"].Properties!["expiresAfter"];
        Assert.Contains("ISO-8601", expiresAfter.Description, StringComparison.Ordinal);
        Assert.Contains("P365D", expiresAfter.Description, StringComparison.Ordinal);
        foreach (var name in new[] { "SignalBroadcastSummaryDto", "SignalBroadcastDetailDto" })
        {
            var properties = schemas[name].Properties!;
            Assert.Contains("database", properties["expiresAt"].Description, StringComparison.Ordinal);
            Assert.True(properties["expiresAt"].Type!.Value.HasFlag(Microsoft.OpenApi.JsonSchemaType.Null),
                "A broadcast without an expiry has a null expiresAt.");
            Assert.Contains("expiry", properties["expiredCount"].Description, StringComparison.Ordinal);
            Assert.Contains("expired", properties["status"].Description, StringComparison.Ordinal);
        }

        var throwOperation = document.Paths["/api/signal-broadcasts"].Operations![HttpMethod.Post];
        Assert.Contains("expiresAfter", throwOperation.Description, StringComparison.Ordinal);
        var retry = document.Paths["/api/signal-broadcasts/{id}/retry-failed"].Operations![HttpMethod.Post];
        Assert.Contains("expir", retry.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SignalStartMembersAndTheDeliveryKindFilterAreDocumented()
    {
        await using var factory = new WorkflowInstanceDetailEndpointTests.DetailApiFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1");
        var document = await provider.GetOpenApiDocumentAsync();
        var schemas = document.Components!.Schemas!;

        var delivery = schemas["SignalDeliveryDto"].Properties!;
        Assert.Contains("kind", delivery.Keys);
        Assert.Contains("start", delivery["kind"].Description, StringComparison.Ordinal);
        Assert.Contains("start", delivery["instanceId"].Description, StringComparison.Ordinal);
        Assert.True(delivery["instanceId"].Type!.Value.HasFlag(Microsoft.OpenApi.JsonSchemaType.Null),
            "A start's instanceId is null until it has created an instance.");
        foreach (var name in new[] { "SignalBroadcastSummaryDto", "SignalBroadcastDetailDto", "SignalRecipientCountDto", "SignalSubscriptionCountDto" })
        {
            Assert.Contains("startCount", schemas[name].Properties!.Keys);
        }

        var deliveries = document.Paths["/api/signal-broadcasts/{id}/deliveries"].Operations![HttpMethod.Get];
        Assert.Contains("kind", deliveries.Parameters!.Select(parameter => parameter.Name!));
    }

    private static void AssertRoleOperation(
        Microsoft.OpenApi.OpenApiDocument document,
        string path,
        HttpMethod method,
        string operationId,
        string tag,
        bool hasBody,
        string[] statuses)
    {
        var operation = document.Paths[path].Operations![method];
        Assert.Equal(operationId, operation.OperationId);
        Assert.Equal(tag, Assert.Single(operation.Tags!).Name);
        var security = Assert.Single(operation.Security!);
        Assert.Equal("Bearer", Assert.Single(security).Key.Reference.Id);
        Assert.Equal(statuses, operation.Responses!.Keys.Order().ToArray());
        var parameter = Assert.Single(operation.Parameters!);
        Assert.Equal(path.Contains("user-tasks", StringComparison.Ordinal) ? "taskId" : "executionId", parameter.Name);
        Assert.Equal(Microsoft.OpenApi.ParameterLocation.Path, parameter.In);
        Assert.True(parameter.Required);
        Assert.Equal(Microsoft.OpenApi.JsonSchemaType.Integer, parameter.Schema!.Type);
        Assert.Equal("int64", parameter.Schema.Format);
        var responseSchema = operation.Responses["200"].Content!["application/json"].Schema;
        Assert.Equal(hasBody ? "UserTaskRolesChangeAckDto" : "UserTaskRolePolicyDto",
            Assert.IsType<Microsoft.OpenApi.OpenApiSchemaReference>(responseSchema).Reference.Id);
        if (hasBody)
        {
            var schema = operation.RequestBody!.Content!["application/json"].Schema;
            Assert.Equal("ChangeUserTaskRolesRequest",
                Assert.IsType<Microsoft.OpenApi.OpenApiSchemaReference>(schema).Reference.Id);
        }
        else
        {
            Assert.Null(operation.RequestBody);
        }
    }

    [Fact]
    public async Task CallRoutesRetainTheirProductionOpenApiContracts()
    {
        await using var factory = new WorkflowInstanceDetailEndpointTests.DetailApiFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1");
        var document = await provider.GetOpenApiDocumentAsync();

        var calls = document.Paths["/api/instances/{id}/calls"].Operations![HttpMethod.Get];
        Assert.Equal("getInstancesByIdCalls", calls.OperationId);
        Assert.Equal(["200", "401", "403", "404"], calls.Responses!.Keys.Order().ToArray());
        Assert.Equal(["id", "page", "pageSize"], calls.Parameters!.Select(parameter => parameter.Name!).Order().ToArray());
        Assert.Null(calls.RequestBody);

        var callers = document.Paths["/api/workflows/{workflowKey}/callers"].Operations![HttpMethod.Get];
        Assert.Equal("getWorkflowsByWorkflowKeyCallers", callers.OperationId);
        Assert.Equal(["200", "400", "401", "403", "404"], callers.Responses!.Keys.Order().ToArray());
        Assert.Equal(
            ["candidateId", "deletingId", "page", "pageSize", "workflowKey"],
            callers.Parameters!.Select(parameter => parameter.Name!).Order().ToArray());
        var schema = callers.Responses["200"].Content!["application/json"].Schema;
        Assert.Equal("CallersPreviewDto", Assert.IsType<Microsoft.OpenApi.OpenApiSchemaReference>(schema).Reference.Id);

        var call = document.Components!.Schemas!["CallActivityExecutionDto"];
        Assert.DoesNotContain(call.Properties!.Keys, name =>
            name.Contains("input", StringComparison.OrdinalIgnoreCase)
            || name.Contains("value", StringComparison.OrdinalIgnoreCase)
            || name.Contains("contract", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task EveryEndpointHasGeneratorReadyDocumentation()
    {
        await using var app = await CreateDocumentationHostAsync();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        var operationIds = new HashSet<string>(StringComparer.Ordinal);
        var operationCount = 0;

        foreach (var path in root.GetProperty("paths").EnumerateObject())
        {
            foreach (var candidate in path.Value.EnumerateObject().Where(item => HttpMethods.Contains(item.Name)))
            {
                operationCount++;
                var operation = candidate.Value;
                AssertNonBlank(operation, "operationId", $"{candidate.Name.ToUpperInvariant()} {path.Name}");
                AssertNonBlank(operation, "summary", $"{candidate.Name.ToUpperInvariant()} {path.Name}");
                AssertNonBlank(operation, "description", $"{candidate.Name.ToUpperInvariant()} {path.Name}");
                Assert.True(
                    operationIds.Add(operation.GetProperty("operationId").GetString()!),
                    $"Duplicate operationId on {candidate.Name.ToUpperInvariant()} {path.Name}.");

                if (operation.TryGetProperty("parameters", out var parameters))
                {
                    foreach (var parameter in parameters.EnumerateArray())
                    {
                        AssertNonBlank(
                            parameter,
                            "description",
                            $"parameter on {candidate.Name.ToUpperInvariant()} {path.Name}");
                    }
                }

                if (operation.TryGetProperty("requestBody", out var requestBody))
                {
                    AssertNonBlank(
                        requestBody,
                        "description",
                        $"request body on {candidate.Name.ToUpperInvariant()} {path.Name}");
                }

                foreach (var documentedResponse in operation.GetProperty("responses").EnumerateObject())
                {
                    AssertNonBlank(
                        documentedResponse.Value,
                        "description",
                        $"response {documentedResponse.Name} on {candidate.Name.ToUpperInvariant()} {path.Name}");
                }
            }
        }

        Assert.Equal(FlowbitOperationCatalog.Count, operationCount);
        Assert.Equal(operationCount, operationIds.Count);
        AssertSchemaDescriptions(root);
        AssertMachineSecurity(root);
    }

    private static async Task<WebApplication> CreateDocumentationHostAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development"
        });
        TestWebHostDefaults.IsolateFromMachine(builder);
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthorization();
        RegisterHandlerServiceParameters(builder.Services);
        builder.Services.AddOpenApi(FlowbitOpenApiEnrichment.Configure);

        var app = builder.Build();
        app.MapOpenApi();
        app.MapFlowbitApiEndpoints();
        await app.StartAsync();
        return app;
    }

    private static void RegisterHandlerServiceParameters(IServiceCollection services)
    {
        var serviceInterfaces = typeof(IWorkflowEngineService).Assembly.GetTypes()
            .Where(type => type.IsInterface && type.Namespace == "Flowbit.Service.Abstractions")
            .Concat(typeof(WorkflowDefinitionEndpoints).Assembly.GetTypes()
                .Where(type => type.IsInterface && type.Namespace == "Flowbit.Api.Auth"));

        foreach (var serviceInterface in serviceInterfaces)
        {
            services.AddSingleton(serviceInterface, _ =>
                throw new InvalidOperationException("Documentation hosts never invoke workflow handlers."));
        }
    }

    private static void AssertSchemaDescriptions(JsonElement root)
    {
        var schemas = root.GetProperty("components").GetProperty("schemas");
        Assert.NotEmpty(schemas.EnumerateObject());
        foreach (var schemaEntry in schemas.EnumerateObject())
        {
            var schema = schemaEntry.Value;
            AssertNonBlank(schema, "description", $"schema {schemaEntry.Name}");
            if (!schema.TryGetProperty("properties", out var properties))
            {
                continue;
            }

            foreach (var property in properties.EnumerateObject())
            {
                Assert.True(
                    HasNonBlank(property.Value, "description") || property.Value.TryGetProperty("$ref", out _),
                    $"Schema property {schemaEntry.Name}.{property.Name} needs a description or documented reference.");
            }
        }
    }

    private static void AssertMachineSecurity(JsonElement root)
    {
        var schemes = root.GetProperty("components").GetProperty("securitySchemes");
        Assert.Equal("X-Client-Id", schemes.GetProperty("MessageClientId").GetProperty("name").GetString());
        Assert.Equal("X-Client-Secret", schemes.GetProperty("MessageClientSecret").GetProperty("name").GetString());
        Assert.Equal("X-Client-Id", schemes.GetProperty("TaskDistributorClientId").GetProperty("name").GetString());
        Assert.Equal("X-Client-Secret", schemes.GetProperty("TaskDistributorClientSecret").GetProperty("name").GetString());

        AssertSecurityPair(
            root,
            "/api/workflows/{workflowKey}/message-start",
            "post",
            "MessageClientId",
            "MessageClientSecret");
        AssertSecurityPair(
            root,
            "/api/task-distribution/workflows/{workflowKey}/tasks",
            "get",
            "TaskDistributorClientId",
            "TaskDistributorClientSecret");
    }

    private static void AssertSecurityPair(
        JsonElement root,
        string path,
        string method,
        string idScheme,
        string secretScheme)
    {
        var security = root.GetProperty("paths").GetProperty(path).GetProperty(method).GetProperty("security");
        var requirement = Assert.Single(security.EnumerateArray());
        Assert.True(requirement.TryGetProperty(idScheme, out _));
        Assert.True(requirement.TryGetProperty(secretScheme, out _));
    }

    private static void AssertNonBlank(JsonElement element, string propertyName, string subject) =>
        Assert.True(HasNonBlank(element, propertyName), $"The {subject} has no {propertyName}.");

    private static bool HasNonBlank(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString());
}

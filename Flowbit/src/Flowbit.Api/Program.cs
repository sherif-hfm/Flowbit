using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using Serilog;
using Flowbit.Api.Auth;
using Flowbit.Api.Endpoints;
using Flowbit.Api.Hosting;
using Flowbit.Api.OpenApi;
using Flowbit.Infrastructure.Data;
using Flowbit.Infrastructure.Ai;
using Flowbit.Infrastructure.DependencyInjection;
using Flowbit.Service.Abstractions;
using Flowbit.Service.Ai;
using Flowbit.Service.Authoring;
using Flowbit.Service.DependencyInjection;
using Flowbit.Service.Services;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    Log.Information("Starting API host...");
    var builder = WebApplication.CreateBuilder(args);

    builder.Host.UseSerilog((context, services, configuration) => configuration
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services));

    builder.Services.AddFlowbitAuthentication(builder.Configuration, builder.Environment);
    builder.Services.AddSingleton<Flowbit.Service.Models.LocalIdentityOptions>(sp => sp.GetRequiredService<FlowbitAuthenticationOptions>().Local);
    builder.Services.AddSingleton<ILocalTokenIssuer, LocalTokenIssuer>();
    builder.Services.AddScoped<LocalIdentityService>();
    builder.Services.AddRateLimiter(limiter =>
    {
        limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        limiter.AddPolicy("local-login", context => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
            { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true }));
    });
    builder.Services.AddFlowbitForwardedHeaders(builder.Configuration);

    builder.Services.AddOpenApi(options =>
    {
        options.AddDocumentTransformer((document, context, _) =>
        {
            var authenticationSettings = context.ApplicationServices.GetRequiredService<FlowbitAuthenticationOptions>();
            document.Info = new OpenApiInfo
            {
                Title = "Flowbit API",
                Version = "1.0.0",
                Description = """
                    Runtime engine for BPMN-aligned business process workflows.

                    Workflow definitions are immutable, versioned JSON snapshots created in the
                    single-file visual editor (`flowbit-editor.html`). Definitions are loaded,
                    validated, published, and then instantiated. Instances progress through the
                    documented BPMN-aligned tasks, events, and Exclusive, Parallel, Inclusive, and
                    Complex gateways, plus the documented Flowbit extensions. Sequence flows,
                    persisted execution tokens, role enforcement, claim locking, typed variables,
                    messages, timers, durable jobs, and NCalc conditions drive execution.

                    Every operation has a stable path-derived `operationId`, purpose-specific
                    summary and description, described parameters and request bodies, explicit
                    status-response descriptions, and described component schemas. These contracts
                    are intended for Swagger UI, SDK generators, and AI coding tools. Workflow-authored
                    correlation and idempotency header names remain dynamic and are explained on the
                    affected operations.

                    Start events may derive a generic domain business key from a required
                    string start variable. Message-start output mappings are both payload
                    mappings and typed start-variable declarations; their business key must
                    reference a required scalar string mapping with an explicit payload path.
                    Keys are exact and case-sensitive after trimming, scoped across every
                    version of a workflow key, and use an atomic PostgreSQL claim with either
                    active-only or permanent uniqueness.

                    Service-response and intermediate-message-catch output mappings are also
                    typed contracts. External JSON values are strict, missing paths may use
                    ordered defaults, and mapping/process NCalc validations run against the
                    final overlay before the atomic output batch is persisted.

                    ## Authentication
                    The `/api/instances` and `/api/workflows` groups require a bearer JWT
                    validated against the configured authentication mode. OpenIdConnect uses trusted
                    provider keys, audience and delegated scope. Local uses HS256, its configured
                    issuer/audience/key and Username identity, including external users without a
                    directory account. Roles retain workflow authorization rules. Flowbit.Ui uses
                    provider sign-in or local username/password and server-held per-user tokens. DevelopmentToken
                    mode uses `Jwt:Key` only in Development. The two message endpoints
                    (`POST /api/instances/{id}/message` and `POST /api/workflows/{workflowKey}/message-start`)
                    are `AllowAnonymous` - they authenticate the caller against the node's
                    configured client id/secret + required custom header, not the user JWT. The
                    `/api/task-distribution` endpoints are also `AllowAnonymous` and authenticate
                    with workflow-family `X-Client-Id` / `X-Client-Secret` headers.

                    Shared-variable catalog list/detail and explicit current-value endpoints accept
                    either the bearer JWT used by Flowbit.Ui or a managed deployment-wide API client.
                    A client's write scope permits only `PUT /api/shared-variables/{key}/value`;
                    contract creation, description/lifecycle changes, blockers, and full history are
                    JWT-administrator-only. API clients send exactly one `X-Client-Id` and one
                    `X-Client-Secret` header. Supplying bearer and client credentials together is
                    rejected. API-client creation, rotation, and revocation are also JWT-only.

                    ## Status codes
                    - 200 OK, 201 Created, 204 No Content for success
                    - 400 Bad Request for domain errors (WorkflowDomainException) - unpublished
                    workflow, missing variable, unavailable/forbidden flow, role/claim mismatch,
                    gateway with no match, service/script task failure with no error boundary,
                    text containing a null character (U+0000), which PostgreSQL cannot store
                    - 401 Unauthorized for a client id/secret mismatch on machine endpoints
                    - 403 Forbidden for a missing required role on the workflow-definition endpoints
                    - 404 Not Found when a referenced instance or definition id does not exist
                    - 409 Conflict when a task/instance is no longer active or a multi-instance
                      execution was concurrently completed
                    - 413 Payload Too Large when an anonymous message body exceeds its configured limit
                    - 415 Unsupported Media Type when a non-empty message body is not JSON
                    """,
            };

            document.Tags = new HashSet<OpenApiTag>
            {
                new()
                {
                    Name = "Workflow Definitions",
                    Description = "Create, version, publish, and delete workflow definitions (JSON snapshots from the visual editor)."
                },
                new()
                {
                    Name = "Workflow Instances",
                    Description = "Start, list, inspect, claim, advance, cancel, and message workflow instances."
                },
                new()
                {
                    Name = "Multi-Instance Executions",
                    Description = "Discover and take authorized parent-level interrupt actions for active multi-instance user tasks."
                },
                new()
                {
                    Name = "Node Executions",
                    Description = "Read-only, authorized activity search across workflow versions, instances, tokens, and every supported node type."
                },
                new()
                {
                    Name = "Workflow Jobs",
                    Description = "Role-protected operations search for durable asynchronous and timer work."
                },
                new()
                {
                    Name = "Workflow Incidents",
                    Description = "Role-protected incident inspection and fenced manual retry."
                },
                new()
                {
                    Name = "Task Distribution",
                    Description = "List and assign workflow-family tasks using external distributor client credentials."
                },
                new()
                {
                    Name = "User Delegation",
                    Description = "Create and administer finite, workflow-family standing grants for acting on behalf of another user."
                },
                new()
                {
                    Name = "Settings",
                    Description = "Role-protected administration of engine and workflow settings."
                },
                new()
                {
                    Name = "Shared Variables",
                    Description = "Deployment-wide typed variables with metadata-only catalog responses and explicit value routes."
                },
                new()
                {
                    Name = "Shared Variable Clients",
                    Description = "JWT-administrator-only lifecycle management for shared-variable API clients."
                },
                new()
                {
                    Name = "Webhooks",
                    Description = "Settings-administrator management of outbound lifecycle webhook subscriptions, Standard Webhooks signing secrets, test events, and delivery recovery."
                }
            };

            document.Components ??= new OpenApiComponents();
            var securityScheme = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT",
                Description = authenticationSettings.Mode == FlowbitAuthenticationOptions.OpenIdConnectMode
                    ? $"JWT access token from the configured authority, for API audience '{authenticationSettings.Oidc.Audience}', with scope '{authenticationSettings.Oidc.RequiredScope}'. ID tokens are not API credentials."
                    : authenticationSettings.Mode == FlowbitAuthenticationOptions.LocalMode
                    ? "HS256 JWT validated against Authentication:Local issuer, audience and signing key; Username identifies the actor by default. External users need no directory account."
                    : "Development-only JWT bearer token validated against the configured Jwt:Issuer, Jwt:Audience, and Jwt:Key."
            };
            document.Components.SecuritySchemes = document.Components.SecuritySchemes ?? new Dictionary<string, IOpenApiSecurityScheme>();
            document.Components.SecuritySchemes["Bearer"] = securityScheme;
            document.Components.SecuritySchemes["SharedVariableClientId"] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey,
                In = ParameterLocation.Header,
                Name = SharedVariableClientAuthenticationDefaults.ClientIdHeader,
                Description = "Managed shared-variable API client identifier. Must be sent with X-Client-Secret."
            };
            document.Components.SecuritySchemes["SharedVariableClientSecret"] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey,
                In = ParameterLocation.Header,
                Name = SharedVariableClientAuthenticationDefaults.ClientSecretHeader,
                Description = "Managed shared-variable API client secret. Must be sent with X-Client-Id."
            };

            return Task.CompletedTask;
        });

        // Attach Bearer security only to operations that are NOT AllowAnonymous, and
        // fill in the description Swagger can't infer for the renamed `var` query param.
        options.AddOperationTransformer((operation, context, _) =>
        {
            // The AllowAnonymous metadata is exposed via the descriptor's endpoint
            // metadata collection; when absent the operation requires the group's
            // JWT authorization, so attach the Bearer security requirement.
            var endpointMetadata = context.Description.ActionDescriptor.EndpointMetadata;
            var isAnonymous = endpointMetadata is not null
                && endpointMetadata.Any(m => m is IAllowAnonymous || (m?.GetType().Name == "AllowAnonymousAttribute"));
            var requiresAuthorization = endpointMetadata?.OfType<IAuthorizeData>().Any() == true;

            if (requiresAuthorization && !isAnonymous)
            {
                operation.Security ??= [];
                operation.Security.Add(new OpenApiSecurityRequirement
                {
                    [new OpenApiSecuritySchemeReference("Bearer", context.Document)] = []
                });

                var acceptsSharedVariableClient = endpointMetadata?
                    .OfType<IAuthorizeData>()
                    .Any(data => string.Equals(
                            data.Policy,
                            SharedVariableAuthorizationPolicies.Read,
                            StringComparison.Ordinal)
                        || string.Equals(
                            data.Policy,
                            SharedVariableAuthorizationPolicies.Write,
                            StringComparison.Ordinal)
                        || string.Equals(
                            data.Policy,
                            SignalAuthorizationPolicies.Throw,
                            StringComparison.Ordinal)
                        || string.Equals(
                            data.Policy,
                            SignalAuthorizationPolicies.Read,
                            StringComparison.Ordinal)
                        || string.Equals(
                            data.Policy,
                            SignalCatalogAuthorizationPolicies.Read,
                            StringComparison.Ordinal)) == true;
                if (acceptsSharedVariableClient)
                {
                    operation.Security.Add(new OpenApiSecurityRequirement
                    {
                        [new OpenApiSecuritySchemeReference(
                            "SharedVariableClientId",
                            context.Document)] = [],
                        [new OpenApiSecuritySchemeReference(
                            "SharedVariableClientSecret",
                            context.Document)] = []
                    });
                }
            }

            if (operation.Parameters is not null)
            {
                foreach (var param in operation.Parameters)
                {
                    if (string.Equals(param.Name, "var", StringComparison.Ordinal) && param.In == ParameterLocation.Query)
                    {
                        param.Description = "Repeated `var=name:value` filter. Exact, case-insensitive match on an instance variable's latest scalar value. Multiple entries are AND-combined. Array/object variables never match.";
                    }
                    else if (string.Equals(param.Name, "includeVariables", StringComparison.Ordinal) && param.In == ParameterLocation.Query)
                    {
                        param.Description = "When true, each returned item includes a `variables` object containing the latest value for every instance variable. Defaults to false.";
                    }
                }
            }

            return Task.CompletedTask;
        });

        FlowbitOpenApiEnrichment.Configure(options);
    });

    // Read-only workflow context sources (sys.* / config.*) and a clock for sys.now/today.
    var workflowContextOptions = builder.Configuration
        .GetSection(WorkflowContextOptions.SectionName)
        .Get<WorkflowContextOptions>() ?? new WorkflowContextOptions();
    builder.Services.AddSingleton(workflowContextOptions);
    builder.Services.AddSingleton(provider => provider.GetRequiredService<IConfiguration>()
        .GetSection(WorkflowAuditOptions.SectionName)
        .Get<WorkflowAuditOptions>() ?? new WorkflowAuditOptions());
    builder.Services.AddSingleton(TimeProvider.System);

    // The actor identity claim is read from flowbit.engine_settings once during startup.
    // Keeping it process-latched prevents active work ownership from changing in
    // the middle of a request or workflow execution.
    var actorIdentityConfiguration = new ActorIdentityConfiguration();
    builder.Services.AddSingleton(actorIdentityConfiguration);
    builder.Services.AddSingleton<IActorContextResolver, ActorContextResolver>();

    // Script Task JavaScript execution and JSON-bridge limits.
    var scriptOptions = builder.Configuration
        .GetSection(ScriptOptions.SectionName)
        .Get<ScriptOptions>() ?? new ScriptOptions();
    scriptOptions.Validate();
    builder.Services.AddSingleton(scriptOptions);

    var serviceTaskOptions = builder.Configuration
        .GetSection(ServiceTaskOptions.SectionName)
        .Get<ServiceTaskOptions>() ?? new ServiceTaskOptions();
    if (serviceTaskOptions.MaxTimeoutSeconds <= 0)
    {
        throw new InvalidOperationException(
            $"{ServiceTaskOptions.SectionName}:MaxTimeoutSeconds must be greater than zero.");
    }
    if (serviceTaskOptions.MaxResponseBodyBytes <= 0)
    {
        throw new InvalidOperationException(
            $"{ServiceTaskOptions.SectionName}:MaxResponseBodyBytes must be greater than zero.");
    }
    builder.Services.AddSingleton(serviceTaskOptions);

    var messageDeliveryOptions = builder.Configuration
        .GetSection(MessageDeliveryOptions.SectionName)
        .Get<MessageDeliveryOptions>() ?? new MessageDeliveryOptions();
    if (messageDeliveryOptions.MaxPayloadBytes <= 0)
    {
        throw new InvalidOperationException(
            $"{MessageDeliveryOptions.SectionName}:MaxPayloadBytes must be greater than zero.");
    }
    builder.Services.AddSingleton(messageDeliveryOptions);

    // A search that passes this limit in PostgreSQL is refused with 400 search_too_broad. It must
    // fire before the client's command timeout, which would otherwise report a 500 (PERF-01).
    var searchOptions = builder.Configuration
        .GetSection(WorkflowSearchOptions.SectionName)
        .Get<WorkflowSearchOptions>() ?? new WorkflowSearchOptions();
    searchOptions.Validate(FlowbitConnectionDefaults.CommandTimeoutSeconds(
        builder.Configuration.GetConnectionString("Flowbit")
        ?? builder.Configuration.GetConnectionString("WorkflowEngine")
        ?? string.Empty));
    builder.Services.AddSingleton(searchOptions);

    var durableProcessingOptions = builder.Configuration
        .GetSection(DurableProcessingOptions.SectionName)
        .Get<DurableProcessingOptions>() ?? new DurableProcessingOptions();
    builder.Services.AddSingleton(durableProcessingOptions);

    var callActivityOptions = builder.Configuration
        .GetSection(CallActivityOptions.SectionName)
        .Get<CallActivityOptions>() ?? new CallActivityOptions();
    callActivityOptions.Validate();
    builder.Services.AddSingleton(callActivityOptions);

    // For test hosts only: it runs every statement the engine would leave out.
    var diagnosticsOptions = builder.Configuration
        .GetSection(WorkflowDiagnosticsOptions.SectionName)
        .Get<WorkflowDiagnosticsOptions>() ?? new WorkflowDiagnosticsOptions();
    builder.Services.AddSingleton(diagnosticsOptions);

    // The API validates destinations and protects secrets; the Worker sends.
    var webhookOptions = builder.Configuration
        .GetSection(WebhookOptions.SectionName)
        .Get<WebhookOptions>() ?? new WebhookOptions();
    webhookOptions.Validate(builder.Environment.IsDevelopment());
    builder.Services.AddSingleton(webhookOptions);

    builder.Services
        .AddServiceLayer()
        .AddInfrastructure(builder.Configuration);

    // Outside Development a binding failure would otherwise be a bare status, with
    // nothing to say which value was wrong. The middleware below reports it.
    builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

    var aiOptions = WorkflowAiServiceCollectionExtensions.ReadWorkflowAiOptions(builder.Configuration);
    builder.Services.AddWorkflowAiAuthoring(aiOptions);
    builder.Services.AddSingleton<IAuthoringKnowledge, AuthoringKnowledge>();
    var documentOptions = builder.Configuration.GetSection(AiDocumentOptions.SectionName).Get<AiDocumentOptions>() ?? new();
    documentOptions.Validate();
    builder.Services.AddSingleton(documentOptions);
    builder.Services.AddSingleton<IAiDocumentExtractor, PdfDocumentExtractor>();

    var app = builder.Build();
    app.UseForwardedHeaders();
    // Verify/cache the exact exported knowledge package, and the agent's docs taken from it, before accepting authoring requests.
    _ = app.Services.GetRequiredService<IAuthoringKnowledge>();
    _ = app.Services.GetRequiredService<WorkflowAiDocs>();
    foreach (var setting in aiOptions.IgnoredSettings)
        app.Logger.LogWarning("WorkflowAi:{Setting} belongs to the replaced AI authoring engine and is ignored.", setting);
    foreach (var setting in aiOptions.ConfiguredRelocatedSettings)
        app.Logger.LogWarning("WorkflowAi:{Setting} is no longer used and is ignored; configure AI models, endpoints and keys on the AI models page.", setting);
    // Npgsql's default pool equals PostgreSQL's default connection limit, so a burst of
    // requests on one API can leave no connection for the Worker or another replica.
    if ((builder.Configuration.GetConnectionString("Flowbit")
            ?? builder.Configuration.GetConnectionString("WorkflowEngine")) is { } databaseConnection
        && !FlowbitConnectionDefaults.SetsMaxPoolSize(databaseConnection))
    {
        app.Logger.LogWarning(
            "The database connection string sets no Maximum Pool Size, so this API may open Npgsql's default of {Default} connections, PostgreSQL's default max_connections. Set Maximum Pool Size so the pools of every API and Worker fit below the server's limit.",
            100);
    }
    if (diagnosticsOptions.VerifySkips)
    {
        app.Logger.LogWarning(
            "WorkflowDiagnostics:VerifySkips is on: this API runs every statement the engine would leave out and fails a request when one would have had work. It is for test hosts only.");
    }

    app.UseSerilogRequestLogging();

    // Inside the request log, so each error mapped here is logged with the status the
    // client receives. Outside it, the request log saw the exception and recorded a 500.
    app.Use(async (context, next) =>
    {
        try
        {
            await next(context);
        }
        catch (BadHttpRequestException ex) when (!context.Response.HasStarted)
        {
            var error = ex.InnerException is JsonException json ? JsonReadError.Describe(json) : ex.Message;
            Log.Warning("Request could not be read: {Error}", error);
            context.Response.StatusCode = ex.StatusCode;
            await context.Response.WriteAsJsonAsync(new { error });
        }
        catch (WorkflowDomainException ex)
        {
            Log.Warning(ex, "Workflow domain exception: {Message}", ex.Message);
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = ex.Message });
        }
        // The exception is not logged: the cancelled statement it carries holds filter values.
        catch (WorkflowSearchTooBroadException ex) when (!context.Response.HasStarted)
        {
            Log.Warning(
                "A search on {Method} {Route} passed its limit of {TimeoutSeconds} seconds and was refused as too broad.",
                context.Request.Method,
                (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "an unknown route",
                ex.TimeoutSeconds);
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new
            {
                code = WorkflowSearchTooBroadException.Code,
                error = ex.Message
            });
        }
        catch (BusinessKeyConflictException ex)
        {
            Log.Warning("Workflow business-key conflict with existing instance {ExistingInstanceId}.", ex.ExistingInstanceId);
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            context.Response.Headers.Location = $"/api/instances/{ex.ExistingInstanceId}";
            await context.Response.WriteAsJsonAsync(new
            {
                code = "business_key_conflict",
                error = ex.Message,
                existingInstanceId = ex.ExistingInstanceId
            });
        }
        catch (MessageDeliveryConflictException ex)
        {
            Log.Warning(
                "Message delivery conflict {Code} for instance {InstanceId} at node {SourceNodeId}.",
                ex.Code,
                ex.InstanceId,
                ex.SourceNodeId);
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            context.Response.Headers.Location = $"/api/instances/{ex.InstanceId}";
            await context.Response.WriteAsJsonAsync(new MessageDeliveryConflictDto(
                ex.Code,
                ex.InstanceId,
                ex.SourceNodeId));
        }
        catch (WorkflowConflictException ex)
        {
            Log.Warning(ex, "Workflow conflict: {Message}", ex.Message);
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await context.Response.WriteAsJsonAsync(new { error = ex.Message });
        }
        catch (WorkflowForbiddenException ex)
        {
            Log.Warning(ex, "Workflow forbidden: {Message}", ex.Message);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            if (ex.Code is { } code)
            {
                await context.Response.WriteAsJsonAsync(new { code, error = ex.Message });
            }
            else
            {
                await context.Response.WriteAsJsonAsync(new { error = ex.Message });
            }
        }
        catch (WorkflowUnauthorizedException ex)
        {
            Log.Warning(ex, "Workflow unauthorized exception: {Message}", ex.Message);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = ex.Message });
        }
        catch (WebhookKeyProtectionUnavailableException ex)
        {
            Log.Error("Webhook key protection is unavailable: {Message}", ex.Message);
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsJsonAsync(new { error = ex.Message });
        }
        // PostgreSQL refused a null character in text; the transaction that carried it rolled
        // back. The exception is not logged: its text can quote the refused JSON.
        catch (Exception ex) when (!context.Response.HasStarted && PostgresNullCharacter.FindSqlState(ex) is { } sqlState)
        {
            Log.Warning("PostgreSQL refused a text value with a null character (SQLSTATE {SqlState}).", sqlState);
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = PostgresNullCharacter.Message });
        }
    });

    if (app.Environment.IsDevelopment())
    {
        app.MapOpenApi();
        app.UseSwaggerUI(options =>
        {
            options.SwaggerEndpoint("/openapi/v1.json", "Flowbit API v1");
        });
    }

    using (var scope = app.Services.CreateScope())
    {
        if (app.Environment.IsDevelopment())
        {
            var initializer = scope.ServiceProvider.GetRequiredService<DatabaseInitializer>();
            await initializer.InitializeDatabaseAsync();
        }

        var settingsService = scope.ServiceProvider.GetRequiredService<IEngineSettingsService>();
        var identitySetting = await settingsService.GetByKeyAsync(
            ActorIdentityConfiguration.SettingKey,
            CancellationToken.None);
        actorIdentityConfiguration.Initialize(identitySetting);
        var localAuthentication = app.Services.GetRequiredService<FlowbitAuthenticationOptions>();
        if (localAuthentication.Mode == FlowbitAuthenticationOptions.LocalMode)
        {
            if (actorIdentityConfiguration.ClaimType is { } claim && new[] { "iss", "aud", "exp", "nbf", "iat", "jti", "sid",
                "given_name", "family_name", localAuthentication.Local.RoleClaimType }.Contains(claim, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("Authentication.UserIdentityClaim conflicts with a reserved local token field. Use Username or a custom identity claim.");
            await scope.ServiceProvider.GetRequiredService<LocalIdentityService>().BootstrapAsync(CancellationToken.None);
        }

        Log.Information(
            "Workflow actor identity initialized from {Source}.",
            actorIdentityConfiguration.ClaimType is null
                ? "default Username/ClaimTypes.Name/sub selection"
                : $"engine setting '{ActorIdentityConfiguration.SettingKey}'");
    }

    app.UseHttpsRedirection();

    app.UseMiddleware<SharedVariableCredentialSourceMiddleware>();
    app.UseAuthentication();
    app.UseAuthorization();
    app.UseRateLimiter();

    app.MapFlowbitApiEndpoints();

    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "API Host terminated unexpectedly");
    throw;
}
finally
{
    Log.CloseAndFlush();
}

public partial class Program;

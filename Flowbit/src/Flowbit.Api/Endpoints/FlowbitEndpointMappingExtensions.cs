namespace Flowbit.Api.Endpoints;

/// <summary>
/// Maps the complete public Flowbit HTTP API surface.
/// </summary>
public static class FlowbitEndpointMappingExtensions
{
    /// <summary>
    /// Maps every endpoint that is included in the Flowbit OpenAPI document.
    /// Keeping the registrations behind one method lets contract tests host the
    /// real route surface without starting the database-backed application.
    /// </summary>
    public static IEndpointRouteBuilder MapFlowbitApiEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/", () => Results.Redirect("/swagger"))
            .WithTags("API Documentation")
            .WithSummary("Open the interactive API documentation")
            .WithDescription("Redirects to Swagger UI when the development documentation surface is enabled.")
            .Produces(StatusCodes.Status302Found);

        // Every API request holds its scope's database connection while its handler runs.
        var api = app.MapGroup(string.Empty).HoldScopeConnection();
        api.MapAuthenticationEndpoints();
        api.MapLocalIdentityEndpoints();
        api.MapWorkflowDefinitionEndpoints();
        api.MapWorkflowInstanceEndpoints();
        api.MapUserTaskEndpoints();
        api.MapAdministrativeActionEndpoints();
        api.MapInstanceAdministrativeActionEndpoints();
        api.MapInstanceVersionChangeBatchEndpoints();
        api.MapInstanceVariableUpdateEndpoints();
        api.MapInstanceVariableUpdateBatchEndpoints();
        api.MapTaskDistributionEndpoints();
        api.MapMultiInstanceExecutionEndpoints();
        api.MapNodeExecutionEndpoints();
        api.MapWorkflowJobEndpoints();
        api.MapUserDelegationEndpoints();
        api.MapSettingsEndpoints();
        api.MapAiModelEndpoints();
        api.MapBusinessCalendarEndpoints();
        api.MapRetentionEndpoints();
        api.MapSharedVariableEndpoints();
        api.MapSharedVariableClientEndpoints();
        api.MapWebhookEndpoints();
        api.MapSignalEndpoints();
        api.MapSignalCatalogEndpoints();

        return app;
    }
}

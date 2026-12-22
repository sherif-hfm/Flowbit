using Flowbit.Service.Abstractions;

namespace Flowbit.Api.Endpoints;

/// <summary>
/// Holds the request scope's database connection while an endpoint's handler and its endpoint
/// filters run (PERF-01 phase 5). A request then takes one connection from the pool, where it
/// took one around every statement and transaction, each followed by the seven statements that
/// reset a pooled connection. The connection goes back before the response body is written, and
/// after a handler that throws. A host without the database, such as the contract tests' route
/// surface, registers no <see cref="IScopeConnection"/>, and the filter passes its requests on.
/// </summary>
public static class ScopeConnectionFilter
{
    /// <summary>Holds the scope's connection for every endpoint of the group without <see cref="WithoutScopeConnection"/>.</summary>
    public static RouteGroupBuilder HoldScopeConnection(this RouteGroupBuilder group)
    {
        group.AddEndpointFilter(HoldAsync);
        return group;
    }

    /// <summary>
    /// Leaves a route's requests to take connections as they need them: for a route that can
    /// run long without the database, such as an AI authoring turn, which would otherwise keep a
    /// pooled connection idle for its whole length.
    /// </summary>
    public static RouteHandlerBuilder WithoutScopeConnection(this RouteHandlerBuilder endpoint) =>
        endpoint.WithMetadata(WithoutScopeConnectionMetadata.Instance);

    private static async ValueTask<object?> HoldAsync(
        EndpointFilterInvocationContext invocation,
        EndpointFilterDelegate next)
    {
        var httpContext = invocation.HttpContext;
        var connection = httpContext.RequestServices.GetService<IScopeConnection>();
        if (connection is null
            || httpContext.GetEndpoint()?.Metadata.GetMetadata<WithoutScopeConnectionMetadata>() is not null)
        {
            return await next(invocation);
        }

        await connection.HoldAsync(invocation.HttpContext.RequestAborted);
        try
        {
            return await next(invocation);
        }
        finally
        {
            await connection.ReleaseAsync();
        }
    }

    private sealed class WithoutScopeConnectionMetadata
    {
        public static readonly WithoutScopeConnectionMetadata Instance = new();
    }
}

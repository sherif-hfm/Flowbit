using System.Data;
using System.Data.Common;
using Flowbit.Service.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Flowbit.Infrastructure.Data;

/// <summary>
/// Holds the connection of the scope's <see cref="AppDbContext"/> once the scope first uses it.
/// While the hold is on, <see cref="HeldConnectionInterceptor"/> suppresses Entity Framework's
/// closes, so the connection opened for the scope's first statement serves every later statement
/// and transaction, and a scope that never reaches the database takes no connection at all.
/// Releasing closes it, which returns it to the pool; disposing the context does in any case.
/// </summary>
internal sealed class ScopeConnection(AppDbContext dbContext) : IScopeConnection
{
    public Task HoldAsync(CancellationToken cancellationToken)
    {
        dbContext.HoldsConnection = true;
        return Task.CompletedTask;
    }

    public async Task ReleaseAsync()
    {
        if (!dbContext.HoldsConnection)
        {
            return;
        }

        dbContext.HoldsConnection = false;
        // Once its close was suppressed, Entity Framework no longer counts the open connection as
        // one it opened, so it would keep it until the context is disposed. A transaction still
        // open here is left to the context's disposal, which rolls it back.
        var connection = dbContext.Database.GetDbConnection();
        if (connection.State != ConnectionState.Closed && dbContext.Database.CurrentTransaction is null)
        {
            await connection.CloseAsync();
        }
    }
}

/// <summary>
/// Keeps an <see cref="AppDbContext"/>'s connection open while <see cref="ScopeConnection"/>
/// holds it, by suppressing the close Entity Framework makes after a command or a transaction.
/// Entity Framework then finds the connection open and uses it for the next statement.
/// </summary>
internal sealed class HeldConnectionInterceptor : DbConnectionInterceptor
{
    public static readonly HeldConnectionInterceptor Instance = new();

    public override InterceptionResult ConnectionClosing(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result) =>
        eventData.Context is AppDbContext { HoldsConnection: true } ? InterceptionResult.Suppress() : result;

    public override ValueTask<InterceptionResult> ConnectionClosingAsync(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result) =>
        ValueTask.FromResult(ConnectionClosing(connection, eventData, result));
}

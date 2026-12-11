using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Flowbit.Service.Abstractions;
using Flowbit.Service.Services;

namespace Flowbit.Infrastructure.Data;

/// <summary>
/// Runs the count and page statements of a search with PostgreSQL's <c>statement_timeout</c> set to
/// <see cref="WorkflowSearchOptions.TimeoutSeconds"/>, and reports a statement that passes it as
/// <see cref="WorkflowSearchTooBroadException"/> (PERF-01).
/// </summary>
/// <remarks>
/// Five reads use it: the inbox, task management, task distribution, the instance list, and the
/// node-execution search. A search over all history could otherwise run until the client's command
/// timeout and return <c>500</c>. The limit is below that timeout (the API checks it at startup),
/// so PostgreSQL always stops the statement first, with SQLSTATE <c>57014</c>. The same code comes
/// back when the caller cancels the request, which is not a broad search and stays a cancellation.
/// <para>
/// As in <see cref="CustomPlanScope"/>, the setting is <c>SET LOCAL</c> inside a transaction, so a
/// transaction-mode connection pooler keeps it with the read. Without a caller's transaction the
/// read gets one of its own at the default isolation level, so each statement still reads its own
/// snapshot, and a cancelled statement leaves only that transaction to roll back. Inside a caller's
/// transaction the setting is set back once the read returns. Reads that follow the page, such as
/// the variables of the returned rows, stay outside the scope. Every read but the inbox arrives
/// inside a snapshot read (<c>IUnitOfWork.BeginSnapshotReadAsync</c>), which is such a caller's
/// transaction: a statement that passes the limit aborts the snapshot, and the whole read fails
/// with the search error.
/// </para>
/// </remarks>
internal static class SearchReadScope
{
    private const string QueryCanceled = "57014";
    private const string SessionTimeout = "SET LOCAL statement_timeout TO DEFAULT";

    public static async Task<T> RunAsync<T>(
        AppDbContext dbContext,
        WorkflowSearchOptions options,
        Func<CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        var limit = "SET LOCAL statement_timeout = "
            + (options.TimeoutSeconds * 1000L).ToString(CultureInfo.InvariantCulture);
        if (dbContext.Database.CurrentTransaction is null)
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
            await dbContext.Database.ExecuteSqlRawAsync(limit, cancellationToken);
            var result = await ReadAsync(options, read, cancellationToken);
            // The read wrote nothing; committing ends the transaction and its setting.
            await transaction.CommitAsync(cancellationToken);
            return result;
        }

        await dbContext.Database.ExecuteSqlRawAsync(limit, cancellationToken);
        T value;
        try
        {
            value = await ReadAsync(options, read, cancellationToken);
        }
        catch
        {
            try
            {
                await dbContext.Database.ExecuteSqlRawAsync(SessionTimeout, CancellationToken.None);
            }
            catch (Exception ex) when (ex is NpgsqlException || ex.InnerException is NpgsqlException)
            {
                // The read aborted the caller's transaction; its rollback ends the setting, and
                // the read's own error stands.
            }

            throw;
        }

        await dbContext.Database.ExecuteSqlRawAsync(SessionTimeout, cancellationToken);
        return value;
    }

    private static async Task<T> ReadAsync<T>(
        WorkflowSearchOptions options,
        Func<CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        try
        {
            return await read(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsStatementTimeout(ex))
        {
            throw new WorkflowSearchTooBroadException(options.TimeoutSeconds, ex);
        }
    }

    internal static bool IsStatementTimeout(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: QueryCanceled })
            {
                return true;
            }
        }

        return false;
    }
}

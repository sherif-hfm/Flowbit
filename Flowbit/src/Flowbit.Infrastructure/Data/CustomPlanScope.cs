using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Flowbit.Infrastructure.Data;

/// <summary>
/// Runs one read with PostgreSQL planning each of its statements for their own parameter
/// values, while every other statement keeps the generic plans of its prepared statements
/// (PERF-01).
/// </summary>
/// <remarks>
/// After five executions of a prepared statement PostgreSQL may keep one generic plan for it.
/// For the node-execution search that plan was much slower on a large database: over one day's
/// 500,000 visits it took 1.04 seconds against 0.61 without preparation. Forcing custom plans
/// on every connection cost about 17% of purchase throughput, and forcing them for the inbox,
/// which every task action reads, 5 to 17%, so only the node-execution search uses the scope;
/// the user decided so on 2026-12-08. A manager's inbox on 250,000 open tasks stays up to 17%
/// slower with generic plans until PERF-01 phase 2 rewrites it. Replanning a large statement
/// costs milliseconds, so measure a read's request rate before adding it here.
/// <para>
/// The setting is <c>SET LOCAL</c> inside a transaction, never a session setting, so a
/// connection pooler in transaction mode, which may hand each transaction a different server
/// connection, keeps the read and its setting together and passes the setting to no other
/// client. Without a caller's transaction the read gets one of its own, at the default
/// isolation level, so each statement still reads its own snapshot as before. Inside a
/// caller's transaction the setting is set back to the session's value once the read
/// returns, so the rest of that transaction keeps generic plans.
/// </para>
/// </remarks>
internal static class CustomPlanScope
{
    private const string ForceCustomPlans = "SET LOCAL plan_cache_mode = force_custom_plan";
    private const string SessionPlans = "SET LOCAL plan_cache_mode TO DEFAULT";

    public static async Task<T> RunAsync<T>(
        AppDbContext dbContext,
        Func<CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction is null)
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
            await dbContext.Database.ExecuteSqlRawAsync(ForceCustomPlans, cancellationToken);
            var result = await read(cancellationToken);
            // The read wrote nothing; committing ends the transaction and its setting.
            await transaction.CommitAsync(cancellationToken);
            return result;
        }

        await dbContext.Database.ExecuteSqlRawAsync(ForceCustomPlans, cancellationToken);
        T value;
        try
        {
            value = await read(cancellationToken);
        }
        catch
        {
            try
            {
                await dbContext.Database.ExecuteSqlRawAsync(SessionPlans, CancellationToken.None);
            }
            catch (Exception ex) when (ex is NpgsqlException || ex.InnerException is NpgsqlException)
            {
                // The read aborted the caller's transaction; its rollback ends the setting, and
                // the read's own error stands.
            }

            throw;
        }

        await dbContext.Database.ExecuteSqlRawAsync(SessionPlans, cancellationToken);
        return value;
    }
}

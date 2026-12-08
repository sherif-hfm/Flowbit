using Flowbit.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Flowbit.Tests;

/// <summary>
/// The API's own pool, as AddInfrastructure builds it, against PostgreSQL: its sessions run with
/// JIT off, it prepares a repeated statement, and both survive the pool's reset (PERF-01).
/// </summary>
[Collection(PostgresApiCollection.Name)]
public sealed class DatabaseConnectionDefaultsTests(PostgresApiFixture fixture)
{
    [Fact]
    public async Task TheApisSessionsRunWithJitOffAcrossPooledReuse()
    {
        for (var reuse = 0; reuse < 3; reuse++)
        {
            await using var connection = await fixture.DataSource.OpenConnectionAsync();
            Assert.Equal("off", await ScalarAsync(connection, "SHOW jit"));
            // A session setting a request leaves behind is still reset when the connection returns.
            await ScalarAsync(connection, "SET work_mem = '77MB'");
        }

        await using var last = await fixture.DataSource.OpenConnectionAsync();
        Assert.Equal("off", await ScalarAsync(last, "SHOW jit"));
        Assert.NotEqual("77MB", await ScalarAsync(last, "SHOW work_mem"));
    }

    [Fact]
    public async Task TheApiPreparesAStatementFromItsSecondUse()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        const string Probe = "SELECT 'perf-01 preparation probe'::text";

        await ScalarAsync(connection, Probe);
        await ScalarAsync(connection, Probe);
        await ScalarAsync(connection, Probe);

        var prepared = await ScalarAsync(connection,
            "SELECT count(*)::text FROM pg_prepared_statements WHERE statement LIKE '%perf-01 preparation probe%'");
        Assert.Equal("1", prepared);
    }

    [Fact]
    public async Task TheGatewayExecutionInstanceIndexIsBuiltAndValid()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();

        var index = await ScalarAsync(connection,
            """
            SELECT i.indisvalid::text || ' ' || (i.indpred IS NULL)::text || ' ' || pg_get_indexdef(i.indexrelid)
            FROM pg_index AS i
            JOIN pg_class AS c ON c.oid = i.indexrelid
            JOIN pg_namespace AS n ON n.oid = c.relnamespace
            WHERE n.nspname = 'flowbit' AND c.relname = 'IX_gateway_executions_InstanceId'
            """);

        Assert.Equal(
            "true true CREATE INDEX \"IX_gateway_executions_InstanceId\" ON flowbit.gateway_executions USING btree (\"InstanceId\")",
            index);
    }

    [Fact]
    public async Task ACustomPlanScopeRunsItsReadInItsOwnTransactionAndEndsWithIt()
    {
        await using var db = fixture.CreateDbContext();
        // One open connection for the whole test, so the last read sees the scope's own session.
        await db.Database.OpenConnectionAsync();
        try
        {
            var (insideMode, hadTransaction) = await CustomPlanScope.RunAsync(db, async _ =>
                (await ShowPlanCacheModeAsync(db), db.Database.CurrentTransaction is not null),
                CancellationToken.None);

            Assert.Equal("force_custom_plan", insideMode);
            // A transaction pooler hands each transaction one server connection, so the
            // setting and the read must share one transaction.
            Assert.True(hadTransaction);
            Assert.Null(db.Database.CurrentTransaction);
            Assert.Equal("auto", await ShowPlanCacheModeAsync(db));
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    [Fact]
    public async Task ACustomPlanScopeInsideACallersTransactionGivesTheRestOfItGenericPlans()
    {
        await using var db = fixture.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync();

        var insideMode = await CustomPlanScope.RunAsync(db, _ => ShowPlanCacheModeAsync(db), CancellationToken.None);

        Assert.Equal("force_custom_plan", insideMode);
        Assert.Same(transaction, db.Database.CurrentTransaction);
        Assert.Equal("auto", await ShowPlanCacheModeAsync(db));
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task AFailedReadKeepsItsOwnErrorAndLeavesNothingBehind()
    {
        await using var db = fixture.CreateDbContext();
        await db.Database.OpenConnectionAsync();
        try
        {
            // Without a caller's transaction: the scope's own transaction rolls back.
            var alone = await Assert.ThrowsAnyAsync<Exception>(() =>
                CustomPlanScope.RunAsync(db, ct => db.Database.ExecuteSqlRawAsync("SELECT 1 / 0", ct), CancellationToken.None));
            Assert.Equal(PostgresErrorCodes.DivisionByZero, FindPostgresException(alone)?.SqlState);
            Assert.Null(db.Database.CurrentTransaction);
            Assert.Equal("auto", await ShowPlanCacheModeAsync(db));

            // Inside a caller's transaction: the read aborted it, so restoring the setting
            // fails too, and the read's error must still be the one reported.
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                var inside = await Assert.ThrowsAnyAsync<Exception>(() =>
                    CustomPlanScope.RunAsync(db, ct => db.Database.ExecuteSqlRawAsync("SELECT 1 / 0", ct), CancellationToken.None));
                Assert.Equal(PostgresErrorCodes.DivisionByZero, FindPostgresException(inside)?.SqlState);
                await transaction.RollbackAsync();
            }

            Assert.Equal("auto", await ShowPlanCacheModeAsync(db));
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static PostgresException? FindPostgresException(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
            if (exception is PostgresException postgres)
                return postgres;
        return null;
    }

    private static async Task<string?> ShowPlanCacheModeAsync(AppDbContext db) =>
        await db.Database.SqlQueryRaw<string>("SELECT current_setting('plan_cache_mode') AS \"Value\"")
            .SingleAsync();

    private static async Task<string?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (await command.ExecuteScalarAsync())?.ToString();
    }
}

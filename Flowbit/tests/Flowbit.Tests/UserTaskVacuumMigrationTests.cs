using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace Flowbit.Tests;

/// <summary>
/// <c>LowerUserTaskVacuumThreshold</c> (PERF-01) sets <c>user_tasks</c>' autovacuum scale factor to
/// 0.01, keeps a value a deployment set itself, and its Down resets only the value it set, in a
/// database of its own.
/// </summary>
[Collection(PostgresApiCollection.Name)]
public sealed class UserTaskVacuumMigrationTests(PostgresApiFixture fixture)
{
    private const string Migration = "LowerUserTaskVacuumThreshold";

    private const string ReadOptions =
        "SELECT array_to_string(reloptions, ',') FROM pg_class WHERE oid = 'flowbit.user_tasks'::regclass";

    [Fact]
    public async Task UpSetsTheScaleFactor_KeepsADeploymentsOwnValue_AndDownResetsOnlyItsOwn()
    {
        await using var database = await ComparisonDatabase.CreateAsync(fixture.ConnectionString, "task_vacuum");
        Assert.Equal("autovacuum_vacuum_scale_factor=0.01", await ScalarAsync(database, ReadOptions));

        await using var db = database.CreateDbContext();
        var migrations = db.Database.GetMigrations().ToList();
        var target = migrations.Single(id => id.EndsWith("_" + Migration, StringComparison.Ordinal));
        var before = migrations[migrations.IndexOf(target) - 1];
        var migrator = db.GetService<IMigrator>();

        await migrator.MigrateAsync(before);
        Assert.Null(await ScalarAsync(database, ReadOptions));

        // A deployment that tuned the table itself keeps its value through Up and Down, and so does
        // another option set beside it.
        await ScalarAsync(database,
            "ALTER TABLE flowbit.user_tasks SET (autovacuum_vacuum_scale_factor = 0.002, autovacuum_vacuum_cost_delay = 1)");
        await migrator.MigrateAsync(target);
        Assert.Equal("autovacuum_vacuum_scale_factor=0.002,autovacuum_vacuum_cost_delay=1",
            await ScalarAsync(database, ReadOptions));
        await migrator.MigrateAsync(before);
        Assert.Equal("autovacuum_vacuum_scale_factor=0.002,autovacuum_vacuum_cost_delay=1",
            await ScalarAsync(database, ReadOptions));

        // Without a scale factor of its own, the other option stays beside the one Up sets, and Down
        // takes away only that one.
        await ScalarAsync(database, "ALTER TABLE flowbit.user_tasks RESET (autovacuum_vacuum_scale_factor)");
        await migrator.MigrateAsync(target);
        Assert.Equal("autovacuum_vacuum_cost_delay=1,autovacuum_vacuum_scale_factor=0.01",
            await ScalarAsync(database, ReadOptions));
        await migrator.MigrateAsync(before);
        Assert.Equal("autovacuum_vacuum_cost_delay=1", await ScalarAsync(database, ReadOptions));
    }

    private static async Task<string?> ScalarAsync(ComparisonDatabase database, string sql)
    {
        await using var connection = await database.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : value.ToString();
    }
}

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace Flowbit.Tests;

/// <summary>
/// <c>AddRetentionScanPositions</c> (PERF-01 phase 3) adds the coordinator's scan positions and the
/// revisit queue, and its Down removes both, in a database of its own.
/// </summary>
[Collection(PostgresApiCollection.Name)]
public sealed class RetentionScanMigrationTests(PostgresApiFixture fixture)
{
    private const string Migration = "AddRetentionScanPositions";

    [Fact]
    public async Task UpAddsThePositionsAndTheQueue_AndDownRemovesBoth()
    {
        await using var database = await ComparisonDatabase.CreateAsync(fixture.ConnectionString, "retention_migrate");
        await using (var connection = await database.DataSource.OpenConnectionAsync())
        {
            Assert.Equal("jsonb YES", await ScalarAsync(connection, """
                SELECT data_type || ' ' || is_nullable FROM information_schema.columns
                WHERE table_schema='flowbit' AND table_name='retention_coordinator' AND column_name='ScanPositionsJson'
                """));
            Assert.Equal("TableName character varying 63 NO, InstanceId bigint  NO", await ScalarAsync(connection, """
                SELECT string_agg(column_name || ' ' || data_type || ' ' || COALESCE(character_maximum_length::text, '') || ' ' || is_nullable,
                    ', ' ORDER BY ordinal_position)
                FROM information_schema.columns WHERE table_schema='flowbit' AND table_name='retention_revisits'
                """));
            Assert.Equal("PRIMARY KEY (\"TableName\", \"InstanceId\")", await ScalarAsync(connection, """
                SELECT pg_get_constraintdef(c.oid) FROM pg_constraint c
                WHERE c.conrelid='flowbit.retention_revisits'::regclass AND c.contype='p'
                """));
            // No foreign key: queuing a locked instance must not wait for that instance's lock.
            Assert.Equal("0", await ScalarAsync(connection, """
                SELECT count(*)::text FROM pg_constraint WHERE conrelid='flowbit.retention_revisits'::regclass AND contype='f'
                """));
        }

        await using var db = database.CreateDbContext();
        var migrations = db.Database.GetMigrations().ToList();
        var target = migrations.Single(id => id.EndsWith("_" + Migration, StringComparison.Ordinal));
        var before = migrations[migrations.IndexOf(target) - 1];
        await db.GetService<IMigrator>().MigrateAsync(before);
        await using (var connection = await database.DataSource.OpenConnectionAsync())
        {
            Assert.Null(await ScalarAsync(connection, """
                SELECT column_name FROM information_schema.columns
                WHERE table_schema='flowbit' AND table_name='retention_coordinator' AND column_name='ScanPositionsJson'
                """));
            Assert.Null(await ScalarAsync(connection, "SELECT to_regclass('flowbit.retention_revisits')::text"));
        }

        await db.GetService<IMigrator>().MigrateAsync(target);
        await using (var connection = await database.DataSource.OpenConnectionAsync())
        {
            Assert.Equal("flowbit.retention_revisits",
                await ScalarAsync(connection, "SELECT to_regclass('flowbit.retention_revisits')::text"));
        }
    }

    private static async Task<string?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : value.ToString();
    }
}

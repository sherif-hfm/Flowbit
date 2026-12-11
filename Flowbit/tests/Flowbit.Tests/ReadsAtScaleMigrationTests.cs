using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace Flowbit.Tests;

/// <summary>
/// The three migrations of PERF-01 phase 2: the lowercase-array function, the inbox's two pool
/// indexes, and the index on queued jobs' due time. The indexes are built concurrently, a build
/// that stopped and left an invalid index is finished by applying the migration again, and Down
/// removes what Up adds.
/// </summary>
[Collection(PostgresApiCollection.Name)]
public sealed class ReadsAtScaleMigrationTests(PostgresApiFixture fixture)
{
    private const string FunctionMigration = "AddLowerTextArrayFunction";
    private const string PoolIndexMigration = "AddInboxPoolIndexes";
    private const string QueuedJobMigration = "AddQueuedJobDueIndex";

    private static readonly (string Name, string Definition)[] Indexes =
    [
        ("IX_user_tasks_open_pool_roles",
            "CREATE INDEX \"IX_user_tasks_open_pool_roles\" ON flowbit.user_tasks USING gin (flowbit.lower_text_array(\"Roles\")) WHERE (((\"Status\")::text = 'active'::text) AND (\"Assignee\" IS NULL))"),
        ("IX_user_tasks_open_pool_no_roles",
            "CREATE INDEX \"IX_user_tasks_open_pool_no_roles\" ON flowbit.user_tasks USING btree (\"UpdatedAt\" DESC, \"Id\" DESC) WHERE (((\"Status\")::text = 'active'::text) AND (\"Assignee\" IS NULL) AND (cardinality(\"Roles\") = 0))"),
        ("IX_workflow_jobs_queued_due",
            "CREATE INDEX \"IX_workflow_jobs_queued_due\" ON flowbit.workflow_jobs USING btree (\"DueAt\", \"Id\") WHERE ((\"Status\")::text = ANY ((ARRAY['queued'::character varying, 'retry'::character varying])::text[]))")
    ];

    [Fact]
    public async Task TheIndexesAreValidAfterUpAndTheFunctionLowercasesEachRole()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        foreach (var (name, definition) in Indexes)
        {
            Assert.Equal($"true {definition}", await IndexAsync(connection, name));
        }

        Assert.Equal("{}", await ScalarAsync(connection, "SELECT flowbit.lower_text_array('{}'::text[])::text"));
        Assert.Equal("{finance,\"board member\",ops}",
            await ScalarAsync(connection, "SELECT flowbit.lower_text_array(ARRAY['Finance', 'BOARD Member', 'ops'])::text"));
        Assert.Equal("{a,NULL,b}", await ScalarAsync(connection, "SELECT flowbit.lower_text_array(ARRAY['A', NULL, 'b'])::text"));
        Assert.Equal("immutable true",
            await ScalarAsync(connection,
                """
                SELECT CASE p.provolatile WHEN 'i' THEN 'immutable' ELSE p.provolatile::text END
                       || ' ' || (p.proparallel = 's')::text
                FROM pg_proc AS p
                JOIN pg_namespace AS n ON n.oid = p.pronamespace
                WHERE n.nspname = 'flowbit' AND p.proname = 'lower_text_array'
                """));
    }

    [Fact]
    public async Task UpRebuildsAnInvalidIndexAndDownRemovesWhatUpAdds()
    {
        await using var database = await ComparisonDatabase.CreateAsync(fixture.ConnectionString, "migrate");
        await using var db = database.CreateDbContext();
        var migrator = db.GetService<IMigrator>();
        var migrations = db.Database.GetMigrations().ToList();
        var function = migrations.Single(id => id.EndsWith("_" + FunctionMigration, StringComparison.Ordinal));
        var poolIndexes = migrations.Single(id => id.EndsWith("_" + PoolIndexMigration, StringComparison.Ordinal));
        var queuedJobs = migrations.Single(id => id.EndsWith("_" + QueuedJobMigration, StringComparison.Ordinal));
        Assert.True(migrations.IndexOf(function) < migrations.IndexOf(poolIndexes));
        Assert.True(migrations.IndexOf(poolIndexes) < migrations.IndexOf(queuedJobs));
        var beforeFunction = migrations[migrations.IndexOf(function) - 1];

        // Down to before the three, which removes the function and the indexes.
        await migrator.MigrateAsync(beforeFunction);
        await using (var connection = await database.DataSource.OpenConnectionAsync())
        {
            foreach (var (name, _) in Indexes)
            {
                Assert.Null(await IndexAsync(connection, name));
            }

            Assert.Equal("0", await ScalarAsync(connection,
                "SELECT count(*)::text FROM pg_proc AS p JOIN pg_namespace AS n ON n.oid = p.pronamespace WHERE n.nspname = 'flowbit' AND p.proname = 'lower_text_array'"));
        }

        // A build that stopped partway leaves an invalid index of the same name.
        await migrator.MigrateAsync(function);
        await using (var connection = await database.DataSource.OpenConnectionAsync())
        {
            await ExecuteAsync(connection,
                """
                CREATE INDEX "IX_user_tasks_open_pool_roles" ON flowbit.user_tasks ("Id");
                CREATE INDEX "IX_user_tasks_open_pool_no_roles" ON flowbit.user_tasks ("Id");
                CREATE INDEX "IX_workflow_jobs_queued_due" ON flowbit.workflow_jobs ("Id");
                UPDATE pg_index SET indisvalid = false
                WHERE indexrelid IN (
                    'flowbit."IX_user_tasks_open_pool_roles"'::regclass,
                    'flowbit."IX_user_tasks_open_pool_no_roles"'::regclass,
                    'flowbit."IX_workflow_jobs_queued_due"'::regclass);
                """);
        }

        await migrator.MigrateAsync();
        await using (var connection = await database.DataSource.OpenConnectionAsync())
        {
            foreach (var (name, definition) in Indexes)
            {
                Assert.Equal($"true {definition}", await IndexAsync(connection, name));
            }
        }

        // Each Down removes its own part.
        await migrator.MigrateAsync(poolIndexes);
        await using (var connection = await database.DataSource.OpenConnectionAsync())
        {
            Assert.Null(await IndexAsync(connection, "IX_workflow_jobs_queued_due"));
            Assert.NotNull(await IndexAsync(connection, "IX_user_tasks_open_pool_roles"));
        }

        await migrator.MigrateAsync(function);
        await using (var connection = await database.DataSource.OpenConnectionAsync())
        {
            Assert.Null(await IndexAsync(connection, "IX_user_tasks_open_pool_roles"));
            Assert.Null(await IndexAsync(connection, "IX_user_tasks_open_pool_no_roles"));
            Assert.Equal("{a}", await ScalarAsync(connection, "SELECT flowbit.lower_text_array(ARRAY['A'])::text"));
        }

        await migrator.MigrateAsync();
    }

    // "valid definition", or null when the index does not exist.
    private static async Task<string?> IndexAsync(NpgsqlConnection connection, string name)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT i.indisvalid::text || ' ' || pg_get_indexdef(i.indexrelid)
            FROM pg_index AS i
            JOIN pg_class AS c ON c.oid = i.indexrelid
            JOIN pg_namespace AS n ON n.oid = c.relnamespace
            WHERE n.nspname = 'flowbit' AND c.relname = @name
            """,
            connection);
        command.Parameters.AddWithValue("name", name);
        return await command.ExecuteScalarAsync() as string;
    }

    private static async Task<string?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}

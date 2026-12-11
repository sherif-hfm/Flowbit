using Microsoft.EntityFrameworkCore;
using Npgsql;
using Flowbit.Infrastructure.Data;

namespace Flowbit.Tests;

/// <summary>
/// A database of its own on the shared test server, migrated to the latest schema, for tests that
/// insert rows directly and must not show them to other tests (PERF-01 statement comparisons).
/// </summary>
internal sealed class ComparisonDatabase : IAsyncDisposable
{
    private readonly string adminConnectionString;

    private ComparisonDatabase(string adminConnectionString, string databaseName, NpgsqlDataSource dataSource)
    {
        this.adminConnectionString = adminConnectionString;
        DatabaseName = databaseName;
        DataSource = dataSource;
    }

    public string DatabaseName { get; }

    public NpgsqlDataSource DataSource { get; }

    public static async Task<ComparisonDatabase> CreateAsync(string serverConnectionString, string purpose)
    {
        // At most 63 characters, PostgreSQL's limit for a name.
        var databaseName = $"perf_{purpose}_{Guid.NewGuid():N}";
        var admin = new NpgsqlConnectionStringBuilder(serverConnectionString) { Database = "postgres", Pooling = false };
        await using (var connection = new NpgsqlConnection(admin.ConnectionString))
        {
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", connection);
            await create.ExecuteNonQueryAsync();
        }

        var target = new NpgsqlConnectionStringBuilder(serverConnectionString) { Database = databaseName };
        var builder = new NpgsqlDataSourceBuilder(FlowbitConnectionDefaults.Apply(target.ConnectionString));
        builder.EnableDynamicJson();
        var database = new ComparisonDatabase(admin.ConnectionString, databaseName, builder.Build());
        await using var db = database.CreateDbContext();
        await db.Database.MigrateAsync();
        return database;
    }

    public AppDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(DataSource, FlowbitDatabase.ConfigureProvider)
            .Options);

    public async ValueTask DisposeAsync()
    {
        await DataSource.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await using var connection = new NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{DatabaseName}\" WITH (FORCE)", connection);
        await drop.ExecuteNonQueryAsync();
    }
}

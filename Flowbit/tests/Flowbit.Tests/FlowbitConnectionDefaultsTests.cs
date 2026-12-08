extern alias FlowbitWorker;

using Flowbit.Infrastructure.Data;
using Npgsql;
using Xunit;
using WorkerConnectionPool = FlowbitWorker::Flowbit.Worker.WorkerConnectionPool;

namespace Flowbit.Tests;

public sealed class FlowbitConnectionDefaultsTests
{
    [Fact]
    public void AConnectionStringWithoutTheSettingsGetsEveryDefault()
    {
        var connection = new NpgsqlConnectionStringBuilder(
            FlowbitConnectionDefaults.Apply("Host=db;Username=flowbit;Password=secret"));

        Assert.Equal(FlowbitConnectionDefaults.MaxAutoPrepare, connection.MaxAutoPrepare);
        Assert.Equal(FlowbitConnectionDefaults.AutoPrepareMinUsages, connection.AutoPrepareMinUsages);
        Assert.Equal("-c jit=off", connection.Options);
        Assert.Equal("db", connection.Host);
        Assert.Equal("secret", connection.Password);
    }

    [Theory]
    [InlineData("Max Auto Prepare=0")]
    [InlineData("MaxAutoPrepare=0")]
    [InlineData("max auto prepare=0")]
    public void AnExplicitPreparationLimitIsKeptEvenWhenItTurnsPreparationOff(string setting)
    {
        var connection = new NpgsqlConnectionStringBuilder(
            FlowbitConnectionDefaults.Apply($"Host=db;{setting}"));

        Assert.Equal(0, connection.MaxAutoPrepare);
        Assert.Equal(FlowbitConnectionDefaults.AutoPrepareMinUsages, connection.AutoPrepareMinUsages);
    }

    [Theory]
    [InlineData("Auto Prepare Min Usages=7")]
    [InlineData("AutoPrepareMinUsages=7")]
    public void AnExplicitMinimumUsageIsKept(string setting)
    {
        var connection = new NpgsqlConnectionStringBuilder(
            FlowbitConnectionDefaults.Apply($"Host=db;{setting}"));

        Assert.Equal(7, connection.AutoPrepareMinUsages);
        Assert.Equal(FlowbitConnectionDefaults.MaxAutoPrepare, connection.MaxAutoPrepare);
    }

    [Theory]
    [InlineData("-c jit=on")]
    [InlineData("-cjit=on")]
    [InlineData("--jit=on")]
    [InlineData("-c search_path=flowbit -c JIT = on")]
    public void OptionsThatSetJitAreKept(string options)
    {
        var connection = new NpgsqlConnectionStringBuilder(
            FlowbitConnectionDefaults.Apply($"Host=db;Options='{options}'"));

        Assert.Equal(options, connection.Options);
    }

    [Theory]
    [InlineData("-c search_path=flowbit")]
    [InlineData("-c jit_above_cost=1000000")]
    public void OtherOptionsKeepTheirValueAndGainJitOff(string options)
    {
        var connection = new NpgsqlConnectionStringBuilder(
            FlowbitConnectionDefaults.Apply($"Host=db;Options='{options}'"));

        Assert.Equal(options + " -c jit=off", connection.Options);
    }

    [Theory]
    [InlineData("Host=db;Maximum Pool Size=60", true)]
    [InlineData("Host=db;MaxPoolSize=60", true)]
    [InlineData("Host=db;maximum pool size=100", true)]
    [InlineData("Host=db;Minimum Pool Size=5", false)]
    [InlineData("Host=db", false)]
    public void APoolSizeCountsAsSetOnlyWhenTheStringNamesIt(string connectionString, bool expected) =>
        Assert.Equal(expected, FlowbitConnectionDefaults.SetsMaxPoolSize(connectionString));

    [Fact]
    public void TheWorkersPoolRewriteKeepsExplicitSettingsForTheDefaults()
    {
        var sized = WorkerConnectionPool.Size(
            "Host=db;Max Auto Prepare=0;Options=-c jit=on", maxConcurrency: 8);

        var connection = new NpgsqlConnectionStringBuilder(FlowbitConnectionDefaults.Apply(sized.ConnectionString));

        Assert.Equal(0, connection.MaxAutoPrepare);
        Assert.Equal("-c jit=on", connection.Options);
        Assert.Equal(16, connection.MaxPoolSize);
    }

    [Fact]
    public void ApplyingTwiceChangesNothing()
    {
        var once = FlowbitConnectionDefaults.Apply("Host=db;Username=flowbit");

        Assert.Equal(once, FlowbitConnectionDefaults.Apply(once));
    }
}

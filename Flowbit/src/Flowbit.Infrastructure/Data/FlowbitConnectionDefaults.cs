using System.Data.Common;
using System.Text.RegularExpressions;
using Npgsql;

namespace Flowbit.Infrastructure.Data;

/// <summary>
/// Connection settings every Flowbit pool gets unless its connection string sets them itself:
/// automatic statement preparation, and PostgreSQL's JIT compiler turned off for the session.
/// </summary>
/// <remarks>
/// Both were measured for PERF-01 (docs/enhancements/perf-01-throughput-and-worker-capacity.md).
/// Preparation saves PostgreSQL parsing and planning a statement on every call; JIT compiled the
/// inbox statement on every call once a database held about 100,000 open tasks. A connection string
/// turns either off with <c>Max Auto Prepare=0</c> or <c>Options=-c jit=on</c>. A key counts as set
/// when the connection string names it in either spelling Npgsql accepts, whatever its value.
/// </remarks>
public static partial class FlowbitConnectionDefaults
{
    /// <summary>Statements Npgsql keeps prepared on each physical connection.</summary>
    public const int MaxAutoPrepare = 200;

    /// <summary>Executions after which Npgsql prepares a statement.</summary>
    public const int AutoPrepareMinUsages = 2;

    /// <summary>The server option that turns PostgreSQL's JIT compiler off for a session.</summary>
    public const string JitOffOption = "-c jit=off";

    /// <summary>Returns the connection string with each default it does not set itself.</summary>
    public static string Apply(string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        var keys = ExplicitKeys(connectionString);
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (!keys.Contains("maxautoprepare"))
            builder.MaxAutoPrepare = MaxAutoPrepare;
        if (!keys.Contains("autoprepareminusages"))
            builder.AutoPrepareMinUsages = AutoPrepareMinUsages;
        if (!SetsJit(builder.Options))
            builder.Options = string.IsNullOrWhiteSpace(builder.Options)
                ? JitOffOption
                : builder.Options.TrimEnd() + " " + JitOffOption;
        return builder.ConnectionString;
    }

    /// <summary>
    /// The connection string's <c>Command Timeout</c> in seconds, Npgsql's default of 30 when it
    /// sets none; 0 means commands never time out.
    /// </summary>
    public static int CommandTimeoutSeconds(string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        return new NpgsqlConnectionStringBuilder(connectionString).CommandTimeout;
    }

    /// <summary>Whether the connection string sets Npgsql's <c>Maximum Pool Size</c>.</summary>
    public static bool SetsMaxPoolSize(string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        var keys = ExplicitKeys(connectionString);
        return keys.Contains("maxpoolsize") || keys.Contains("maximumpoolsize");
    }

    // The keys the text names, lowercased without spaces, which is how Npgsql's two spellings of
    // each key differ ("Max Auto Prepare" and "MaxAutoPrepare"). NpgsqlConnectionStringBuilder
    // cannot tell: it reports every key as present, with its default.
    private static HashSet<string> ExplicitKeys(string connectionString)
    {
        var raw = new DbConnectionStringBuilder { ConnectionString = connectionString };
        return raw.Keys.Cast<string>()
            .Select(key => key.Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);
    }

    // PostgreSQL reads "-c jit=on", "-cjit=on", and "--jit=on" from the startup options.
    private static bool SetsJit(string? options) =>
        !string.IsNullOrWhiteSpace(options) && JitOption().IsMatch(options);

    [GeneratedRegex(@"(?:-c\s*|--)jit\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JitOption();
}

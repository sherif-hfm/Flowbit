using System.Runtime.CompilerServices;
using Flowbit.Service.Services;

namespace Flowbit.Tests;

/// <summary>
/// PERF-01 phase 5 step 6: support for a suite run with <c>WorkflowDiagnostics__VerifySkips=true</c>,
/// in which every host runs the statements the engine would leave out and fails when one
/// would have had work.
/// </summary>
internal static class CheckedSkips
{
    /// <summary>Whether this test run asked its hosts for the checked mode.</summary>
    public static bool On { get; } =
        bool.TryParse(Environment.GetEnvironmentVariable("WorkflowDiagnostics__VerifySkips"), out var on) && on;

    /// <summary>
    /// The checked mode's own cancellation of signal subscriptions. A test that a definition
    /// without signal waits sends no signal statement leaves this one out: the mode sends it
    /// to verify that very skip.
    /// </summary>
    public static bool IsSignalCancellationCheck(string sql) =>
        On && sql.Contains("UPDATE flowbit.signal_subscriptions", StringComparison.Ordinal);

    /// <summary>
    /// The run is evidence only if the checked mode really ran. When <c>FLOWBIT_SKIP_PROFILE</c>
    /// names a file, the test process writes there, as it exits, how many skipped statements
    /// the mode ran after all and every one that would have had work.
    /// </summary>
#pragma warning disable CA2255 // A module initializer is the one hook that runs before any test.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Register()
    {
        var path = Environment.GetEnvironmentVariable("FLOWBIT_SKIP_PROFILE");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        AppDomain.CurrentDomain.ProcessExit += (_, _) => File.WriteAllLines(
            path,
            [
                $"verified={SkipVerification.Verified}",
                $"violations={SkipVerification.Violations}",
                .. SkipVerification.Refutations
            ]);
    }
}

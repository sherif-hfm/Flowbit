namespace Flowbit.Service.Services;

/// <summary>
/// Diagnostics for test hosts. No production host sets any of them: each one adds
/// database work to every transition.
/// </summary>
public sealed class WorkflowDiagnosticsOptions
{
    public const string SectionName = "WorkflowDiagnostics";

    /// <summary>
    /// Runs every statement the engine would leave out because a definition, node, or task
    /// cannot need it (<see cref="DefinitionRuntimeFacts"/>), and throws
    /// <see cref="SkippedStatementException"/> when the statement would have had work.
    /// </summary>
    public bool VerifySkips { get; set; }
}

/// <summary>
/// A statement the engine leaves out would have had work to do. Thrown only while
/// <see cref="WorkflowDiagnosticsOptions.VerifySkips"/> is on, and mapped by nothing, so a
/// request fails with a <c>500</c> and a job with an incident.
/// </summary>
public sealed class SkippedStatementException(string message) : InvalidOperationException(message);

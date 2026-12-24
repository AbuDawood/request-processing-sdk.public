using RequestProcessing.Core.Workflow.Definitions;

namespace RequestProcessing.Core.Workflow.Releases;

/// <summary>Reports a refusal, unavailable store or uncertain acknowledgement without disclosing provider details.</summary>
/// <param name="code">Stable cause for callers and reconciliation.</param>
/// <param name="diagnostic">Original compiler diagnostic for invalid input.</param>
public sealed class ReleaseFailure(string code, WorkflowDiagnostic? diagnostic = null) : Exception(code)
{
    /// <summary>Identifies the failure without interpreting exception text.</summary>
    public string Code { get; } = code;

    /// <summary>Retains source location and correction when compilation failed.</summary>
    public WorkflowDiagnostic? Diagnostic => diagnostic;
}

/// <summary>Reads immutable releases independently of the selected revision.</summary>
public interface IReleaseReader
{
    /// <summary>Loads and validates exactly one scoped publication.</summary>
    /// <param name="scope">Trusted catalog.</param>
    /// <param name="key">Exact release revision.</param>
    /// <param name="digest">Expected lowercase compiler digest.</param>
    /// <param name="cancellationToken">Cancels pending work.</param>
    /// <returns>The verified first publication or a release failure.</returns>
    Task<VerifiedRelease> ReadAsync(ReleaseScope scope, ReleaseKey key, string digest, CancellationToken cancellationToken = default);
}

using System.Collections.Immutable;

namespace RequestProcessing.Core.Workflow.HumanTasks;

/// <summary>Names one conditional decision and all expected state.</summary>
/// <param name="Id">Human attempt key.</param>
/// <param name="Actor">Synthetic actor handle.</param>
/// <param name="Action">Named command action.</param>
/// <param name="Run">Private session identity.</param>
/// <param name="Visit">Observed public visit.</param>
/// <param name="Activation">Expected task ordinal.</param>
/// <param name="Assignment">Expected assignment revision.</param>
/// <param name="Owner">Expected owner revision.</param>
/// <param name="Input">Canonicalizable bounded command value.</param>
public sealed record DecisionAttempt(string Id, string Actor, string Action, Guid Run, int Visit, int Activation, long Assignment, long Owner, string Input);

/// <summary>Tracks an immutable conditional request and its observed disposition.</summary>
/// <param name="Attempt">Original request.</param>
/// <param name="Digest">Canonical input digest.</param>
/// <param name="Status">Last verified status.</param>
/// <param name="Target">Original responsibility handle for subsequent disclosure checks.</param>
/// <param name="Outcome">Confirmed result when known.</param>
public sealed record DecisionReceipt(DecisionAttempt Attempt, string Digest, string Status, string Target, string? Outcome = null)
{
    /// <summary>Compares an authorized repeat without reserving another invocation.</summary>
    /// <param name="request">Candidate attempt.</param>
    /// <param name="digest">Canonical evidence.</param>
    /// <returns>Previous status or conflict.</returns>
    public string Replay(DecisionAttempt request, string digest) =>
        request == Attempt && digest == Digest ? Status : "conflict";
}

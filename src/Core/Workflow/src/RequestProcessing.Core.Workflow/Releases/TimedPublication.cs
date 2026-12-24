using RequestProcessing.Core.Workflow.Definitions;

namespace RequestProcessing.Core.Workflow.Releases;

/// <summary>Reports the first checked timed publication, independent of later installation changes.</summary>
/// <param name="Key">Published release revision.</param>
/// <param name="Digest">Canonical graph, policy and enabled dependency identity.</param>
/// <param name="Publisher">Original authenticated publisher.</param>
/// <param name="Reason">Initial publication justification.</param>
/// <param name="AtUtc">Original UTC publication time.</param>
public sealed record TimedPublication(ReleaseKey Key, string Digest, string Publisher, string Reason, DateTimeOffset AtUtc)
{
    /// <summary>Captures the graph under the timed reader with its original source and pinned dependency digest.</summary>
    /// <param name="plan">Checked release and independent host selection.</param>
    /// <param name="publisher">Original publisher.</param>
    /// <param name="reason">Publication justification.</param>
    /// <param name="atUtc">First publication time.</param>
    /// <returns>The immutable reader-three representation.</returns>
    internal static ReleaseArtifact Create(VerifiedTimedPlan plan, string publisher, string reason, DateTimeOffset atUtc) =>
        ReleaseArtifact.Create(plan.Manifest.Route.Scope, plan.Graph, plan.Task.Source, plan.Task.Format,
            publisher, reason, atUtc) with
        {
            Reader = 3
        };
}

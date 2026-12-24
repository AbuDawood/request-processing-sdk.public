namespace RequestProcessing.Core.Workflow.Placement;

/// <summary>Pairs a proposed placement with evidence for an independent local policy check.</summary>
/// <param name="Placement">Exact logical group and generation.</param>
/// <param name="PolicyRevision">Positive revision of the mapping that chose this pair.</param>
public sealed record PlacementDecision(PlacementRef Placement, long PolicyRevision);

/// <summary>Captures two independently changeable permissions on the exact selected deployment.</summary>
/// <param name="GroupRevision">Lifecycle revision at eligibility inspection.</param>
/// <param name="MembershipRevision">Exact deployment and membership revision at inspection.</param>
public sealed record PlacementEligibility(long GroupRevision, long MembershipRevision);

using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Placement;

/// <summary>Identifies one immutable logical generation inside the authorized scope.</summary>
public sealed record PlacementRef
{
    /// <summary>Validates the opaque address without interpreting it as infrastructure.</summary>
    /// <param name="groupId">Ordinal host-approved logical group name.</param>
    /// <param name="generation">Positive revision local to this group.</param>
    public PlacementRef(string groupId, long generation)
    {
        GroupId = ReleaseScope.Coordinate(groupId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(generation);
        Generation = generation;
    }

    /// <summary>Names the logical group independently of its allocation.</summary>
    public string GroupId
    {
        get;
    }

    /// <summary>Identifies the exact historical allocation within this group.</summary>
    public long Generation
    {
        get;
    }
}

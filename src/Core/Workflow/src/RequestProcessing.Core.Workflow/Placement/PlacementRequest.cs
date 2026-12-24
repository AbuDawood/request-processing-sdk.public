using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Placement;

/// <summary>Captures the authorized lookup shape for a new case only.</summary>
public sealed record PlacementRequest
{
    /// <summary>Validates the stable definition family and any mandatory qualifiers.</summary>
    /// <param name="scope">Trusted environment and isolation scope.</param>
    /// <param name="definitionId">Stable release family, independent of machine or version.</param>
    /// <param name="tenant">Optional trusted tenant qualifier within this scope.</param>
    /// <param name="workload">Optional trusted host workload.</param>
    public PlacementRequest(ReleaseScope scope, string definitionId, string? tenant = null, string? workload = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        Scope = scope;
        DefinitionId = ReleaseScope.Coordinate(definitionId);
        Tenant = tenant is null ? null : ReleaseScope.Coordinate(tenant);
        Workload = workload is null ? null : ReleaseScope.Coordinate(workload);
    }

    /// <summary>Bounds every lookup including unqualified ones.</summary>
    public ReleaseScope Scope
    {
        get;
    }

    /// <summary>Names the selected release family.</summary>
    public string DefinitionId
    {
        get;
    }

    /// <summary>Requires this exact tenant qualifier when present.</summary>
    public string? Tenant
    {
        get;
    }

    /// <summary>Requires this exact workload qualifier when present.</summary>
    public string? Workload
    {
        get;
    }
}

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Records explicit membership for a tenant, workload and exact deployment.</summary>
internal sealed class GroupEligibility
{
    /// <summary>Names the authorized environment and catalog.</summary>
    public required string ScopeId
    {
        get; init;
    }

    /// <summary>Names the scoped logical placement group.</summary>
    public required string GroupId
    {
        get; init;
    }

    /// <summary>Identifies the immutable generation within this group.</summary>
    public required long Generation
    {
        get; init;
    }

    /// <summary>Carries the trusted tenant qualifier or the empty sentinel for absence.</summary>
    public required string Tenant
    {
        get; init;
    }

    /// <summary>Carries the trusted workload qualifier or the empty sentinel for absence.</summary>
    public required string Workload
    {
        get; init;
    }

    /// <summary>Pins the exact scoped route, release, manifest, provider and executable.</summary>
    public required string ConfigurationDigest
    {
        get; init;
    }

    /// <summary>Identifies the current eligibility decision for this row.</summary>
    public required long Revision
    {
        get; init;
    }

    /// <summary>Allows the exact member and deployment while true.</summary>
    public required bool Allowed
    {
        get; init;
    }
}

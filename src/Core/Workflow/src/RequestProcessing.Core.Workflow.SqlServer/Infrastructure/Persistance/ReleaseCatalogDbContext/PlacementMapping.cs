namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Describes one qualified logical mapping controlled by deployment policy.</summary>
internal sealed class PlacementMapping
{
    /// <summary>Names the authorized environment and catalog.</summary>
    public required string ScopeId
    {
        get; init;
    }

    /// <summary>Names the stable release family, independent of version.</summary>
    public required string DefinitionId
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

    /// <summary>Identifies the mapping revision that selected this group.</summary>
    public required long PolicyRevision
    {
        get; init;
    }
}

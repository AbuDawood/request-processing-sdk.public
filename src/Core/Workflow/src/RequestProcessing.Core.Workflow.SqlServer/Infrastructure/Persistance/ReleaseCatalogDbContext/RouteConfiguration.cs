namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Stores the canonical deployment evidence for one immutable history entry.</summary>
internal sealed class RouteConfiguration
{
    /// <summary>Identifies the owning environment and publication catalog.</summary>
    public required string ScopeId
    {
        get; init;
    }

    /// <summary>Identifies the coordinate, purpose and variant.</summary>
    public required string RouteId
    {
        get; init;
    }

    /// <summary>Names the selection change that owns this configuration.</summary>
    public required long Generation
    {
        get; init;
    }

    /// <summary>Retains versioned bytes with all pins and the complete host metadata.</summary>
    public required byte[] Evidence
    {
        get; init;
    }
}

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Holds one immutable obligation to start the run on its bound generation.</summary>
internal sealed class PendingStart
{
    /// <summary>Names the authorized environment and catalog.</summary>
    public required string ScopeId
    {
        get; init;
    }

    /// <summary>Identifies the public run across transports and retries.</summary>
    public required Guid RunId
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
}

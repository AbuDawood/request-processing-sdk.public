namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Keeps a historical placement address available while lifecycle eligibility evolves.</summary>
internal sealed class GroupGeneration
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

    /// <summary>Specifies Active, Draining or Offline eligibility.</summary>
    public required string State
    {
        get; init;
    }

    /// <summary>Identifies the current eligibility decision for this row.</summary>
    public required long Revision
    {
        get; init;
    }
}

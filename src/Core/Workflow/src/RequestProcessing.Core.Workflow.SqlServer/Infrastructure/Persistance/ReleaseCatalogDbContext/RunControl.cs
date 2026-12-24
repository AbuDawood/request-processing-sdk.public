namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Current operational gate serialized with grants for a single admitted run.</summary>
internal sealed class RunControl
{
    /// <summary>Catalog and environment that own the run.</summary>
    public required string ScopeId
    {
        get;
        init;
    }

    /// <summary>Public run identifier.</summary>
    public Guid RunId
    {
        get;
        init;
    }

    /// <summary>Command whose result this row describes.</summary>
    public Guid CommandId
    {
        get;
        set;
    }

    /// <summary>Control revision independent of claim epochs.</summary>
    public long Revision
    {
        get;
        set;
    }

    /// <summary>Last allocated hold generation.</summary>
    public long Generation
    {
        get;
        set;
    }

    /// <summary>Active hold identifier, absent when enabled.</summary>
    public Guid? HoldId
    {
        get;
        set;
    }

    /// <summary>Committed admission and progress gate.</summary>
    public required string Stage
    {
        get;
        set;
    }

    /// <summary>Last input position to settle before opening a release.</summary>
    public long ThroughOrdinal
    {
        get;
        set;
    }

    /// <summary>Time the catalog last changed this gate.</summary>
    public DateTimeOffset ChangedUtc
    {
        get;
        set;
    }
}

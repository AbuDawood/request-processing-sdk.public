namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Records a milestone and its public content in the original workflow transaction.</summary>
internal sealed class EventPublication
{
    /// <summary>Names the trusted CloudEvents producer.</summary>
    public required string Source
    {
        get; init;
    }

    /// <summary>Identifies a single event within the producer.</summary>
    public required string EventId
    {
        get; init;
    }

    /// <summary>Identifies the public event scope.</summary>
    public required string Scope
    {
        get; init;
    }

    /// <summary>Binds the private catalog address.</summary>
    public required string ScopeId
    {
        get; init;
    }

    /// <summary>Pins the authorized tenant, including a tenantless placement.</summary>
    public string? Tenant
    {
        get; init;
    }

    /// <summary>Identifies the original logical placement.</summary>
    public required string GroupId
    {
        get; init;
    }

    /// <summary>Pins the physical allocation generation.</summary>
    public required long PlacementGeneration
    {
        get; init;
    }

    /// <summary>Identifies the admitted run.</summary>
    public required Guid RunId
    {
        get; init;
    }

    /// <summary>Identifies the versioned milestone contract.</summary>
    public required string Type
    {
        get; init;
    }

    /// <summary>Records when the decision was made.</summary>
    public required DateTimeOffset AtUtc
    {
        get; init;
    }

    /// <summary>Retains the approved structured event.</summary>
    public required byte[] Body
    {
        get; init;
    }

    /// <summary>Identifies the canonical structured event bytes.</summary>
    public required string Digest
    {
        get; init;
    }
}

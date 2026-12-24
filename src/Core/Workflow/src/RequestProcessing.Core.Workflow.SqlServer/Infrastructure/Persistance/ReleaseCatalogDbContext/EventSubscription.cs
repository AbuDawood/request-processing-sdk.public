namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Pins a deployment-approved route and generation for subsequent publications.</summary>
internal sealed class EventSubscription
{
    /// <summary>Names the trusted CloudEvents producer.</summary>
    public required string Source
    {
        get; init;
    }

    /// <summary>Names the stable logical subscriber.</summary>
    public required string SubscriptionId
    {
        get; init;
    }

    /// <summary>Selects the immutable subscription revision.</summary>
    public required long Generation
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

    /// <summary>Identifies the approved physical destination.</summary>
    public required string Destination
    {
        get; init;
    }

    /// <summary>Binds filters, destination and the complete registered policy.</summary>
    public required string Digest
    {
        get; init;
    }

    /// <summary>Records when the decision was made.</summary>
    public required DateTimeOffset AtUtc
    {
        get; init;
    }
}

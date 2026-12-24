namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Preserves the original caller and admission provenance independently of later aliases.</summary>
internal sealed class AdmissionFact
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

    /// <summary>Identifies the authenticated principal.</summary>
    public required string Actor
    {
        get; init;
    }

    /// <summary>Names the authenticated command producer.</summary>
    public required string Producer
    {
        get; init;
    }

    /// <summary>Stores the length-prefixed strict UTF-8 start key.</summary>
    public required byte[] CommandKey
    {
        get; init;
    }

    /// <summary>Records the host authorization revision.</summary>
    public required long PermissionRevision
    {
        get; init;
    }

    /// <summary>Records the host route selection revision.</summary>
    public required long RuleRevision
    {
        get; init;
    }

    /// <summary>Captures the lifecycle revision guarded at admission.</summary>
    public required long GroupRevision
    {
        get; init;
    }

    /// <summary>Captures the group membership and deployment permission revision.</summary>
    public required long MembershipRevision
    {
        get; init;
    }

    /// <summary>Binds the accepted identity, command, placement, revisions, timestamp, input and deployment.</summary>
    public required string EvidenceDigest
    {
        get; init;
    }
}

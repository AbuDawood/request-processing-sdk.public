namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Guards a trusted host decision under the same local transaction as admission.</summary>
internal sealed class AdmissionAuthority
{
    /// <summary>Names the authorized environment and catalog.</summary>
    public required string ScopeId
    {
        get; init;
    }

    /// <summary>Identifies the owner of the subject namespace.</summary>
    public required string Owner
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

    /// <summary>Carries the trusted tenant qualifier or the empty sentinel for absence.</summary>
    public required string Tenant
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
}

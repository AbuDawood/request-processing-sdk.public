namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Binds an approved callback to one committed operation and a specific occurrence.</summary>
internal sealed class SignalWait
{
    /// <summary>Identifies the trusted admission catalog and environment.</summary>
    public required string ScopeId
    {
        get; init;
    }

    /// <summary>Identifies the original public run in this scope.</summary>
    public required Guid RunId
    {
        get; init;
    }

    /// <summary>Retains the exact length-prefixed UTF-8 protected reference.</summary>
    public required byte[] Reference
    {
        get; init;
    }

    /// <summary>Preserves the complete trusted wait descriptor as bounded UTF-8 JSON.</summary>
    public required byte[] Specification
    {
        get; init;
    }

    /// <summary>Bounds the lifetime of an early input from its original acceptance.</summary>
    public required long ParkingTicks
    {
        get; init;
    }

    /// <summary>Binds the association and lifetime to immutable dispatch evidence.</summary>
    public required string EvidenceDigest
    {
        get; init;
    }
}

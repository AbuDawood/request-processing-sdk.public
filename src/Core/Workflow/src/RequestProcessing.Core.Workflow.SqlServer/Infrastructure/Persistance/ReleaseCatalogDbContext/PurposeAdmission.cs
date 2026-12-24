namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Stores the immutable receipt, canonical input and configured route of one public run.</summary>
internal sealed class PurposeAdmission
{
    /// <summary>Identifies the public run across transports and retries.</summary>
    public required Guid RunId
    {
        get; init;
    }

    /// <summary>Names the authorized environment and catalog.</summary>
    public required string ScopeId
    {
        get; init;
    }

    /// <summary>Identifies a single durable case binding.</summary>
    public required Guid CaseId
    {
        get; init;
    }

    /// <summary>Names the authorized purpose within the case.</summary>
    public required string Purpose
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

    /// <summary>Identifies the trusted route, purpose and variant.</summary>
    public required string RouteId
    {
        get; init;
    }

    /// <summary>Pins the verified selection generation for this run.</summary>
    public required long Activation
    {
        get; init;
    }

    /// <summary>Pins the exact scoped route, release, manifest, provider and executable.</summary>
    public required string ConfigurationDigest
    {
        get; init;
    }

    /// <summary>Retains the original UTC acceptance instant.</summary>
    public required DateTimeOffset AcceptedUtc
    {
        get; init;
    }

    /// <summary>Preserves the canonical Start envelope including schema and codec.</summary>
    public required byte[] Input
    {
        get; init;
    }

    /// <summary>Protects the canonical input from unobserved byte changes.</summary>
    public required string InputDigest
    {
        get; init;
    }
}

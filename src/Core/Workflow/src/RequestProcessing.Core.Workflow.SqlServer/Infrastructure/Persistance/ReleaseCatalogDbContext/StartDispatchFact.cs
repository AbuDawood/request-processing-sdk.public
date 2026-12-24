namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Records one immutable authorization or verified initial checkpoint for an admitted run.</summary>
internal sealed class StartDispatchFact
{
    /// <summary>Identifies the owning admission catalog and environment.</summary>
    public required string ScopeId
    {
        get; init;
    }

    /// <summary>Identifies the run whose start was authorized or confirmed.</summary>
    public required Guid RunId
    {
        get; init;
    }

    /// <summary>Distinguishes the single authorization from its single confirmation.</summary>
    public required string Stage
    {
        get; init;
    }

    /// <summary>Retains the same opaque provider reference across worker takeovers.</summary>
    public required string Reference
    {
        get; init;
    }

    /// <summary>Identifies the attempt authorized to append this fact.</summary>
    public required Guid ClaimId
    {
        get; init;
    }

    /// <summary>Records the ownership generation at the time of this fact.</summary>
    public required long Epoch
    {
        get; init;
    }

    /// <summary>Records database UTC when the claim was checked.</summary>
    public required DateTimeOffset AtUtc
    {
        get; init;
    }

    /// <summary>Names the initial state observed on confirmation.</summary>
    public string? State
    {
        get; init;
    }

    /// <summary>Identifies the observed initial visit without storing a native instance identifier.</summary>
    public string? VisitId
    {
        get; init;
    }

    /// <summary>Identifies the committed checkpoint evidence on confirmation.</summary>
    public string? EvidenceDigest
    {
        get; init;
    }

    /// <summary>Binds this fact to its dispatch context and any preceding authorization.</summary>
    public required string FactDigest
    {
        get; init;
    }
}

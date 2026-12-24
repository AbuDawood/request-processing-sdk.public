namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Preserves the original visit selection and the subsequent disposition as separate facts.</summary>
internal sealed class SignalFact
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

    /// <summary>Identifies the original per-run input position.</summary>
    public required long Ordinal
    {
        get; init;
    }

    /// <summary>Distinguishes the reservation from the settlement.</summary>
    public required string Stage
    {
        get; init;
    }

    /// <summary>Records the selected or settled action.</summary>
    public required string Disposition
    {
        get; init;
    }

    /// <summary>Identifies the original source visit or a pending start prerequisite.</summary>
    public required string VisitId
    {
        get; init;
    }

    /// <summary>Names the source state or the pending prerequisite.</summary>
    public required string State
    {
        get; init;
    }

    /// <summary>Records database UTC at this evidence boundary.</summary>
    public required DateTimeOffset AtUtc
    {
        get; init;
    }

    /// <summary>Captures the verified linked successor only for an applied signal.</summary>
    public byte[]? Checkpoint
    {
        get; init;
    }

    /// <summary>Pins the stage to the original input and its verified evidence.</summary>
    public required string EvidenceDigest
    {
        get; init;
    }
}

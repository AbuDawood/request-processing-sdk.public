namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Retains the original ordered input and its unique settlement for reconciliation.</summary>
internal sealed class TimedInput
{
    /// <summary>Identifies the trusted catalog and environment.</summary>
    public required string ScopeId
    {
        get; init;
    }

    /// <summary>Identifies the original public run.</summary>
    public required Guid RunId
    {
        get; init;
    }

    /// <summary>Orders timer and host inputs for the run.</summary>
    public required long Ordinal
    {
        get; init;
    }

    /// <summary>Deduplicates a message within its trusted producer boundary.</summary>
    public required string InputKey
    {
        get; init;
    }

    /// <summary>Detects changed evidence under an existing message.</summary>
    public required string InputDigest
    {
        get; init;
    }

    /// <summary>Distinguishes a scheduler wake from a host fact.</summary>
    public required bool Timer
    {
        get; init;
    }

    /// <summary>Keeps the authenticated canonical input for recovery.</summary>
    public required byte[] Body
    {
        get; init;
    }

    /// <summary>Freezes acceptance time for cutoff and eligibility.</summary>
    public required DateTimeOffset AcceptedUtc
    {
        get; init;
    }

    /// <summary>Records the outcome after any required native checkpoint.</summary>
    public string? Disposition
    {
        get; set;
    }

    /// <summary>Records the settled decision and native proof when applicable.</summary>
    public byte[]? Evidence
    {
        get; set;
    }
}

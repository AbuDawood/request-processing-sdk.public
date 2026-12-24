namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Retains the winning start context and one renewable claim for its immutable pending intent.</summary>
internal sealed class StartDispatch
{
    /// <summary>Identifies the admission catalog and environment.</summary>
    public required string ScopeId
    {
        get; init;
    }

    /// <summary>Identifies the admitted run independently of its current worker.</summary>
    public required Guid RunId
    {
        get; init;
    }

    /// <summary>Preserves the approved start correlation through delivery and recovery.</summary>
    public required string Correlation
    {
        get; init;
    }

    /// <summary>Identifies the original submission as the immediate cause of dispatch.</summary>
    public required Guid Occurrence
    {
        get; init;
    }

    /// <summary>Retains the verified upstream parent of the original submission, if present.</summary>
    public string? Cause
    {
        get; init;
    }

    /// <summary>Preserves the tenant qualifier used for membership at admission.</summary>
    public string? Tenant
    {
        get; init;
    }

    /// <summary>Preserves the workload qualifier chosen by the original rule.</summary>
    public string? Workload
    {
        get; init;
    }

    /// <summary>Binds the immutable origin to the original admission evidence.</summary>
    public required string EvidenceDigest
    {
        get; init;
    }

    /// <summary>Names the current worker attempt, absent when no claim is held.</summary>
    public Guid? ClaimId
    {
        get; set;
    }

    /// <summary>Counts acquisitions monotonically, including after release or expiry.</summary>
    public long Epoch
    {
        get; set;
    }

    /// <summary>Limits the current claim according to the database UTC clock.</summary>
    public DateTimeOffset? LeaseUntilUtc
    {
        get; set;
    }
}

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Serializes acceptance and delivery of ordered inputs independently of the start claim.</summary>
internal sealed class SignalWork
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

    /// <summary>Identifies the group pinned at admission.</summary>
    public required string GroupId
    {
        get; init;
    }

    /// <summary>Identifies the exact admitted group generation.</summary>
    public required long Generation
    {
        get; init;
    }

    /// <summary>Limits discovery to the installed activation.</summary>
    public required string ConfigurationDigest
    {
        get; init;
    }

    /// <summary>Counts the original facts accepted under the run lock.</summary>
    public long LastOrdinal
    {
        get; set;
    }

    /// <summary>Marks the contiguous prefix with a committed disposition.</summary>
    public long SettledOrdinal
    {
        get; set;
    }

    /// <summary>Indexes the next due inspection or lease expiry, absent for a drained run.</summary>
    public DateTimeOffset? WakeUtc
    {
        get; set;
    }

    /// <summary>Identifies the current delivery attempt, absent while unowned.</summary>
    public Guid? ClaimId
    {
        get; set;
    }

    /// <summary>Fences prior attempts even after an explicit release.</summary>
    public long Epoch
    {
        get; set;
    }

    /// <summary>Limits the current claim by the SQL clock.</summary>
    public DateTimeOffset? LeaseUntilUtc
    {
        get; set;
    }
}

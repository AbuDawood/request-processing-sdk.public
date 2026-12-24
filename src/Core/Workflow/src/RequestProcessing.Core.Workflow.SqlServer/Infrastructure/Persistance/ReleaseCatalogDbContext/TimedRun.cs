namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Orders accepted task facts and fences confirmation of one native successor.</summary>
internal sealed class TimedRun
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

    /// <summary>Identifies the original execution group.</summary>
    public required string GroupId
    {
        get; init;
    }

    /// <summary>Pins the original placement generation.</summary>
    public required long Generation
    {
        get; init;
    }

    /// <summary>Identifies the approved route and executable.</summary>
    public required string ConfigurationDigest
    {
        get; init;
    }

    /// <summary>Preserves the confirmed activation and all unresolved authority.</summary>
    public required byte[] Snapshot
    {
        get; set;
    }

    /// <summary>Checks the serialized state including its original plan.</summary>
    public required string SnapshotDigest
    {
        get; set;
    }

    /// <summary>Counts accepted inputs including wakes.</summary>
    public long LastOrdinal
    {
        get; set;
    }

    /// <summary>Names the last input with a final disposition.</summary>
    public long SettledOrdinal
    {
        get; set;
    }

    /// <summary>Increases on every claim and takeover.</summary>
    public long Epoch
    {
        get; set;
    }

    /// <summary>Identifies the worker allowed to commit the current head.</summary>
    public Guid? ClaimId
    {
        get; set;
    }

    /// <summary>Limits the claim against the catalog clock.</summary>
    public DateTimeOffset? LeaseUntilUtc
    {
        get; set;
    }
}

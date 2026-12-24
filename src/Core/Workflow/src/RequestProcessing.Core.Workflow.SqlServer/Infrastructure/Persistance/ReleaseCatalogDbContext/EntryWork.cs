namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Keeps one direct invocation obligation for the initial committed request visit.</summary>
internal sealed class EntryWork
{
    /// <summary>Identifies the original admission scope.</summary>
    public required string ScopeId
    {
        get; init;
    }

    /// <summary>Identifies the admitted public run.</summary>
    public required Guid RunId
    {
        get; init;
    }

    /// <summary>Requires the confirmed A5 fact before any intent can exist.</summary>
    public required string StartStage
    {
        get; init;
    }

    /// <summary>Pins the original length-prefixed callback reference.</summary>
    public required byte[] Reference
    {
        get; init;
    }

    /// <summary>Identifies the placement already committed for the case.</summary>
    public required string GroupId
    {
        get; init;
    }

    /// <summary>Identifies the admitted placement generation.</summary>
    public required long Generation
    {
        get; init;
    }

    /// <summary>Pins the historical activation used for indexed discovery.</summary>
    public required string ConfigurationDigest
    {
        get; init;
    }

    /// <summary>Identifies the scoped request site and visit independently of input.</summary>
    public required string Operation
    {
        get; init;
    }

    /// <summary>Names the stable idempotency key for this owner namespace.</summary>
    public required string OwnerKey
    {
        get; init;
    }

    /// <summary>Retains the original typed operation envelope.</summary>
    public required byte[] Input
    {
        get; init;
    }

    /// <summary>Detects a changed canonical argument under the same operation.</summary>
    public required string InputDigest
    {
        get; init;
    }

    /// <summary>Pins the installed direct binding and its policy.</summary>
    public required string BindingDigest
    {
        get; init;
    }

    /// <summary>Records the SQL clock at installation of the obligation.</summary>
    public required DateTimeOffset RegisteredUtc
    {
        get; init;
    }

    /// <summary>Binds the protected wait, original input and deployment to the confirmed fact.</summary>
    public required string EvidenceDigest
    {
        get; init;
    }

    /// <summary>Indexes pending work or the next claim expiry.</summary>
    public DateTimeOffset? WakeUtc
    {
        get; set;
    }

    /// <summary>Identifies the current worker attempt while owned.</summary>
    public Guid? ClaimId
    {
        get; set;
    }

    /// <summary>Fences earlier ownership independently of the assigned group.</summary>
    public long Epoch
    {
        get; set;
    }

    /// <summary>Limits ownership by the catalog clock.</summary>
    public DateTimeOffset? LeaseUntilUtc
    {
        get; set;
    }
}

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Preserves the first canonical terminal fact and its original acceptance receipt.</summary>
internal sealed class SignalInput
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

    /// <summary>Retains the exact length-prefixed UTF-8 protected reference.</summary>
    public required byte[] Reference
    {
        get; init;
    }

    /// <summary>Names the authenticated source of the terminal result.</summary>
    public required string Producer
    {
        get; init;
    }

    /// <summary>Names the authenticated message within this scope and producer.</summary>
    public required string MessageId
    {
        get; init;
    }

    /// <summary>Identifies the first authorized caller.</summary>
    public required string Actor
    {
        get; init;
    }

    /// <summary>Records the permission revision protected through acceptance.</summary>
    public required long PermissionRevision
    {
        get; init;
    }

    /// <summary>Identifies the terminal operation independently of its transport aliases.</summary>
    public required byte[] Operation
    {
        get; init;
    }

    /// <summary>Retains the original canonical typed result.</summary>
    public required byte[] Result
    {
        get; init;
    }

    /// <summary>Pins the semantic wait and body independently of delivery metadata.</summary>
    public required string InputDigest
    {
        get; init;
    }

    /// <summary>Records the original database UTC acceptance time.</summary>
    public required DateTimeOffset AcceptedUtc
    {
        get; init;
    }

    /// <summary>Retains the initial receipt even after the provider moves.</summary>
    public required string Disposition
    {
        get; init;
    }

    /// <summary>Ends early parking, absent for an established wait.</summary>
    public DateTimeOffset? ExpiresUtc
    {
        get; init;
    }

    /// <summary>Binds the accepted ordinal, permission and canonical result to the wait.</summary>
    public required string EvidenceDigest
    {
        get; init;
    }
}

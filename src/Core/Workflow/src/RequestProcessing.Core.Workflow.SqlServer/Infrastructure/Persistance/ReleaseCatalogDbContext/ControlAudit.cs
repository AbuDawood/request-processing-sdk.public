namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>One append-only restricted observation of an operational command.</summary>
internal sealed class ControlAudit
{
    /// <summary>Catalog and environment that own the run.</summary>
    public required string ScopeId
    {
        get;
        init;
    }

    /// <summary>Public run identifier.</summary>
    public Guid RunId
    {
        get;
        init;
    }

    /// <summary>Command whose result this row describes.</summary>
    public Guid CommandId
    {
        get;
        init;
    }

    /// <summary>Control revision independent of claim epochs.</summary>
    public long Revision
    {
        get;
        init;
    }

    /// <summary>Last allocated hold generation.</summary>
    public long Generation
    {
        get;
        init;
    }

    /// <summary>Active hold identifier, absent when enabled.</summary>
    public Guid? HoldId
    {
        get;
        init;
    }

    /// <summary>Committed admission and progress gate.</summary>
    public required string Stage
    {
        get;
        init;
    }

    /// <summary>Database order within the serialized run history.</summary>
    public long Id
    {
        get;
        init;
    }

    /// <summary>Opaque host principal at the point of decision.</summary>
    public required string Actor
    {
        get;
        init;
    }

    /// <summary>Requested operational capability.</summary>
    public required string Action
    {
        get;
        init;
    }

    /// <summary>Safe host reason code.</summary>
    public required string Reason
    {
        get;
        init;
    }

    /// <summary>Request, confirmation, outcome or protected rejection.</summary>
    public required string Phase
    {
        get;
        init;
    }

    /// <summary>Observed outcome for this command.</summary>
    public required string Disposition
    {
        get;
        init;
    }

    /// <summary>Hash of the complete authenticated command.</summary>
    public required string Intent
    {
        get;
        init;
    }

    /// <summary>Digest of the worker installation used to decide.</summary>
    public required string Configuration
    {
        get;
        init;
    }

    /// <summary>Original public correlation where available.</summary>
    public string? Correlation
    {
        get;
        init;
    }

    /// <summary>Revision supplied at submission.</summary>
    public long ExpectedRevision
    {
        get;
        init;
    }

    /// <summary>Generation presented by the caller.</summary>
    public long ExpectedGeneration
    {
        get;
        init;
    }

    /// <summary>Hold presented for release.</summary>
    public Guid? ExpectedHold
    {
        get;
        init;
    }

    /// <summary>Gate before the observation.</summary>
    public required string PriorStage
    {
        get;
        init;
    }

    /// <summary>Hash of the named logical operation, where supplied.</summary>
    public string? OperationDigest
    {
        get;
        init;
    }

    /// <summary>Expected last operation fact.</summary>
    public long? JournalSequence
    {
        get;
        init;
    }

    /// <summary>Digest of the verified checkpoint and input position.</summary>
    public string? Evidence
    {
        get;
        init;
    }

    /// <summary>Observation on the catalog clock.</summary>
    public DateTimeOffset AtUtc
    {
        get;
        init;
    }
}

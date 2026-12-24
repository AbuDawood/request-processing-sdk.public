namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Records immutable claim, send authorization and lookup decisions in the original operation scope.</summary>
internal sealed class EntryFact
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

    /// <summary>Names the worker generation that made this decision.</summary>
    public required long Epoch
    {
        get; init;
    }

    /// <summary>Distinguishes a claim, the single authorization and a receipt probe.</summary>
    public required string Stage
    {
        get; init;
    }

    /// <summary>Numbers probes across ownership changes and is zero for other stages.</summary>
    public required int Sequence
    {
        get; init;
    }

    /// <summary>Records the exact lease responsible for this decision.</summary>
    public required Guid ClaimId
    {
        get; init;
    }

    /// <summary>Records SQL time at this authorization boundary.</summary>
    public required DateTimeOffset AtUtc
    {
        get; init;
    }

    /// <summary>Binds the stage, owner and time to the immutable operation.</summary>
    public required string FactDigest
    {
        get; init;
    }
}

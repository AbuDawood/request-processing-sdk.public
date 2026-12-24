namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Captures one host obligation in the transaction that proves its eligibility.</summary>
internal sealed class TimedIntent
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

    /// <summary>Deduplicates a single obligation independently of delivery attempts.</summary>
    public required string Operation
    {
        get; init;
    }

    /// <summary>References its source input or zero for the initial visit.</summary>
    public required long Ordinal
    {
        get; init;
    }

    /// <summary>Names the checked capability slot.</summary>
    public required string Slot
    {
        get; init;
    }

    /// <summary>Links the obligation to its source visit.</summary>
    public required string VisitId
    {
        get; init;
    }

    /// <summary>Identifies the task activation that authorized the request.</summary>
    public required int Activation
    {
        get; init;
    }

    /// <summary>Records the expected revision of the task or assignment.</summary>
    public required long Revision
    {
        get; init;
    }

    /// <summary>Records the original catalog commit time.</summary>
    public required DateTimeOffset CreatedUtc
    {
        get; init;
    }
}

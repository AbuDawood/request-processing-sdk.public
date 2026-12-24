namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Keeps the original clock of one enabled timer through recovery and retirement.</summary>
internal sealed class TimedWait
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

    /// <summary>Identifies the native source occurrence.</summary>
    public required string VisitId
    {
        get; init;
    }

    /// <summary>Names the enabled timer under ordinal comparison.</summary>
    public required string Name
    {
        get; init;
    }

    /// <summary>Pins the release clock and calendar revision.</summary>
    public required string RuleDigest
    {
        get; init;
    }

    /// <summary>Preserves the trusted instant used to compute the due time.</summary>
    public required DateTimeOffset AnchorUtc
    {
        get; init;
    }

    /// <summary>Records the original deadline without a restart offset.</summary>
    public required DateTimeOffset DueUtc
    {
        get; init;
    }

    /// <summary>Names the one accepted wake for this wait.</summary>
    public long? EnqueuedOrdinal
    {
        get; set;
    }

    /// <summary>Records consumption, cancellation or departure from the visit.</summary>
    public DateTimeOffset? RetiredUtc
    {
        get; set;
    }
}

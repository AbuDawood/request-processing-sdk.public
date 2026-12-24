namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Records a one-way transition for an immutable publication without altering the release.</summary>
internal sealed class ReleaseLifecycle
{
    /// <summary>Identifies the trusted environment and catalog.</summary>
    public required string ScopeId
    {
        get; init;
    }

    /// <summary>Names the release family in ordinal form.</summary>
    public required string ReleaseId
    {
        get; init;
    }

    /// <summary>Identifies the positive publication version independently of edits.</summary>
    public required int ReleaseVersion
    {
        get; init;
    }

    /// <summary>Identifies reviewed publication, retirement or archive.</summary>
    public required string Stage
    {
        get; init;
    }

    /// <summary>Links a reviewed publication to its exact saved edit.</summary>
    public long? DraftRevision
    {
        get; init;
    }

    /// <summary>Binds the decision to the checked release plan.</summary>
    public required string PlanDigest
    {
        get; init;
    }

    /// <summary>Names the approved bundle for a reviewed publication.</summary>
    public string? ReviewDigest
    {
        get; init;
    }

    /// <summary>Pins the evidence of complete drain for an archive.</summary>
    public string? CoverageDigest
    {
        get; init;
    }

    /// <summary>Deduplicates the original command in this catalog.</summary>
    public required Guid ChangeId
    {
        get; init;
    }

    /// <summary>Identifies the authenticated caller who made the change.</summary>
    public required string Actor
    {
        get; init;
    }

    /// <summary>Preserves the justification supplied for the change.</summary>
    public required string Reason
    {
        get; init;
    }

    /// <summary>Records when the change committed in UTC.</summary>
    public required DateTimeOffset AtUtc
    {
        get; init;
    }
}

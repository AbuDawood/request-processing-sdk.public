namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Retains one immutable draft edit, including incomplete source.</summary>
internal sealed class DraftRevision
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

    /// <summary>Orders successful saves under the same release key.</summary>
    public required long Revision
    {
        get; init;
    }

    /// <summary>Records the declared JSON or YAML syntax.</summary>
    public required string Format
    {
        get; init;
    }

    /// <summary>Preserves the original source even when it cannot compile.</summary>
    public required string Source
    {
        get; init;
    }

    /// <summary>Identifies the exact UTF-8 source bytes.</summary>
    public required string SourceDigest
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

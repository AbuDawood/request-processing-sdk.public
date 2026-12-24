namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>First accepted source and linked graph within the SQL adapter.</summary>
internal sealed class PublishedArtifact
{
    /// <summary>Ordinal environment and catalog coordinates.</summary>
    public required string ScopeId
    {
        get; init;
    }

    /// <summary>Public release family.</summary>
    public required string ReleaseId
    {
        get; init;
    }

    /// <summary>Positive public revision.</summary>
    public required int ReleaseVersion
    {
        get; init;
    }

    /// <summary>Machine family.</summary>
    public required string MachineId
    {
        get; init;
    }

    /// <summary>Exact machine revision.</summary>
    public required int MachineVersion
    {
        get; init;
    }

    /// <summary>Lowercase compiler digest.</summary>
    public required string Digest
    {
        get; init;
    }

    /// <summary>Original authored text.</summary>
    public required string Source
    {
        get; init;
    }

    /// <summary>Exact submitted syntax.</summary>
    public required string Format
    {
        get; init;
    }

    /// <summary>Integrity check of original text.</summary>
    public required string SourceDigest
    {
        get; init;
    }

    /// <summary>Storage encoding version.</summary>
    public required int Reader
    {
        get; init;
    }

    /// <summary>Normalized linked plan.</summary>
    public required string Graph
    {
        get; init;
    }

    /// <summary>Authenticated publisher.</summary>
    public required string Publisher
    {
        get; init;
    }

    /// <summary>Justification from the trusted caller.</summary>
    public required string Reason
    {
        get; init;
    }

    /// <summary>Trusted UTC time.</summary>
    public required DateTimeOffset AtUtc
    {
        get; init;
    }
}

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Immutable transition and its audit evidence within the SQL adapter.</summary>
internal sealed class SelectionChange
{
    /// <summary>Ordinal environment and catalog coordinates.</summary>
    public required string ScopeId
    {
        get; init;
    }

    /// <summary>Ordinal request, purpose and variant coordinates.</summary>
    public required string RouteId
    {
        get; init;
    }

    /// <summary>Committed selection generation.</summary>
    public required long Generation
    {
        get; init;
    }

    /// <summary>Stable identifier scoped to this route.</summary>
    public required Guid ChangeId
    {
        get; init;
    }

    /// <summary>Identifies the bound evidence or remains null for a release-only selection.</summary>
    public string? ConfigurationDigest
    {
        get; init;
    }

    /// <summary>Previous family, absent for initial selection.</summary>
    public required string? PreviousId
    {
        get; init;
    }

    /// <summary>Previous revision, absent for initial selection.</summary>
    public required int? PreviousVersion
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

    /// <summary>Operator responsible for the transition.</summary>
    public required string Actor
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

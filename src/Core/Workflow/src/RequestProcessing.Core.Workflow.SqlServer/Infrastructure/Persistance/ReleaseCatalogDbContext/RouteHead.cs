namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Current route selection within the SQL adapter.</summary>
internal sealed class RouteHead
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
        get; set;
    }

    /// <summary>Public release family.</summary>
    public required string ReleaseId
    {
        get; set;
    }

    /// <summary>Positive public revision.</summary>
    public required int ReleaseVersion
    {
        get; set;
    }
}

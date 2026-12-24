namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Relates a producer-scoped message identity to exactly one original receipt.</summary>
internal sealed class SignalMessage
{
    /// <summary>Identifies the trusted admission catalog and environment.</summary>
    public required string ScopeId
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
}

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Associates the original command or an equivalent alias with one admission.</summary>
internal sealed class CommandReceipt
{
    /// <summary>Names the authorized environment and catalog.</summary>
    public required string ScopeId
    {
        get; init;
    }

    /// <summary>Names the authenticated command producer.</summary>
    public required string Producer
    {
        get; init;
    }

    /// <summary>Stores the length-prefixed strict UTF-8 start key.</summary>
    public required byte[] CommandKey
    {
        get; init;
    }

    /// <summary>Identifies the public run across transports and retries.</summary>
    public required Guid RunId
    {
        get; init;
    }
}

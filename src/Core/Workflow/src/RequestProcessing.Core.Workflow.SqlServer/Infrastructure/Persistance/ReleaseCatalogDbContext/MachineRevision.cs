namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Immutable graph revision within the SQL adapter.</summary>
internal sealed class MachineRevision
{
    /// <summary>Ordinal environment and catalog coordinates.</summary>
    public required string ScopeId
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
}

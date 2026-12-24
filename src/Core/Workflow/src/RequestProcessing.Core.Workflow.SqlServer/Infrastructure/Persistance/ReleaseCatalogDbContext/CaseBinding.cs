namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Freezes the first placement for a single stable subject.</summary>
internal sealed class CaseBinding
{
    /// <summary>Identifies a single durable case binding.</summary>
    public required Guid CaseId
    {
        get; init;
    }

    /// <summary>Names the authorized environment and catalog.</summary>
    public required string ScopeId
    {
        get; init;
    }

    /// <summary>Identifies the owner of the subject namespace.</summary>
    public required string Owner
    {
        get; init;
    }

    /// <summary>Distinguishes owners’ reused subject identifiers or is empty when unqualified.</summary>
    public required string SubjectNamespace
    {
        get; init;
    }

    /// <summary>Stores length-prefixed strict UTF-8 subject bytes.</summary>
    public required byte[] Subject
    {
        get; init;
    }

    /// <summary>Names the scoped logical placement group.</summary>
    public required string GroupId
    {
        get; init;
    }

    /// <summary>Identifies the immutable generation within this group.</summary>
    public required long Generation
    {
        get; init;
    }

    /// <summary>Identifies the mapping revision that selected this group.</summary>
    public required long PolicyRevision
    {
        get; init;
    }
}

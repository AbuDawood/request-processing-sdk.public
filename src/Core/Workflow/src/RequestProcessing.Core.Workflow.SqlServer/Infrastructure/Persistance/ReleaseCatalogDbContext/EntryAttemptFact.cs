namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Preserves one immutable dispatch or reconciliation observation under the original entry.</summary>
internal sealed class EntryAttemptFact
{
    /// <summary>Identifies the original admission scope.</summary>
    public required string ScopeId
    {
        get; init;
    }

    /// <summary>Identifies the public run and its single entry operation.</summary>
    public required Guid RunId
    {
        get; init;
    }

    /// <summary>Orders immutable facts across claims, attempts and probes.</summary>
    public required int Sequence
    {
        get; init;
    }

    /// <summary>Links the fact to its authorizing ownership generation.</summary>
    public required long Epoch
    {
        get; init;
    }

    /// <summary>Numbers invocations from the original authorization, starting at one.</summary>
    public required int Attempt
    {
        get; init;
    }

    /// <summary>Identifies the invocation, retained across its receipt lookups.</summary>
    public required Guid AttemptId
    {
        get; init;
    }

    /// <summary>Links an independent look-up reservation, or zero for a direct invocation.</summary>
    public required int Probe
    {
        get; init;
    }

    /// <summary>Classifies the reservation, decision, probe, resolution or conflict.</summary>
    public required string Stage
    {
        get; init;
    }

    /// <summary>Records the bounded policy reason without provider text.</summary>
    public required string Code
    {
        get; init;
    }

    /// <summary>Records the SQL Server instant of this observation.</summary>
    public required DateTimeOffset AtUtc
    {
        get; init;
    }

    /// <summary>Freezes the selected retry instant when the decision schedules work.</summary>
    public DateTimeOffset? DueUtc
    {
        get; init;
    }

    /// <summary>Identifies the canonical accepted or conflicting response, when present.</summary>
    public string? EvidenceDigest
    {
        get; init;
    }

    /// <summary>Seals the fact against the original entry and preceding evidence.</summary>
    public required string FactDigest
    {
        get; init;
    }
}

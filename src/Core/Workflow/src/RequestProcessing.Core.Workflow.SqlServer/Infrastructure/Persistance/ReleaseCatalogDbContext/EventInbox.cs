namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Preserves the accepted bytes and append-only processing decisions in the receiver database.</summary>
internal sealed class EventInbox
{
    /// <summary>Names the trusted CloudEvents producer.</summary>
    public required string Source
    {
        get; init;
    }

    /// <summary>Identifies the public event scope.</summary>
    public required string Scope
    {
        get; init;
    }

    /// <summary>Names the stable logical subscriber.</summary>
    public required string SubscriptionId
    {
        get; init;
    }

    /// <summary>Selects the immutable subscription revision.</summary>
    public required long Generation
    {
        get; init;
    }

    /// <summary>Verifies the receiver policy at the time of acceptance.</summary>
    public required string SubscriptionDigest
    {
        get; init;
    }

    /// <summary>Identifies a single event within the producer.</summary>
    public required string EventId
    {
        get; init;
    }

    /// <summary>Orders observations of this event, starting at one.</summary>
    public required int Sequence
    {
        get; init;
    }

    /// <summary>Names the opaque projection key.</summary>
    public required string Subject
    {
        get; init;
    }

    /// <summary>Orders the complete snapshots for this subject.</summary>
    public required long Revision
    {
        get; init;
    }

    /// <summary>Classifies this receipt or decision.</summary>
    public required string Stage
    {
        get; init;
    }

    /// <summary>Counts attempts in the current processing budget.</summary>
    public required int Attempt
    {
        get; init;
    }

    /// <summary>Records when the decision was made.</summary>
    public required DateTimeOffset AtUtc
    {
        get; init;
    }

    /// <summary>Records a bounded operator reason code for redrive.</summary>
    public string? Reason
    {
        get; init;
    }

    /// <summary>Retains the locally projected state for each winning revision.</summary>
    public string? State
    {
        get; init;
    }

    /// <summary>Identifies the canonical structured event bytes.</summary>
    public required string Digest
    {
        get; init;
    }

    /// <summary>Retains the original approved event on the first receipt only.</summary>
    public byte[]? Body
    {
        get; init;
    }
}

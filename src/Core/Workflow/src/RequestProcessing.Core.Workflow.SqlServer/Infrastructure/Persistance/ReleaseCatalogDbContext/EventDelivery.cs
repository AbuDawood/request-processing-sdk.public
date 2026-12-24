namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Binds an outgoing obligation to one committed event and recipient policy.</summary>
internal sealed class EventDelivery
{
    /// <summary>Identifies the logical handoff across transport retries.</summary>
    public required Guid DeliveryId
    {
        get; init;
    }

    /// <summary>Names the trusted CloudEvents producer.</summary>
    public required string Source
    {
        get; init;
    }

    /// <summary>Identifies a single event within the producer.</summary>
    public required string EventId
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

    /// <summary>Records the atomic handoff to the transport outbox.</summary>
    public DateTimeOffset? StagedUtc
    {
        get; set;
    }
}

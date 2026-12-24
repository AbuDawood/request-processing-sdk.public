namespace RequestProcessing.Core.Messaging;

/// <summary>Stages messages on one caller-owned transaction. The owner must roll back on failure.</summary>
public interface IEnlistedOutbox
{
    /// <summary>Gets the explicitly configured unit of work for this sender.</summary>
    string Unit
    {
        get;
    }

    /// <summary>Enlists a message without committing or delivering it.</summary>
    /// <param name="message">Detached application message.</param>
    /// <param name="cancellationToken">Requests cancellation while staging.</param>
    /// <returns>Completes after staging. The relay may deliver only after a successful commit.</returns>
    Task StageAsync(DurableMessage message, CancellationToken cancellationToken = default);
}

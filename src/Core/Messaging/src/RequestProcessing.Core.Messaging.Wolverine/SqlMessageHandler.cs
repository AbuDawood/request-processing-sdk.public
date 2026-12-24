using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace RequestProcessing.Core.Messaging.Wolverine;

/// <summary>Accepts only deliveries from the assigned durable listener before invoking the trusted application reader.</summary>
/// <param name="route">Installed queue identity.</param>
/// <param name="receive">Completes only after the application has accepted or recovered the original receipt.</param>
internal sealed class SqlMessageHandler(SqlMessageRoute route, Func<DurableMessage, CancellationToken, Task> receive)
    : MessageHandler<DurableMessage>
{
    /// <summary>Checks the delivery identity independently of the business key and awaits durable acceptance.</summary>
    /// <param name="message">Original detached application message.</param>
    /// <param name="context">Wolverine's current delivery.</param>
    /// <param name="cancellation">Listener cancellation.</param>
    /// <returns>Completion lets Wolverine mark the durable inbox entry as handled.</returns>
    protected override Task HandleAsync(DurableMessage message, MessageContext context, CancellationToken cancellation)
    {
        var envelope = context.Envelope;
        if (envelope == null || envelope.Id == Guid.Empty || envelope.Id == message.Id ||
            envelope.Destination != route.Destination || envelope.CorrelationId != message.Correlation ||
            !envelope.TryGetHeader("causation-id", out var cause) || cause != message.Cause ||
            envelope.AckRequested || envelope.ReplyRequested != null ||
            envelope.TenantId != null || envelope.UserName != null)
        {
            throw new InvalidOperationException("Invalid durable message delivery.");
        }
        cancellation.ThrowIfCancellationRequested();
        return receive(message, cancellation);
    }
}

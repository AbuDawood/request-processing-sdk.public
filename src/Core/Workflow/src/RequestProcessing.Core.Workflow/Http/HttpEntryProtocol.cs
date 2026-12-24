using System.Net;
using System.Text.Json;
using System.Transactions;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Http;

/// <summary>Checks direct HTTP eligibility and matches authenticated terminal evidence to one invocation.</summary>
/// <typeparam name="TResult">Original result type selected by the approved binding.</typeparam>
internal sealed class HttpEntryProtocol<TResult>
{
    private readonly EntryBindingDescriptor _descriptor;
    private readonly OwnerHttpTransport _transport;
    private readonly WorkflowDataContract<TResult> _reader;

    /// <summary>Restricts delivery to the single qualified direct outcome and independent lookup.</summary>
    /// <param name="descriptor">Approved declaration with checked key protection and attempt limits.</param>
    /// <param name="transport">Single-use owner transport.</param>
    internal HttpEntryProtocol(EntryBindingDescriptor descriptor, OwnerHttpTransport transport)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(transport);
        var delivery = descriptor.Delivery;
        if (descriptor.HasSenderUnit || delivery.Kind != "direct" ||
            delivery.Transactions is not [{ Mode: "noEnlistment", Unit: null }] ||
            descriptor.Evidence.ReceiptQuery is not { } query || descriptor.Evidence.ResultEvent != null ||
            EntryRegistration.Alias(query) == EntryRegistration.Alias(delivery.Connector))
        {
            throw new BindingFailure("unsupported-execution", "/delivery");
        }
        if (descriptor.Contract.Outcomes.Count != 1 ||
            descriptor.Contract.Outcomes.Values.Single() is not WorkflowDataContract<TResult> reader)
        {
            throw new BindingFailure("contract-mismatch", "/result");
        }
        _descriptor = descriptor;
        _transport = transport;
        _reader = reader;
    }

    /// <summary>Checks the authorized role and key, then accepts only the original owner's verified evidence.</summary>
    /// <param name="context">Current authorization or probe.</param>
    /// <param name="body">Original canonical argument for a mutation, null for a receipt lookup.</param>
    /// <param name="token">Cooperative deadline for this delivery.</param>
    /// <returns>Verified receipt or null when the owner has not returned a terminal result.</returns>
    internal async Task<LocalEntryReceipt<TResult>?> SendAsync(LocalEntryInvocation context, byte[]? body, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (context.Binding != _descriptor.Reference || context.IsLookup != (body == null) || Transaction.Current != null ||
            context.Key != LocalEntryIntent.OwnerKey(context.OperationId, _descriptor))
        {
            throw new ReleaseFailure("entry-conflict");
        }
        context.Observe();
        var response = await _transport.SendAsync(context, body, token);
        token.ThrowIfCancellationRequested();
        return response.Status switch
        {
            HttpStatusCode.OK => Read(context, response.Body),
            HttpStatusCode.Accepted or HttpStatusCode.NotFound => null,
            _ => throw new ReleaseFailure("entry-blocked")
        };
    }

    private LocalEntryReceipt<TResult> Read(LocalEntryInvocation context, byte[] body)
    {
        var evidence = _descriptor.Evidence;
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 1 });
            var root = document.RootElement;
            string Field(string name) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()! : throw new ReleaseFailure("entry-conflict");

            // Seven required names and exactly seven members also exclude duplicates and extra fields.
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 7 ||
                Field("operation") != context.OperationId || Field("key") != context.Key ||
                Field("inputDigest") != context.InputDigest || Field("correlation") != context.CorrelationId ||
                Field("authority") != EntryRegistration.Alias(evidence.Authority) ||
                Field("producer") != EntryRegistration.Alias(evidence.Producer))
            {
                throw new ReleaseFailure("entry-conflict");
            }
            var encoded = Field("result");
            var bytes = Convert.FromBase64String(encoded);
            var result = WorkflowDataCodec.Decode(bytes, _reader);
            if (result.Outcome != _descriptor.Contract.Outcomes.Keys.Single() || encoded != Convert.ToBase64String(result.ToArray()))
            {
                throw new ReleaseFailure("entry-conflict");
            }
            return new(context.OperationId, context.Key, context.InputDigest, evidence.Authority,
                evidence.Producer, context.CorrelationId, new OperationResult<TResult>(result));
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or WorkflowDataException)
        {
            throw new ReleaseFailure("entry-conflict");
        }
    }
}

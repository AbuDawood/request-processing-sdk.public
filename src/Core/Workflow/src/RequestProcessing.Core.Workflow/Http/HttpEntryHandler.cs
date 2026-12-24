using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Http;

/// <summary>Submits one authorized direct operation using its original canonical argument.</summary>
/// <typeparam name="TInput">Installed argument type.</typeparam>
/// <typeparam name="TResult">Installed terminal result type.</typeparam>
public sealed class HttpEntryHandler<TInput, TResult> : ILocalEntryHandler<TInput, TResult>
{
    private readonly WorkflowDataContract<TInput> _input;
    private readonly HttpEntryProtocol<TResult> _protocol;

    /// <summary>Checks the installed entry declaration before resolving a send.</summary>
    /// <param name="descriptor">Approved direct descriptor from the host registry.</param>
    /// <param name="transport">Guarded connection to the authenticated owner.</param>
    public HttpEntryHandler(EntryBindingDescriptor descriptor, OwnerHttpTransport transport)
    {
        _protocol = new HttpEntryProtocol<TResult>(descriptor, transport);
        _input = descriptor.Contract.Input as WorkflowDataContract<TInput>
            ?? throw new BindingFailure("contract-mismatch", "/handler");
        Handler = descriptor.Delivery.Handler;
        Connector = descriptor.Delivery.Connector;
    }

    /// <summary>Identifies the pinned capability handler.</summary>
    public CapabilityRef Handler
    {
        get;
    }

    /// <summary>Identifies the pinned HTTP sender.</summary>
    public CapabilityRef Connector
    {
        get;
    }

    /// <summary>Checks the typed input against its original commitment before issuing one POST.</summary>
    /// <param name="context">Committed mutation authorization and stable owner key.</param>
    /// <param name="input">Original typed argument.</param>
    /// <param name="cancellationToken">Deadline for this send only.</param>
    /// <returns>Verified owner receipt or null while unresolved.</returns>
    public Task<LocalEntryReceipt<TResult>?> InvokeAsync(LocalEntryInvocation context, TInput input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        WorkflowPayload<TInput> payload;
        try
        {
            payload = _input.Capture(input);
        }
        catch (WorkflowDataException)
        {
            throw new ReleaseFailure("entry-conflict");
        }
        if (payload.Digest != context.InputDigest)
        {
            throw new ReleaseFailure("entry-conflict");
        }
        return _protocol.SendAsync(context, payload.ToArray(), cancellationToken);
    }
}

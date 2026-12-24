using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Operations;

namespace RequestProcessing.Core.Workflow.Http;

/// <summary>Looks up original owner evidence independently of the mutation sender.</summary>
/// <typeparam name="TResult">Installed terminal result type.</typeparam>
public sealed class HttpReceiptQuery<TResult> : ILocalReceiptQuery<TResult>
{
    private readonly HttpEntryProtocol<TResult> _protocol;

    /// <summary>Requires the separately registered receipt reader for this direct binding.</summary>
    /// <param name="descriptor">Approved direct descriptor from the host registry.</param>
    /// <param name="transport">Guarded connection to the authenticated owner.</param>
    public HttpReceiptQuery(EntryBindingDescriptor descriptor, OwnerHttpTransport transport)
    {
        _protocol = new HttpEntryProtocol<TResult>(descriptor, transport);
        Reader = descriptor.Evidence.ReceiptQuery!;
    }

    /// <summary>Identifies the independent read-only operation.</summary>
    public CapabilityRef Reader
    {
        get;
    }

    /// <summary>Issues one GET under a committed lookup right without resending the argument.</summary>
    /// <param name="context">Original key and fresh investigation delivery.</param>
    /// <param name="cancellationToken">Deadline for this lookup only.</param>
    /// <returns>Verified original receipt or null for missing or pending evidence.</returns>
    public Task<LocalEntryReceipt<TResult>?> LookupAsync(LocalEntryInvocation context, CancellationToken cancellationToken) =>
        _protocol.SendAsync(context, null, cancellationToken);
}

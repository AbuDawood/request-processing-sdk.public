using System.Net;
using System.Runtime.CompilerServices;
using System.Transactions;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Http;

/// <summary>Returns only the original bounded owner response without retaining headers or credentials.</summary>
/// <param name="Status">Authenticated status, including pending and absent.</param>
/// <param name="Body">Detached JSON evidence on success or an empty array otherwise.</param>
internal sealed record OwnerHttpResponse(HttpStatusCode Status, byte[] Body);

/// <summary>Runs the SDK or a trusted application pipeline over one guarded owner exchange per delivery.</summary>
public sealed class OwnerHttpTransport
{
    private static readonly ConditionalWeakTable<LocalEntryInvocation, object> Used = new();
    private readonly OwnerHttpDestination _destination;
    private readonly Func<HttpMessageHandler, HttpMessageHandler>? _wrap;

    /// <summary>Installs a destination with optional per-delivery application handlers.</summary>
    /// <param name="destination">Trusted endpoints, timeout and independent credential source.</param>
    /// <param name="wrap">Creates an owned chain of delegating handlers ending at the supplied terminal handler.</param>
    public OwnerHttpTransport(OwnerHttpDestination destination, Func<HttpMessageHandler, HttpMessageHandler>? wrap = null)
    {
        _destination = destination ?? throw new ArgumentNullException(nameof(destination));
        _wrap = wrap;
    }

    /// <summary>Spends this delivery once, including when the host or owner loses the response.</summary>
    /// <param name="context">Verified invocation or independent receipt probe.</param>
    /// <param name="body">Canonical submission bytes, absent for a receipt read.</param>
    /// <param name="token">Remaining authorization or probe budget.</param>
    /// <returns>Original status and bounded response evidence from the guarded connection.</returns>
    internal async Task<OwnerHttpResponse> SendAsync(LocalEntryInvocation context, byte[]? body, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var ticket = new object();
        if (Transaction.Current != null || context.IsLookup != (body == null) || body is { Length: 0 or > 131072 } ||
            !ReferenceEquals(Used.GetValue(context, _ => ticket), ticket))
        {
            throw new ReleaseFailure("entry-blocked");
        }
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(_destination.Timeout);
            using var guard = new OwnerHttpGuard(_destination, context, body, deadline.Token);
            using var pipeline = new HttpMessageInvoker(Compose(guard));
            try
            {
                using var result = await pipeline.SendAsync(guard.Request, deadline.Token).WaitAsync(deadline.Token);
                return await guard.AcceptAsync(result);
            }
            finally
            {
                deadline.Cancel();
            }
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            // Host and network errors may include headers, body text, address or credentials.
            throw new ReleaseFailure("entry-blocked");
        }
    }

    private HttpMessageHandler Compose(OwnerHttpGuard guard)
    {
        var first = _wrap == null ? guard : _wrap(guard);
        var current = first;
        var chain = new HashSet<HttpMessageHandler>(ReferenceEqualityComparer.Instance);
        while (current is DelegatingHandler link && chain.Add(link))
        {
            current = link.InnerHandler;
        }
        return current == guard ? first : throw new ReleaseFailure("entry-blocked");
    }
}

using System.Text;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Signals;

/// <summary>Accepts authenticated article or installed direct results without starting or advancing a workflow.</summary>
/// <typeparam name="T">Original typed operation result.</typeparam>
/// <param name="authority">Trusted caller identity and correlation policy.</param>
/// <param name="scopes">Allowed tenant and scope assignments.</param>
/// <param name="history">Current callback rights and exact historical associations.</param>
/// <param name="store">Trusted directory guarding acceptance and replay through commit.</param>
/// <param name="observe">Optional redacted authentication diagnostics.</param>
/// <param name="directEntry">Trusted deployment for a direct entry, absent for article results.</param>
public sealed class DurableSignalIngress<T>(IIngressAuthority authority, IngressScopes scopes,
    IReplyAuthority<T> history, ISignalStore store, Action<IngressObservation>? observe = null,
    LocalEntryProfile? directEntry = null)
{
    private readonly ReplyAuthorization<T> _authorization = new(authority, scopes, history);

    /// <summary>Authorizes one delivery and compares its pinned result before accepting or returning a prior receipt.</summary>
    /// <param name="control">UTF-8 object containing reference, messageId and optional correlation or traceparent.</param>
    /// <param name="result">Bounded canonical terminal result envelope.</param>
    /// <param name="headers">Unmerged optional diagnostic fields sharing the control budget.</param>
    /// <param name="cancellationToken">Cancels pending work. A lost response can be reconciled under the same key.</param>
    /// <returns>Original durable acceptance, including after another alias or later application.</returns>
    public async Task<SignalReceipt> ReceiveAsync(ReadOnlyMemory<byte> control, ReadOnlyMemory<byte> result,
        IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken cancellationToken = default)
    {
        var input = await IngressDiagnostics.RunAsync("SignalAuthorization", observe, async () =>
        {
            var meta = new IngressMetadata(control, headers, "reference", "messageId");
            if (!IngressMetadata.ValidId(meta["messageId"]))
            {
                throw new ReleaseFailure("invalid-ingress");
            }
            var (grant, row, bytes) = await _authorization.CheckAsync(meta, result, null, true, cancellationToken);
            if (directEntry != null && (directEntry.IsCommand || directEntry.Deployment == null ||
                directEntry.Manifest.Reference.Scope != grant.Scope ||
                directEntry.Descriptor.Contract.Outcomes[directEntry.Outcome] is not Data.WorkflowDataContract<T>))
            {
                throw new ReleaseFailure("admission-forbidden");
            }
            return new SignalInput(grant, meta["messageId"], SignalWaitSpec.From(row), Encoding.UTF8.GetString(bytes),
                directEntry?.Descriptor);
        }, cancellationToken);

        return await AcceptAsync(store, input, cancellationToken);
    }

    /// <summary>Commits one verified signal and checks the detached receipt for every transport.</summary>
    /// <param name="store">Store rechecking permission and historical evidence inside its transaction.</param>
    /// <param name="input">Authorized canonical evidence.</param>
    /// <param name="cancellationToken">Cancels pending work.</param>
    /// <returns>The original immutable acceptance receipt.</returns>
    internal static async Task<SignalReceipt> AcceptAsync(ISignalStore store, SignalInput input, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var receipt = await store.ReceiveAsync(input, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (receipt.RunId != input.Wait.Target.Run || receipt.Ordinal <= 0 || receipt.AcceptedUtc == default ||
                receipt.AcceptedUtc.Offset != TimeSpan.Zero || receipt.Disposition is not ("received" or "parked") ||
                input.EntryBinding != null && (receipt.Ordinal != 1 || receipt.Disposition != "received"))
            {
                throw new ReleaseFailure("ingress-unavailable");
            }
            return receipt;
        }
        catch (Exception error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ReleaseFailure(error is ReleaseFailure
            {
                Code: "admission-forbidden" or "signal-conflict" or "parking-limit" or "commit-uncertain"
            } failure ? failure.Code : "ingress-unavailable");
        }
    }
}

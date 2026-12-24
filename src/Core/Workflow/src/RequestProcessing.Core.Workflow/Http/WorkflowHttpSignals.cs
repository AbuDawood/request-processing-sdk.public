using RequestProcessing.Core.Workflow.Signals;

namespace RequestProcessing.Core.Workflow.Http;

/// <summary>Accepts terminal evidence for a protected association under the authenticated producer's live grant.</summary>
/// <typeparam name="TResult">Application type restored through the historical result reader.</typeparam>
/// <param name="ingress">Trusted reply ingress and ordered receipt store.</param>
/// <remarks>
/// Authenticate before selecting the adapter. Consume credentials and standard transport headers in the host.
/// Preserve application header multiplicity. Only X-Correlation-Id and traceparent are accepted.
/// </remarks>
public sealed class WorkflowHttpSignals<TResult>(DurableSignalIngress<TResult> ingress)
{
    private readonly DurableSignalIngress<TResult> _ingress = ingress ?? throw new ArgumentNullException(nameof(ingress));

    /// <summary>Accepts a canonical terminal result or recovers its original receipt without waking the provider.</summary>
    /// <param name="request">Query-free JSON POST with control containing reference and messageId, and result containing a workflow-data/1 object.</param>
    /// <param name="cancellationToken">Cancels the call. Reconcile uncertainty under the same delivery identity.</param>
    /// <returns>The original ordered receipt or a safe HTTP refusal.</returns>
    public Task<HttpResponseMessage> SignalAsync(HttpRequestMessage request, CancellationToken cancellationToken = default) =>
        WorkflowHttpProtocol.HandleAsync(request, "result", ["reference", "messageId"], async call =>
            await _ingress.ReceiveAsync(call.Control, call.Payload, call.Headers, cancellationToken), cancellationToken);
}

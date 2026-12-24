using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Ingress;

namespace RequestProcessing.Core.Workflow.Http;

/// <summary>Adapts authenticated host-selected POST routes to Start and authorized admission inspection.</summary>
/// <typeparam name="TStart">Application input type bound to the trusted Start reader.</typeparam>
/// <remarks>
/// Authenticate before selecting this adapter. Consume credentials and ordinary HTTP headers in the host.
/// Pass a query-free request with JSON content and preserve every occurrence of application headers for validation.
/// Only X-Correlation-Id and traceparent may accompany the body. The host owns request disposal.
/// </remarks>
public sealed class WorkflowHttpApi<TStart>
{
    private readonly WorkflowIngress _ingress;
    private readonly WorkflowDataContract<TStart> _start;

    /// <summary>Fixes the trusted authority and the installed reader independently of request data.</summary>
    /// <param name="ingress">Host ingress with independent submission, case and run grants.</param>
    /// <param name="start">Approved Start contract.</param>
    public WorkflowHttpApi(WorkflowIngress ingress, WorkflowDataContract<TStart> start)
    {
        ArgumentNullException.ThrowIfNull(ingress);
        ArgumentNullException.ThrowIfNull(start);
        if (start.Role != WorkflowDataRole.Start)
        {
            throw new ArgumentException("A Start schema is required.", nameof(start));
        }
        _ingress = ingress;
        _start = start;
    }

    /// <summary>Admits a typed Start or recovers its original receipt without dispatching it.</summary>
    /// <param name="request">JSON with control containing subject, purpose and key, and input containing a workflow-data/1 object.</param>
    /// <param name="cancellationToken">Cancels the call. Reconcile any uncertain acceptance under the same key.</param>
    /// <returns>The original admission receipt or a safe HTTP refusal.</returns>
    public Task<HttpResponseMessage> StartAsync(HttpRequestMessage request, CancellationToken cancellationToken = default) =>
        WorkflowHttpProtocol.HandleAsync(request, "input", ["subject", "purpose", "key"], async call =>
        {
            var input = WorkflowDataCodec.Decode(call.Payload, _start);
            return await _ingress.SubmitAsync(call.Control, input, call.Headers, cancellationToken);
        }, cancellationToken);

    /// <summary>Inspects an admission under the original run visibility grant.</summary>
    /// <param name="request">A flat JSON object with run as a canonical public GUID.</param>
    /// <param name="cancellationToken">Cancels inspection.</param>
    /// <returns>The visible admission projection or a safe HTTP refusal.</returns>
    public Task<HttpResponseMessage> InspectAsync(HttpRequestMessage request, CancellationToken cancellationToken = default) =>
        WorkflowHttpProtocol.HandleAsync(request, null, ["run"], async call =>
            Inspect(await _ingress.ReadRunAsync(call.Control, call.Headers, cancellationToken)), cancellationToken);

    /// <summary>Inspects a case under the independent subject and purpose grant.</summary>
    /// <param name="request">A flat JSON object with subject and purpose.</param>
    /// <param name="cancellationToken">Cancels inspection.</param>
    /// <returns>The visible admission projection or a safe HTTP refusal.</returns>
    public Task<HttpResponseMessage> InspectCaseAsync(HttpRequestMessage request, CancellationToken cancellationToken = default) =>
        WorkflowHttpProtocol.HandleAsync(request, null, ["subject", "purpose"], async call =>
            Inspect(await _ingress.ReadCaseAsync(call.Control, call.Headers, cancellationToken)), cancellationToken);

    private static WorkflowInspection? Inspect(AdmissionRecord? row) => row == null ? null :
        new(row.Receipt.RunId, row.Receipt.AcceptedUtc, row.Purpose);
}

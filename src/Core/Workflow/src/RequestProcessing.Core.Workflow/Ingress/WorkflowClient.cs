using System.Text.Json;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;

namespace RequestProcessing.Core.Workflow.Ingress;

/// <summary>Submits typed starts and exposes only the admission visible to the authenticated caller.</summary>
/// <typeparam name="TStart">The host's installed Start type.</typeparam>
public sealed class WorkflowClient<TStart>
{
    private readonly WorkflowIngress _ingress;
    private readonly WorkflowDataContract<TStart> _start;

    /// <summary>Fixes the authenticated entry point and original Start reader in trusted host composition.</summary>
    /// <param name="ingress">Host ingress with independent submission, case and run permissions.</param>
    /// <param name="start">Approved Start schema and value binding.</param>
    public WorkflowClient(WorkflowIngress ingress, WorkflowDataContract<TStart> start)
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

    /// <summary>Accepts a typed start or recovers its original receipt using the same producer key.</summary>
    /// <param name="request">Business intent and stable submission key.</param>
    /// <param name="cancellationToken">Cancels the call. Reconcile uncertain acceptance under the original key.</param>
    /// <returns>The committed admission receipt.</returns>
    public async Task<AdmissionReceipt> StartAsync(WorkflowStart<TStart> request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        var control = WorkflowControl.Encode(request.Correlation, ("subject", request.Subject),
            ("purpose", request.Purpose), ("key", request.Key));
        WorkflowPayload<TStart> input;
        try
        {
            input = _start.Capture(request.Input);
        }
        catch (WorkflowDataException)
        {
            throw new ReleaseFailure("invalid-ingress");
        }
        return await _ingress.SubmitAsync(control, input, cancellationToken: cancellationToken);
    }

    /// <summary>Looks up a run under the independent run visibility grant.</summary>
    /// <param name="runId">Original public identifier.</param>
    /// <param name="cancellationToken">Cancels pending inspection.</param>
    /// <returns>The authorized admission, or null if no matching run is visible.</returns>
    public async Task<WorkflowInspection?> InspectAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var control = JsonSerializer.SerializeToUtf8Bytes(new
        {
            run = runId
        });
        return Inspect(await _ingress.ReadRunAsync(control, cancellationToken: cancellationToken));
    }

    /// <summary>Looks up a case by subject and purpose using the separate case read grant.</summary>
    /// <param name="subject">Business subject in the authenticated scope.</param>
    /// <param name="purpose">Purpose to inspect.</param>
    /// <param name="cancellationToken">Cancels pending inspection.</param>
    /// <returns>The authorized admission, or null when absent.</returns>
    public async Task<WorkflowInspection?> InspectCaseAsync(string subject, string purpose, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var control = WorkflowControl.Encode(null, ("subject", subject), ("purpose", purpose));
        return Inspect(await _ingress.ReadCaseAsync(control, cancellationToken: cancellationToken));
    }

    private static WorkflowInspection? Inspect(AdmissionRecord? row) => row == null ? null :
        new(row.Receipt.RunId, row.Receipt.AcceptedUtc, row.Purpose);
}

/// <summary>Submits authenticated terminal evidence without dispatching or advancing a provider.</summary>
/// <typeparam name="TResult">Application type bound to the historical result reader.</typeparam>
/// <param name="ingress">Authenticated producer ingress with its own reply authority and ordered store.</param>
public sealed class WorkflowSignalClient<TResult>(DurableSignalIngress<TResult> ingress)
{
    private readonly DurableSignalIngress<TResult> _ingress = ingress ?? throw new ArgumentNullException(nameof(ingress));

    /// <summary>Accepts the exact named result under its original association or recovers a matching receipt.</summary>
    /// <param name="request">Protected reference, delivery identifier and captured result.</param>
    /// <param name="cancellationToken">Cancels the call. Reconcile uncertain acceptance under the same identity.</param>
    /// <returns>The original ordered acceptance, including its initial disposition.</returns>
    public Task<SignalReceipt> SignalAsync(WorkflowSignal<TResult> request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        var control = WorkflowControl.Encode(request.Correlation, ("reference", request.Reference), ("messageId", request.MessageId));
        var result = request.Result ?? throw new ReleaseFailure("invalid-ingress");
        return _ingress.ReceiveAsync(control, result.Payload.ToArray(), cancellationToken: cancellationToken);
    }
}

/// <summary>Bounds identifiers before JSON encoding can replace malformed Unicode or allocate for excessive input.</summary>
internal static class WorkflowControl
{
    /// <summary>Encodes only fields selected by the client. Ingress independently checks the complete wire budget.</summary>
    /// <param name="correlation">Optional host-approved diagnostic value.</param>
    /// <param name="fields">Fixed field names and caller-provided values.</param>
    /// <returns>Strict UTF-8 control data for the existing ingress.</returns>
    internal static byte[] Encode(string? correlation, params (string Name, string Value)[] fields)
    {
        var control = new Dictionary<string, string>();
        try
        {
            foreach (var (name, value) in fields)
            {
                control.Add(name, name switch
                {
                    "subject" or "key" or "reference" => CaseIdentity.ValidateOpaque(value),
                    "purpose" => ReleaseScope.Coordinate(value),
                    "messageId" when IngressMetadata.ValidId(value) => value,
                    _ => throw new ReleaseFailure("invalid-ingress")
                });
            }
        }
        catch (ArgumentException)
        {
            throw new ReleaseFailure("invalid-ingress");
        }
        if (correlation != null)
        {
            control.Add("correlation", IngressMetadata.ValidId(correlation) ? correlation : throw new ReleaseFailure("invalid-ingress"));
        }
        return JsonSerializer.SerializeToUtf8Bytes(control);
    }
}

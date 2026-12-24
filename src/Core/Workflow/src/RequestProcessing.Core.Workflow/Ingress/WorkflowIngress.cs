using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Ingress;

/// <summary>Restricts a trusted coordinator to an authenticated host and a small untrusted control envelope.</summary>
/// <param name="admission">Coordinator with independent interaction permissions.</param>
/// <param name="authority">Host identity source independent of submitted fields.</param>
/// <param name="scopes">Allowed scope assignments.</param>
/// <param name="observe">Optional redacted diagnostic sink.</param>
public sealed class WorkflowIngress(DurableCaseAdmission admission, IIngressAuthority authority, IngressScopes scopes,
    Action<IngressObservation>? observe = null)
{
    private static CaseIdentity Subject(IngressSession session, IngressMetadata meta) =>
        new(session.Identity.Scope, session.Identity.Owner, meta["subject"], session.Identity.SubjectNamespace);

    /// <summary>Submits one authorized Start payload or recovers its receipt.</summary>
    /// <typeparam name="T">Application Start type.</typeparam>
    /// <param name="control">UTF-8 JSON containing subject, purpose and key, optionally correlation and traceparent.</param>
    /// <param name="input">Detached validated Start payload.</param>
    /// <param name="headers">Optional unmerged diagnostic pairs within the shared 4 KiB limit.</param>
    /// <param name="cancellationToken">Cancels remaining work, with reconciliation required if already sent.</param>
    /// <returns>The original receipt, without input evidence.</returns>
    public Task<AdmissionReceipt> SubmitAsync<T>(ReadOnlyMemory<byte> control, WorkflowPayload<T> input,
        IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken cancellationToken = default) =>
        IngressDiagnostics.RunAsync("Submit", observe, () =>
        {
            var meta = new IngressMetadata(control, headers, "subject", "purpose", "key");
            var session = new IngressSession(authority, scopes, meta.Correlation);
            var command = AdmissionCommand.Create(Subject(session, meta), meta["purpose"], meta["key"], input);
            return admission.SubmitAsync(command, session, cancellationToken);
        }, cancellationToken);

    /// <summary>Inspects one case and purpose under a separate evidence grant.</summary>
    /// <param name="control">UTF-8 JSON containing subject and purpose, optionally correlation and traceparent.</param>
    /// <param name="headers">Optional unmerged diagnostic pairs within the shared 4 KiB limit.</param>
    /// <param name="cancellationToken">Cancels remaining work.</param>
    /// <returns>The original evidence or null when absent.</returns>
    public Task<AdmissionRecord?> ReadCaseAsync(ReadOnlyMemory<byte> control,
        IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken cancellationToken = default) =>
        IngressDiagnostics.RunAsync("Case", observe, () =>
        {
            var meta = new IngressMetadata(control, headers, "subject", "purpose");
            var session = new IngressSession(authority, scopes, meta.Correlation);
            return admission.ReadCaseAsync(Subject(session, meta), meta["purpose"], session, cancellationToken);
        }, cancellationToken);

    /// <summary>Inspects a public run independently of case permissions.</summary>
    /// <param name="control">UTF-8 JSON containing run as a canonical D-format GUID, optionally correlation and traceparent.</param>
    /// <param name="headers">Optional unmerged diagnostic pairs within the shared 4 KiB limit.</param>
    /// <param name="cancellationToken">Cancels remaining work.</param>
    /// <returns>The visible record or null outside the caller's scope.</returns>
    public Task<AdmissionRecord?> ReadRunAsync(ReadOnlyMemory<byte> control,
        IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken cancellationToken = default) =>
        IngressDiagnostics.RunAsync("Run", observe, () =>
        {
            var meta = new IngressMetadata(control, headers, "run");
            var session = new IngressSession(authority, scopes, meta.Correlation);
            if (!Guid.TryParseExact(meta["run"], "D", out var run) || run.ToString("D") != meta["run"])
            {
                throw new ReleaseFailure("invalid-ingress");
            }
            return admission.ReadRunAsync(run, session, cancellationToken);
        }, cancellationToken);
}

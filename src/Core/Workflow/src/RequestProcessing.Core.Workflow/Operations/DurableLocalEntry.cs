using System.Diagnostics;
using System.Text.Json;
using System.Transactions;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Telemetry;
using RequestProcessing.Core.Workflow.Signals;

namespace RequestProcessing.Core.Workflow.Operations;

/// <summary>Executes one committed send or a bounded receipt lookup and submits only authenticated evidence.</summary>
/// <typeparam name="TInput">Installed argument type.</typeparam>
/// <typeparam name="TResult">Installed result type.</typeparam>
/// <param name="worker">Trusted placement, deployment and lease.</param>
/// <param name="entries">Durable authorization ledger.</param>
/// <param name="wrapper">Original typed installation and DI factory.</param>
/// <param name="authority">Independent live reply credentials and correlation authorization.</param>
/// <param name="signals">Ordered terminal evidence store for this catalog.</param>
public sealed class DurableLocalEntry<TInput, TResult>(StartWorker worker, IEntryStore entries,
    LocalEntryWrapper<TInput, TResult> wrapper, IIngressAuthority authority, ISignalStore signals)
{
    /// <summary>Resolves this run once. After any uncertain send, another call may only query the original receipt.</summary>
    /// <param name="runId">Public run with a registered and confirmed operation.</param>
    /// <param name="cancellationToken">Cancels work without revoking a committed send authorization.</param>
    /// <returns>Original ordered acceptance, independently of later native delivery.</returns>
    public async Task<SignalReceipt> ExecuteAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        if (Transaction.Current != null)
        {
            throw new ReleaseFailure("entry-enlistment");
        }
        cancellationToken.ThrowIfCancellationRequested();
        var claim = await entries.AcquireAsync(worker, runId, cancellationToken);
        LocalEntryInvocation? context = null;
        WorkflowTelemetry.Delivery? telemetry = null;
        var stage = "blocked";
        try
        {
            var input = wrapper.Check(worker, runId, claim.Intent);
            var wait = claim.Intent.Wait;
            var scopes = new IngressScopes([(worker.Scope, wait.Tenant)]);
            var session = new IngressSession(authority, scopes, wait.Correlation);
            var identity = session.Identity;
            if (identity.Owner != wait.Owner || identity.Producer != wait.Producer || identity.Cause != wait.Cause)
            {
                throw new ReleaseFailure("admission-forbidden");
            }
            var grant = new AdmissionAccess(worker.Scope, wait.Owner, identity.Actor, wait.Producer,
                identity.Revision, AdmissionAction.Reply, wait.Tenant, identity.SubjectNamespace);
            session.Check(grant);
            if (claim.Receipt != null)
            {
                return await entries.CheckReceiptAsync(worker, claim, grant, cancellationToken);
            }

            var policy = wrapper.Profile.Descriptor.Limits;
            var journal = entries as IEntryAttemptStore;
            if (policy.Retry != null && journal == null ||
                claim.RetryDue && (policy.Retry == null || claim.Authorization == null))
            {
                throw new ReleaseFailure("entry-blocked");
            }
            var lookup = claim.Authorization != null && !claim.RetryDue;
            var started = Stopwatch.GetTimestamp();
            var issued = lookup
                ? await entries.ProbeAsync(worker, claim, grant, cancellationToken)
                : await entries.AuthorizeAsync(worker, claim, grant, cancellationToken);
            if (issued.Authorization == null || issued.ClaimId == Guid.Empty || issued.ClaimId != claim.ClaimId || issued.Generation != claim.Generation ||
                issued.ExpiresUtc != claim.ExpiresUtc || issued.Intent.Wait != wait || issued.Receipt != null ||
                lookup && (issued.Authorization != claim.Authorization || issued.Probes != claim.Probes + 1) ||
                !lookup && (issued.Authorization.AttemptNumber != (claim.Authorization?.AttemptNumber ?? 0) + 1 ||
                    issued.Probes != claim.Probes) ||
                claim.RetryDue && (issued.Authorization.AttemptId == claim.Authorization!.AttemptId ||
                    issued.Authorization.FirstUtc != (claim.Authorization.FirstUtc ?? claim.Authorization.AtUtc) ||
                    issued.Authorization.DeadlineUtc != claim.Authorization.DeadlineUtc))
            {
                throw new ReleaseFailure("stale-claim");
            }
            session.Check(grant);
            context = wrapper.Context(issued, lookup);
            telemetry = WorkflowTelemetry.Begin(lookup ? "lookup" : "invoke", runId, context.CorrelationId,
                context.Cause, context.DeliveryId, context.AttemptId, context.OperationId, context.VisitId);
            OperationResult<TResult> result;
            try
            {
                result = await wrapper.CallAsync(issued, input, context, started, cancellationToken);
            }
            catch (EntryFailure failure) when (!lookup && ReferenceEquals(failure.Invocation, context))
            {
                if (journal == null)
                {
                    throw new ReleaseFailure("entry-blocked");
                }
                session.Check(grant);
                var decision = await journal.FailAsync(worker, issued, grant, failure, cancellationToken);
                stage = decision.Code;
                throw new ReleaseFailure(decision.DueUtc.HasValue ? "entry-retry-scheduled" : "entry-failed");
            }
            var history = new History(wait, grant, wrapper);
            var ingress = new DurableSignalIngress<TResult>(authority, scopes, history, signals, directEntry: wrapper.Profile);
            var control = JsonSerializer.SerializeToUtf8Bytes(new
            {
                reference = wait.Reference,
                messageId = wait.Target.Operation
            });
            var accepted = await ingress.ReceiveAsync(control, result.Payload.ToArray(), cancellationToken: cancellationToken);
            stage = "receipt";
            return accepted;
        }
        finally
        {
            try
            {
                if (claim.ClaimId != Guid.Empty)
                {
                    await entries.ReleaseAsync(worker, claim, CancellationToken.None);
                }
            }
            catch (ReleaseFailure)
            {
                // Expiry permits takeover. Cleanup cannot revoke an accepted response or a committed send.
            }
            finally
            {
                using (telemetry)
                {
                    context?.Finish(stage, telemetry);
                }
            }
        }
    }

    private sealed class History(SignalWaitSpec wait, AdmissionAccess permission,
        LocalEntryWrapper<TInput, TResult> installation) : IReplyAuthority<TResult>
    {
        /// <summary>Restricts the verified grant to its exact protected reference.</summary>
        /// <param name="reference">Receipt lookup identity.</param>
        /// <returns>The original authenticated grant.</returns>
        public AdmissionAccess AuthorizeReply(string reference) =>
            reference == wait.Reference ? permission : throw new ReleaseFailure("admission-forbidden");

        /// <summary>Restores the sole association from the authorized durable operation.</summary>
        /// <param name="grant">Live authenticated grant.</param>
        /// <param name="reference">Protected reference.</param>
        /// <param name="cancellationToken">Cancels the read.</param>
        /// <returns>Original binding with the installed historical reader.</returns>
        public Task<IReadOnlyList<ReplyAssociation<TResult>>> FindAsync(AdmissionAccess grant, string reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (grant != AuthorizeReply(reference))
            {
                throw new ReleaseFailure("admission-forbidden");
            }
            return Task.FromResult<IReadOnlyList<ReplyAssociation<TResult>>>([
                new(reference, wait.Scope, wait.Tenant, wait.Owner, wait.Producer, wait.Target, wait.Correlation,
                    wait.Cause, wait.Signal, wait.ResultSchema, installation.Result)
            ]);
        }
    }
}

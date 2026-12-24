using System.Text;
using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.SqlServer.Admissions;
using RequestProcessing.Core.Workflow.SqlServer.Entries;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Releases;
using Delivery = RequestProcessing.Core.Workflow.Signals.SignalInput;
using Inbox = RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.SignalInput;

namespace RequestProcessing.Core.Workflow.SqlServer.Signals;

/// <summary>Orders canonical terminal facts and protects every receipt with the current callback permission.</summary>
/// <param name="registration">Verified catalog for this host and its admission history.</param>
internal sealed partial class SqlSignalStore(ReleaseCatalogRegistration registration) : ISignalStore, IPlacementProvider
{
    /// <summary>Gets the trusted binding retained by this catalog registration.</summary>
    public PlacementBinding? Binding => registration.Binding;

    /// <summary>Returns the terminal receipt and its digest only after rechecking its protected wait and canonical input.</summary>
    /// <param name="db">Guarded transaction containing the local claim.</param>
    /// <param name="history">Verified original dispatch.</param>
    /// <param name="wait">The one protected association for the installed operation.</param>
    /// <param name="token">Cancels pending reads.</param>
    /// <returns>The first verified receipt and canonical digest, both absent while the owner result remains unknown.</returns>
    internal static async Task<(SignalReceipt? Receipt, string? Digest)> EntryReceiptAsync(ReleaseCatalogDbContext db, History history,
        SignalWaitSpec wait, CancellationToken token)
    {
        var scope = SqlReleaseStore.Address(wait.Scope);
        var row = await db.Set<Inbox>().SingleOrDefaultAsync(x => x.ScopeId == scope && x.RunId == wait.Target.Run, token);
        if (row == null)
        {
            return (null, null);
        }
        if (row.Ordinal != 1 || row.Disposition != "received" || await VerifyAsync(db, row, history, token) != wait)
        {
            throw new ReleaseFailure("corrupt-entry");
        }
        return (new(row.RunId, row.Ordinal, row.AcceptedUtc, row.Disposition), row.InputDigest);
    }

    /// <summary>Accepts one verified result or resolves its exact message or business replay.</summary>
    /// <param name="input">Authenticated canonical envelope from the typed ingress.</param>
    /// <param name="cancellationToken">Cancels uncommitted work.</param>
    /// <returns>The original acceptance receipt independent of later application.</returns>
    public async Task<SignalReceipt> ReceiveAsync(Delivery input, CancellationToken cancellationToken) =>
        await registration.ExecuteGuardedAsync<SignalReceipt?>(async db =>
        {
            var token = cancellationToken;
            input.Validate();
            var grant = input.Grant;
            await AdmissionGuards.AuthorizeAsync(db, grant, token);
            var scope = SqlReleaseStore.Address(grant.Scope);
            var run = input.Wait.Target.Run;
            var work = await LockAsync(db, scope, run, token) ?? throw new ReleaseFailure("admission-forbidden");
            var history = await LoadAsync(db, grant.Scope, run, work, execution: false, token);
            var binding = await db.Set<SignalWait>().FindAsync([scope, Encode(input.Wait.Reference)], token);
            if (binding == null || binding.RunId != run ||
                grant.SubjectNamespace != null && grant.SubjectNamespace != history.Start.Admission.Identity.SubjectNamespace ||
                RestoreWait(binding, history) != input.Wait)
            {
                throw new ReleaseFailure("admission-forbidden");
            }

            var deadline = await EntryEvidence.CheckResultAsync(db, history, input.Wait, token, input);
            var message = await db.Set<SignalMessage>().FindAsync([scope, grant.Producer, input.MessageId], token);
            var operation = Encode(input.Wait.Target.Operation);
            var original = await db.Set<Inbox>().SingleOrDefaultAsync(x =>
                x.ScopeId == scope && x.RunId == run && x.Operation == operation, token);
            var result = Encoding.UTF8.GetBytes(input.CanonicalResult);
            var digest = input.Digest();
            if (message != null && (message.RunId != run || message.Ordinal != original?.Ordinal) ||
                original != null && (original.Producer != grant.Producer ||
                    !original.Reference.SequenceEqual(binding.Reference)))
            {
                throw new ReleaseFailure("signal-conflict");
            }
            if (original == null || original.InputDigest != digest || !original.Result.SequenceEqual(result))
            {
                await SqlReleaseAuthoring.DemandAvailableAsync(db, scope, history.Start.Admission.Selection.Metadata.Deployment.Target,
                    token, admitted: true);
            }
            if (original != null)
            {
                await CheckInputAsync(db, binding, original, input.Wait, token);
                if (original.InputDigest != digest || !original.Result.SequenceEqual(result))
                {
                    if (history.Entry == null)
                    {
                        throw new ReleaseFailure("signal-conflict");
                    }
                    // Commit the authenticated disagreement before reporting it to the caller.
                    await SqlEntryStore.RecordResultAsync(db, history, input.Wait, digest, await NowAsync(db, token), true, token);
                    await db.SaveChangesAsync(token);
                    return null;
                }
            }

            var newlyAccepted = original == null;
            if (original == null)
            {
                var parked = history.Start.Confirmation == null;
                if (parked && (!input.Wait.IsInitial || work.LastOrdinal - work.SettledOrdinal >= 8))
                {
                    throw new ReleaseFailure("parking-limit");
                }
                var now = await NowAsync(db, token);
                if (deadline <= now)
                {
                    throw new ReleaseFailure("admission-forbidden");
                }
                var ordinal = checked(++work.LastOrdinal);
                work.WakeUtc ??= now;
                original = new Inbox
                {
                    ScopeId = scope,
                    RunId = run,
                    Ordinal = ordinal,
                    Reference = binding.Reference,
                    Producer = grant.Producer,
                    MessageId = input.MessageId,
                    Actor = grant.Actor,
                    PermissionRevision = grant.PermissionRevision,
                    Operation = operation,
                    Result = result,
                    InputDigest = digest,
                    AcceptedUtc = now,
                    Disposition = parked ? "parked" : "received",
                    ExpiresUtc = parked ? now.AddTicks(binding.ParkingTicks) : null,
                    EvidenceDigest = InputProof(binding, ordinal, input.MessageId, grant.Actor, grant.PermissionRevision,
                        digest, result, now, parked)
                };
                if (history.Entry != null)
                {
                    await SqlEntryStore.RecordResultAsync(db, history, input.Wait, digest, now, false, token);
                }
                db.Add(original);
            }

            if (message == null)
            {
                db.Add(new SignalMessage
                {
                    ScopeId = scope,
                    Producer = grant.Producer,
                    MessageId = input.MessageId,
                    RunId = run,
                    Ordinal = original.Ordinal
                });
                await db.SaveChangesAsync(token);
            }
            if (newlyAccepted && deadline.HasValue && deadline.Value <= await NowAsync(db, token))
            {
                throw new ReleaseFailure("admission-forbidden");
            }
            token.ThrowIfCancellationRequested();
            return new SignalReceipt(run, original.Ordinal, original.AcceptedUtc, original.Disposition);
        }, cancellationToken) ?? throw new ReleaseFailure("signal-conflict");
}

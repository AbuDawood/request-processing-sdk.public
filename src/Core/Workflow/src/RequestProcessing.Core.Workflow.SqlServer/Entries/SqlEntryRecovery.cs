using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Controls;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

namespace RequestProcessing.Core.Workflow.SqlServer.Entries;

internal sealed partial class SqlEntryStore
{
    // This store is private to a single fresh control execution. A public claim cannot confer this permission.
    private sealed record Intervention(ControlCommand Command, EntryClaim Claim, long Generation,
        IControlAuthority Authority, string Actor, EntryRecoveryAllowance? Allowance);

    private Intervention? intervention;

    /// <summary>Claims an eligible operation inside the audit transaction without granting a send or probe.</summary>
    /// <param name="db">Control transaction holding this run's gate.</param>
    /// <param name="worker">Exact installed deployment and placement.</param>
    /// <param name="control">Current control position, independent of the entry lease.</param>
    /// <param name="command">Authorized intervention and expected attempt journal position.</param>
    /// <param name="authority">Current independently authenticated operator.</param>
    /// <param name="actor">Original authenticated principal, pinned before entering the command transaction.</param>
    /// <param name="allowance">Optional host permit for the final read.</param>
    /// <param name="token">Cancels before committing the reservation.</param>
    /// <returns>True only for a freshly claimed operation.</returns>
    internal async Task<bool> ClaimRecoveryAsync(ReleaseCatalogDbContext db, StartWorker worker, RunControl control,
        ControlCommand command, IControlAuthority authority, string actor, EntryRecoveryAllowance? allowance, CancellationToken token)
    {
        if (registration.LocalEntry is not { IsCommand: false } ||
            await LockAsync(db, Scope(worker), command.RunId, token) == null)
        {
            return false;
        }
        var (work, history, intent) = await LoadAsync(db, worker, command.RunId, token);
        var journal = await ReadJournalAsync(db, work, history, intent.Wait, token);
        var now = await NowAsync(db, token);
        if (authority.Actor != actor || work.LeaseUntilUtc > now || !Eligible(worker, command, control, intent, history.Entry!.Descriptor,
            journal, allowance, now))
        {
            return false;
        }
        var id = Guid.NewGuid();
        var epoch = checked(work.Epoch + 1);
        var until = now.Add(worker.Lease);
        work.Epoch = epoch;
        work.ClaimId = id;
        work.LeaseUntilUtc = until;
        work.WakeUtc = until;
        db.Add(EntryEvidence.Fact(work, "claimed", epoch, id, now));
        var claim = new EntryClaim(intent, id, epoch, until, journal.Authorization, journal.Probes)
        {
            RetryDue = command.Action == ControlAction.RetryOperation
        };
        intervention = new(command, claim, control.Generation, authority, actor, allowance);
        return true;
    }

    private static bool Eligible(StartWorker worker, ControlCommand command, RunControl? gate, LocalEntryIntent intent,
        EntryBindingDescriptor descriptor, Journal journal, EntryRecoveryAllowance? allowance, DateTimeOffset now)
    {
        var policy = descriptor.Limits;
        if (command.ExpectedRevision != (gate?.Revision ?? 0) || command.Operation != intent.Operation ||
            journal.Authorization is not { } issued || journal.Receipt != null || issued.DeadlineUtc <= now ||
            journal.Rows.LastOrDefault() is not { } last || command.Sequence != last.Sequence)
        {
            return false;
        }
        if (command.Action == ControlAction.Reconcile)
        {
            return descriptor.Evidence.ReceiptQuery != null && journal.Probes < policy.ProbeLimit &&
                (last.Stage is "reserved" or "probe" || last.Code is "unknown-effect" or "unresolved-probe");
        }
        return command.Action == ControlAction.RetryOperation && gate is null or { Stage: "enabled" } &&
            policy.Retry is { ReadOnly: true, ReserveRecoveryRead: true } &&
            last is { Stage: "decision", Code: "attempt-exhausted" } && issued.AttemptNumber == policy.SendLimit - 1 &&
            journal.Probes == 0 && now.AddSeconds(policy.InvocationSeconds) <= issued.DeadlineUtc &&
            allowance != null && allowance.UntilUtc.Offset == TimeSpan.Zero && allowance.UntilUtc > now &&
            allowance.Deployment == worker.Deployment && allowance.Binding == descriptor.Reference &&
            allowance.Operation == intent.Operation;
    }

    private void DemandRecovery(StartWorker worker, Change change, EntryClaim claim, RunControl? gate,
        StartContext context, EntryBindingDescriptor descriptor, Journal journal, DateTimeOffset now)
    {
        var permit = intervention!;
        var command = permit.Command;
        var target = new ControlTarget(worker, command.RunId, context.Tenant, context.Workload);
        if (claim != permit.Claim || (change == Change.Probe) != (command.Action == ControlAction.Reconcile) ||
            (gate?.Generation ?? 0) != permit.Generation || permit.Authority.Actor != permit.Actor ||
            !permit.Authority.Allows(target, command.Action) || permit.Authority.Actor != permit.Actor ||
            !Eligible(worker, command, gate, claim.Intent, descriptor, journal, permit.Allowance, now))
        {
            throw new ReleaseFailure("control-forbidden");
        }
    }

    /// <summary>Checks the same original budget and definitive failure when restoring either execution or inspection.</summary>
    /// <param name="policy">Original installed authority.</param>
    /// <param name="row">Proposed reservation fact.</param>
    /// <param name="previous">Immediately preceding decision, absent for the first invocation.</param>
    /// <param name="first">Time the original operation budget started.</param>
    /// <returns>True when the durable reservation follows the correct grant path.</returns>
    internal static bool ValidReservation(EntryPolicy policy, EntryAttemptFact row, EntryAttemptFact? previous,
        DateTimeOffset first)
    {
        if (row.Attempt == 1)
        {
            return previous == null && row.Code == "initial";
        }
        if (row.Attempt > policy.SendLimit || previous is not { Stage: "decision" } ||
            row.AtUtc.AddSeconds(policy.InvocationSeconds) > first.AddSeconds(policy.ExpirySeconds))
        {
            return false;
        }
        if (row.Attempt == policy.SendLimit && policy.Retry is { ReserveRecoveryRead: true })
        {
            return policy.Retry.ReadOnly && row.Code == "manual-read" && previous.Code == "attempt-exhausted";
        }
        return row.Code == "retry" && previous.Code == "retry-scheduled" && previous.DueUtc <= row.AtUtc;
    }
}

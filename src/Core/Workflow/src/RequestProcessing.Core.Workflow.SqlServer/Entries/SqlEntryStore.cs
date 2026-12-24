using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Admissions;
using RequestProcessing.Core.Workflow.SqlServer.Controls;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Signals;
using SignalReceipt = RequestProcessing.Core.Workflow.Signals.SignalReceipt;

namespace RequestProcessing.Core.Workflow.SqlServer.Entries;

/// <summary>Protects one initial owner operation under the original placement and SQL-clock claims.</summary>
/// <param name="registration">Explicit deployment with a verified local entry profile.</param>
internal sealed partial class SqlEntryStore(ReleaseCatalogRegistration registration) : IEntryAttemptStore
{
    private enum Change
    {
        Acquire,
        Verify,
        Renew,
        Authorize,
        Probe,
        Release
    }

    /// <summary>Installs one protected wait and its immutable operation in the same trusted transaction.</summary>
    /// <typeparam name="T">Original invocation type.</typeparam>
    /// <param name="worker">Installed execution profile and placement.</param>
    /// <param name="runId">Confirmed public run.</param>
    /// <param name="input">Typed invocation argument.</param>
    /// <param name="cancellationToken">Cancels before commit.</param>
    /// <returns>The original operation or its verified replay.</returns>
    public Task<LocalEntryIntent> RegisterAsync<T>(StartWorker worker, Guid runId, WorkflowPayload<T> input,
        CancellationToken cancellationToken = default) => registration.ExecuteGuardedAsync(async db =>
    {
        var token = cancellationToken;
        registration.Binding?.Demand(worker, execution: false);
        var allowed = await db.Database.SqlQuery<int>(
            $"SELECT COALESCE(HAS_PERMS_BY_NAME('workflow_publication.EntryWork','OBJECT','INSERT'),0) AS [Value]")
            .SingleAsync(token);
        if (allowed != 1)
        {
            throw new ReleaseFailure("admission-forbidden");
        }
        var scope = Scope(worker);
        var gate = await SqlRunControls.GateAsync(db, scope, runId, token);
        var signals = new SqlSignalStore(registration);
        var history = await signals.LoadAsync(db, worker.Scope, runId, null, execution: false, token);
        await SqlSignalStore.CheckWorkerAsync(db, worker, history, token);
        var descriptor = history.Entry?.Descriptor ?? throw new ReleaseFailure("deployment-mismatch");
        if (descriptor.Contract.Input is not WorkflowDataContract<T> reader || reader.Digest != input.Contract.Digest ||
            input.Contract.Role != WorkflowDataRole.OperationInput)
        {
            throw new ReleaseFailure("entry-conflict");
        }
        var wait = EntryEvidence.Wait(history, input.Digest);
        var bytes = input.ToArray();
        var intent = new LocalEntryIntent(wait, bytes);
        _ = intent.ReadInput(reader);
        var prior = await LockAsync(db, scope, runId, token);
        if (prior != null)
        {
            var original = await EntryEvidence.RestoreAsync(db, history, prior, token);
            return original.Wait == wait && prior.Input.SequenceEqual(bytes) ? original : throw new ReleaseFailure("entry-conflict");
        }
        if (gate is { Stage: not "enabled" })
        {
            throw new ReleaseFailure("control-held");
        }
        // This is already a confirmed visit. The wait never uses early parking.
        var binding = await signals.InstallAsync(db, wait, TimeSpan.FromDays(1), true, token);
        var now = await NowAsync(db, token);
        db.Add(new EntryWork
        {
            ScopeId = scope,
            RunId = runId,
            StartStage = "confirmed",
            Reference = binding.Reference,
            GroupId = worker.Placement.GroupId,
            Generation = worker.Placement.Generation,
            ConfigurationDigest = worker.ConfigurationDigest,
            Operation = intent.Operation,
            OwnerKey = intent.Key,
            Input = bytes,
            InputDigest = input.Digest,
            BindingDigest = descriptor.Reference.Digest,
            RegisteredUtc = now,
            EvidenceDigest = EntryEvidence.Seal(history, binding, intent, now),
            WakeUtc = now
        });
        await db.SaveChangesAsync(token);
        token.ThrowIfCancellationRequested();
        return intent;
    }, cancellationToken);

    /// <summary>Discovers eligible confirmed occurrences missing their protected setup.</summary>
    /// <param name="worker">Pinned deployment and group.</param>
    /// <param name="limit">Maximum candidate count.</param>
    /// <param name="cancellationToken">Cancels the scan.</param>
    /// <returns>Run identifiers for independent setup verification.</returns>
    public Task<IReadOnlyList<Guid>> PendingAsync(StartWorker worker, int limit, CancellationToken cancellationToken = default) =>
        DiscoverAsync(worker, limit, true, cancellationToken);

    /// <summary>Finds due entry operations without selecting another sender for a completed result.</summary>
    /// <param name="worker">Pinned deployment and group.</param>
    /// <param name="limit">Maximum candidate count.</param>
    /// <param name="cancellationToken">Cancels the scan.</param>
    /// <returns>Ordered candidates requiring independent claims.</returns>
    public Task<IReadOnlyList<Guid>> DueAsync(StartWorker worker, int limit, CancellationToken cancellationToken = default) =>
        DiscoverAsync(worker, limit, false, cancellationToken);

    private Task<IReadOnlyList<Guid>> DiscoverAsync(StartWorker worker, int limit, bool pending, CancellationToken token) =>
        registration.ExecuteGuardedAsync<IReadOnlyList<Guid>>(async db =>
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 100);
            var scope = Scope(worker);
            var starts = SqlSignalStore.Dispatches(db, registration.Binding, worker, execution: false);
            var plan = await SqlReleaseStore.ReadLocalEntryAsync(db, registration.LocalEntry!, worker.Deployment, token);
            var group = worker.Placement;
            var route = SqlRouteSelectionStore.Address(plan.Manifest.Route);
            var target = worker.Deployment.Target;
            var eligible = db.Set<PurposeAdmission>().Where(a => a.ScopeId == scope && a.GroupId == group.GroupId &&
                a.Generation == group.Generation && a.ConfigurationDigest == worker.ConfigurationDigest &&
                !db.Set<RunControl>().Any(c => c.ScopeId == scope && c.RunId == a.RunId && c.Stage != "enabled") &&
                a.RouteId == route && db.Set<SelectionChange>().Any(c => c.ScopeId == scope && c.RouteId == route &&
                    // Earlier selection history used the database default collation for this digest.
                    c.Generation == a.Activation &&
                    EF.Functions.Collate(c.ConfigurationDigest!, "Latin1_General_100_BIN2") == a.ConfigurationDigest &&
                    c.ReleaseId == target.Id && c.ReleaseVersion == target.Version) &&
                db.Set<GroupGeneration>().Any(g => g.ScopeId == scope && g.GroupId == a.GroupId &&
                    g.Generation == a.Generation && (g.State == "Active" || g.State == "Draining")) &&
                starts.Any(s => s.ScopeId == scope && s.RunId == a.RunId &&
                    db.Set<GroupEligibility>().Any(m => m.ScopeId == scope && m.GroupId == a.GroupId &&
                        m.Generation == a.Generation && m.ConfigurationDigest == a.ConfigurationDigest && m.Allowed &&
                        m.Tenant == (s.Tenant ?? "") && m.Workload == (s.Workload ?? ""))));
            var work = db.Set<EntryWork>();
            if (pending)
            {
                return await db.Set<StartDispatchFact>().Where(f => f.ScopeId == scope && f.Stage == "confirmed" &&
                    f.State == plan.RequestState && eligible.Any(a => a.RunId == f.RunId) &&
                    !work.Any(x => x.ScopeId == scope && x.RunId == f.RunId))
                    .OrderBy(f => f.AtUtc).ThenBy(f => f.RunId).Select(f => f.RunId).Take(limit).ToArrayAsync(token);
            }
            var now = await NowAsync(db, token);
            var policy = plan.Descriptor.Limits;
            var oldest = now.AddSeconds(-policy.ExpirySeconds);
            return await work.Where(x => x.ScopeId == scope && x.GroupId == group.GroupId &&
                x.Generation == group.Generation && x.ConfigurationDigest == worker.ConfigurationDigest && x.WakeUtc <= now &&
                eligible.Any(a => a.RunId == x.RunId) &&
                !db.Set<SignalInput>().Any(i => i.ScopeId == scope && i.RunId == x.RunId) &&
                !db.Set<EntryFact>().Any(f => f.ScopeId == scope && f.RunId == x.RunId &&
                    (f.Stage == "probe" && f.Sequence >= policy.ProbeLimit ||
                     f.Stage == "authorized" && f.AtUtc <= oldest &&
                     db.Set<EntryAttemptFact>().Where(a => a.ScopeId == scope && a.RunId == x.RunId)
                         .OrderByDescending(a => a.Sequence).Select(a => a.Code).FirstOrDefault() != "retry-scheduled")))
                .OrderBy(x => x.WakeUtc).ThenBy(x => x.RunId).Select(x => x.RunId).Take(limit).ToArrayAsync(token);
        }, token);

    /// <summary>Claims eligible work or returns the original verified result receipt.</summary>
    /// <param name="worker">Installed worker and lease.</param>
    /// <param name="runId">Original public run.</param>
    /// <param name="cancellationToken">Cancels before commit.</param>
    /// <returns>New ownership or the completed operation.</returns>
    public Task<EntryClaim> AcquireAsync(StartWorker worker, Guid runId, CancellationToken cancellationToken = default) =>
        intervention is { } active && active.Claim.Intent.RunId == runId
            ? Task.FromResult(active.Claim)
            : ChangeAsync(worker, runId, null, null, Change.Acquire, cancellationToken);

    /// <summary>Rechecks authority through the guarded read of a prior result.</summary>
    /// <param name="worker">Pinned deployment and group.</param>
    /// <param name="claim">Cached operation and original receipt.</param>
    /// <param name="grant">Current response permission.</param>
    /// <param name="cancellationToken">Cancels pending verification.</param>
    /// <returns>The independent, authorized receipt read.</returns>
    public async Task<SignalReceipt> CheckReceiptAsync(StartWorker worker, EntryClaim claim, AdmissionAccess grant,
        CancellationToken cancellationToken = default) =>
        (await ChangeAsync(worker, claim.Intent.RunId, claim, grant, Change.Verify, cancellationToken)).Receipt!;

    /// <summary>Extends the unexpired verified claim.</summary>
    /// <param name="worker">Installed worker and lease.</param>
    /// <param name="claim">Current ownership.</param>
    /// <param name="cancellationToken">Cancels before commit.</param>
    /// <returns>Ownership with renewed SQL expiry.</returns>
    public Task<EntryClaim> RenewAsync(StartWorker worker, EntryClaim claim, CancellationToken cancellationToken = default) =>
        ChangeAsync(worker, claim.Intent.RunId, claim, null, Change.Renew, cancellationToken);

    /// <summary>Reserves a numbered invocation only after rechecking callback authority and the original budget.</summary>
    /// <param name="worker">Pinned deployment.</param>
    /// <param name="claim">Current ownership.</param>
    /// <param name="grant">Authenticated host permission.</param>
    /// <param name="cancellationToken">Cancels before commit.</param>
    /// <returns>Current claim with a newly issued send right.</returns>
    public Task<EntryClaim> AuthorizeAsync(StartWorker worker, EntryClaim claim, AdmissionAccess grant,
        CancellationToken cancellationToken = default) =>
        ChangeAsync(worker, claim.Intent.RunId, claim, grant, Change.Authorize, cancellationToken);

    /// <summary>Commits one lookup allowance within the original policy window.</summary>
    /// <param name="worker">Pinned deployment.</param>
    /// <param name="claim">Current ownership.</param>
    /// <param name="grant">Authenticated host permission.</param>
    /// <param name="cancellationToken">Cancels before commit.</param>
    /// <returns>Current claim with the consumed probe counted.</returns>
    public Task<EntryClaim> ProbeAsync(StartWorker worker, EntryClaim claim, AdmissionAccess grant,
        CancellationToken cancellationToken = default) =>
        ChangeAsync(worker, claim.Intent.RunId, claim, grant, Change.Probe, cancellationToken);

    /// <summary>Clears live ownership without removing authorization or lookup evidence.</summary>
    /// <param name="worker">Pinned deployment.</param>
    /// <param name="claim">Current ownership.</param>
    /// <param name="cancellationToken">Cancels before commit.</param>
    /// <returns>Completion of the guarded release.</returns>
    public Task ReleaseAsync(StartWorker worker, EntryClaim claim, CancellationToken cancellationToken = default) =>
        ChangeAsync(worker, claim.Intent.RunId, claim, null, Change.Release, cancellationToken);

    private async Task<EntryClaim> ChangeAsync(StartWorker worker, Guid run, EntryClaim? claim, AdmissionAccess? grant,
        Change change, CancellationToken token) => await registration.ExecuteGuardedAsync(
            db => ApplyAsync(db, worker, run, claim, grant, change, null, token), token)
            ?? throw new ReleaseFailure("entry-failed");

    private async Task<(EntryWork Work, SqlSignalStore.History History, LocalEntryIntent Intent)> LoadAsync(
        ReleaseCatalogDbContext db, StartWorker worker, Guid run, CancellationToken token)
    {
        var scope = Scope(worker);
        registration.Binding?.Demand(worker, execution: false);
        var work = await LockAsync(db, scope, run, token) ?? throw new ReleaseFailure("missing-entry");
        var history = await new SqlSignalStore(registration).LoadAsync(db, worker.Scope, run, null, execution: false, token);
        await SqlSignalStore.CheckWorkerAsync(db, worker, history, token);
        var intent = await EntryEvidence.RestoreAsync(db, history, work, token);
        return (work, history, intent);
    }

    private static async Task CheckGrantAsync(ReleaseCatalogDbContext db, SqlSignalStore.History history,
        LocalEntryIntent intent, AdmissionAccess? grant, CancellationToken token)
    {
        var wait = intent.Wait;
        if (grant == null || grant.Action != AdmissionAction.Reply || grant.Scope != wait.Scope ||
            grant.Tenant != wait.Tenant || grant.Owner != wait.Owner || grant.Producer != wait.Producer ||
            grant.SubjectNamespace != null && grant.SubjectNamespace != history.Start.Admission.Identity.SubjectNamespace)
        {
            throw new ReleaseFailure("admission-forbidden");
        }
        var permission = await AdmissionGuards.AuthorizeAsync(db, grant, token);
        if (permission.Actor != grant.Actor)
        {
            throw new ReleaseFailure("admission-forbidden");
        }
    }

    private async Task<EntryClaim?> ApplyAsync(ReleaseCatalogDbContext db, StartWorker worker, Guid run,
        EntryClaim? claim, AdmissionAccess? grant, Change change,
        Func<SqlTransaction, SqlCommandAuthorization, CancellationToken, Task>? stage, CancellationToken token)
    {
        var gate = change is Change.Release or Change.Verify ? null :
            await SqlRunControls.GateAsync(db, Scope(worker), run, token);
        var (work, history, intent) = await LoadAsync(db, worker, run, token);
        if (change == Change.Authorize && history.Entry!.IsCommand != (stage != null))
        {
            throw new ReleaseFailure("invalid-transaction");
        }
        var scope = work.ScopeId;
        var policy = history.Entry!.Descriptor.Limits;
        var journal = await ReadJournalAsync(db, work, history, intent.Wait, token);
        var authorization = journal.Authorization;
        var receipt = journal.Receipt;
        var probes = journal.Probes;
        var last = journal.Rows.LastOrDefault();
        var facts = db.Set<EntryFact>();
        var acquire = change == Change.Acquire;
        var release = change == Change.Release;
        if (acquire && receipt != null)
        {
            return new EntryClaim(intent, Guid.Empty, work.Epoch, default, authorization, probes, receipt);
        }
        if (gate is { Stage: not "enabled" } && !(change == Change.Probe && intervention != null))
        {
            throw new ReleaseFailure("control-held");
        }
        if (change is Change.Authorize or Change.Probe or Change.Verify)
        {
            await CheckGrantAsync(db, history, intent, grant, token);
        }

        if (change == Change.Verify)
        {
            if (claim == null || claim.ClaimId != Guid.Empty || claim.ExpiresUtc != default || claim.Generation != work.Epoch ||
                claim.Intent.Wait != intent.Wait || claim.Authorization != authorization || claim.Probes != probes ||
                receipt == null || claim.Receipt != receipt)
            {
                throw new ReleaseFailure("admission-forbidden");
            }
            token.ThrowIfCancellationRequested();
            return claim with
            {
                Receipt = receipt
            };
        }

        if (work.ClaimId != null)
        {
            var owner = await facts.FindAsync([scope, run, work.Epoch, "claimed", 0], token);
            if (owner == null || owner.ClaimId != work.ClaimId)
            {
                throw new ReleaseFailure("corrupt-entry");
            }
            EntryEvidence.Check(work, owner);
        }
        var now = await NowAsync(db, token);
        if (acquire)
        {
            if (work.LeaseUntilUtc > now)
            {
                throw new ReleaseFailure("claim-busy");
            }
        }
        else if (claim == null || claim.Receipt != null || claim.Intent.Wait != intent.Wait ||
            claim.ClaimId != work.ClaimId || claim.Generation != work.Epoch ||
            claim.ExpiresUtc != work.LeaseUntilUtc || work.LeaseUntilUtc <= now || receipt != null && !release)
        {
            throw new ReleaseFailure("stale-claim");
        }
        if (intervention != null && change is Change.Authorize or Change.Probe)
        {
            DemandRecovery(worker, change, claim!, gate, history.Start.Context, history.Entry.Descriptor, journal, now);
        }
        var manual = change == Change.Authorize && intervention != null;
        var retry = manual || last?.Code == "retry-scheduled";
        if (change == Change.Authorize && authorization != null && !retry)
        {
            throw new ReleaseFailure("already-authorized");
        }
        if (!acquire && !release && (claim!.Authorization != authorization || claim.Probes != probes || claim.RetryDue != retry))
        {
            throw new ReleaseFailure("stale-claim");
        }
        if (retry && !manual)
        {
            if (authorization == null || policy.Retry == null || history.Entry.IsCommand || probes != 0 ||
                authorization.AttemptNumber >= policy.SendLimit || last!.DueUtc == null ||
                policy.Retry.ReserveRecoveryRead && authorization.AttemptNumber == policy.SendLimit - 1)
            {
                throw new ReleaseFailure("corrupt-entry");
            }
            if (last.DueUtc > now || change == Change.Probe)
            {
                throw new ReleaseFailure("entry-blocked");
            }
            if (now.AddSeconds(policy.InvocationSeconds) > authorization.DeadlineUtc)
            {
                // No further dispatch can fit. Persist the reason and retire the indexed wake before refusing the call.
                Append(db, work, journal.Rows, work.Epoch, new(journal.Rows.Count + 1, authorization.AttemptNumber,
                    authorization.AttemptId, 0, "decision", "window-exhausted", now, null, null));
                work.ClaimId = null;
                work.LeaseUntilUtc = null;
                work.WakeUtc = null;
                await db.SaveChangesAsync(token);
                return release ? claim : null;
            }
        }
        if (!release && !manual && last?.Code is "window-exhausted" or "attempt-exhausted" or "permanent" or "policy-denied")
        {
            throw new ReleaseFailure("entry-failed");
        }
        if (!release && (authorization?.DeadlineUtc <= now || probes >= policy.ProbeLimit ||
            change == Change.Probe && authorization == null))
        {
            throw new ReleaseFailure("entry-blocked");
        }
        if ((release || acquire) && receipt == null && last?.Stage is "reserved" or "probe")
        {
            var reason = last.Stage == "probe" ? "unresolved-probe" : history.Entry.IsCommand ? "awaiting-result" : "unknown-effect";
            Append(db, work, journal.Rows, last.Epoch, new(journal.Rows.Count + 1, last.Attempt,
                last.AttemptId, probes, "decision", reason, now, null, null));
        }

        var id = acquire ? Guid.NewGuid() : work.ClaimId!.Value;
        var epoch = acquire ? checked(work.Epoch + 1) : work.Epoch;
        var until = acquire || change == Change.Renew ? now.Add(worker.Lease) : work.LeaseUntilUtc!.Value;
        switch (change)
        {
            case Change.Acquire:
                facts.Add(EntryEvidence.Fact(work, "claimed", epoch, id, now));
                break;
            case Change.Authorize:
                if (authorization == null)
                {
                    facts.Add(EntryEvidence.Fact(work, "authorized", epoch, id, now));
                    authorization = new(id, now, now.AddSeconds(policy.ExpirySeconds));
                }
                else
                {
                    authorization = new(id, now, authorization.DeadlineUtc, authorization.AttemptNumber + 1,
                        authorization.FirstUtc ?? authorization.AtUtc);
                }
                Append(db, work, journal.Rows, epoch, new(journal.Rows.Count + 1, authorization.AttemptNumber,
                    id, 0, "reserved", manual ? "manual-read" : retry ? "retry" : "initial", now, null, null));
                break;
            case Change.Probe:
                facts.Add(EntryEvidence.Fact(work, "probe", epoch, id, now, ++probes));
                Append(db, work, journal.Rows, epoch, new(journal.Rows.Count + 1, authorization!.AttemptNumber,
                    authorization.AttemptId, probes, "probe", "receipt-query", now, null, null));
                break;
        }
        await db.SaveChangesAsync(token);
        if (stage != null)
        {
            var transaction = (SqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
            await stage(transaction, new(history.Entry, intent, history.Start.Context.Occurrence, id), token);
        }
        var blocked = receipt != null || authorization?.DeadlineUtc <= now || probes >= policy.ProbeLimit ||
            last?.Code is "window-exhausted" or "attempt-exhausted" or "permanent" or "policy-denied";
        DateTimeOffset? wake = release ? blocked ? null : last?.DueUtc ?? now : until;
        Guid? ownerId = release ? null : id;
        DateTimeOffset? expires = release ? null : until;
        var deadline = authorization?.DeadlineUtc ?? until;
        if (change == Change.Authorize && retry)
        {
            deadline = deadline.AddSeconds(-policy.InvocationSeconds);
        }
        if (manual && intervention!.Allowance!.UntilUtc < deadline)
        {
            deadline = intervention.Allowance.UntilUtc;
        }
        // Authorization and lookup facts roll back if either the lease or policy expired during the write.
        var affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE [workflow_publication].[EntryWork]
            SET [ClaimId]={ownerId}, [Epoch]={epoch}, [LeaseUntilUtc]={expires}, [WakeUtc]={wake}
            WHERE [ScopeId]={scope} AND [RunId]={run} AND [Epoch]={work.Epoch}
              AND ({release}=1 OR ({until}>SYSUTCDATETIME() AND {deadline}>SYSUTCDATETIME()))
              AND (({acquire}=1 AND ([ClaimId] IS NULL OR [LeaseUntilUtc]<=SYSUTCDATETIME()))
                  OR ({acquire}=0 AND [ClaimId]={work.ClaimId} AND [LeaseUntilUtc]>SYSUTCDATETIME()))
            """, token);
        token.ThrowIfCancellationRequested();
        if (affected != 1)
        {
            throw new ReleaseFailure("stale-claim");
        }
        return new EntryClaim(claim?.Intent ?? intent, id, epoch, until, authorization, probes)
        {
            RetryDue = retry && change is Change.Acquire or Change.Renew,
            IssuedUtc = change is Change.Authorize or Change.Probe ? now : null
        };
    }

    private string Scope(StartWorker worker)
    {
        if (registration.LocalEntry?.Deployment != worker.Deployment || worker.Scope != worker.Deployment.Manifest.Scope)
        {
            throw new ReleaseFailure("deployment-mismatch");
        }
        if (worker.Lease <= TimeSpan.Zero || worker.Lease > TimeSpan.FromHours(1))
        {
            throw new ReleaseFailure("invalid-lease");
        }
        return SqlReleaseStore.Address(worker.Scope);
    }

    /// <summary>Serializes protected result ingress with claims, retry scheduling and invocation reservations.</summary>
    /// <param name="db">Active catalog transaction.</param>
    /// <param name="scope">Original encoded admission scope.</param>
    /// <param name="run">Public run with a single protected entry.</param>
    /// <param name="token">Cancels the lookup.</param>
    /// <returns>The tracked entry under an update lock, or null before installation.</returns>
    internal static Task<EntryWork?> LockAsync(ReleaseCatalogDbContext db, string scope, Guid run, CancellationToken token) =>
        db.Set<EntryWork>().FromSqlInterpolated($"""
            SELECT * FROM [workflow_publication].[EntryWork] WITH (UPDLOCK)
            WHERE [ScopeId]={scope} AND [RunId]={run}
            """).SingleOrDefaultAsync(token);

    private static Task<DateTimeOffset> NowAsync(ReleaseCatalogDbContext db, CancellationToken token) =>
        db.Database.SqlQuery<DateTimeOffset>(
            $"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
}

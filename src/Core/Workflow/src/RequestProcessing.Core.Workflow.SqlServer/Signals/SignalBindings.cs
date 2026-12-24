using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.SqlServer.Admissions;
using RequestProcessing.Core.Workflow.SqlServer.Dispatch;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Releases;

namespace RequestProcessing.Core.Workflow.SqlServer.Signals;

/// <summary>Registers protected waits against known historical occurrences under deployment authority.</summary>
internal sealed partial class SqlSignalStore
{
    /// <summary>Preserves the verified admission and any installed local graph for a guarded operation.</summary>
    /// <param name="Start">Restored dispatch and confirmed state, when available.</param>
    /// <param name="Proof">Digest of the immutable admission context.</param>
    /// <param name="ConfirmedUtc">SQL time of the initial committed visit.</param>
    /// <param name="Entry">The exact approved local entry graph, absent on ordinary starts.</param>
    internal sealed record History(StartClaim Start, string Proof, DateTimeOffset? ConfirmedUtc, VerifiedEntryPlan? Entry);

    /// <summary>Records one host association only for the original admission and a known occurrence.</summary>
    /// <param name="wait">Trusted association from operation setup.</param>
    /// <param name="parkingLifetime">Maximum time an early result may await its initial confirmation.</param>
    /// <param name="token">Cancels uncommitted work.</param>
    /// <returns>Completion after committing the immutable association or verifying its exact replay.</returns>
    internal Task RegisterAsync(SignalWaitSpec wait, TimeSpan parkingLifetime, CancellationToken token) =>
        registration.ExecuteGuardedAsync(db => InstallAsync(db, wait, parkingLifetime, false, token), token);

    /// <summary>Installs the protected wait in the same transaction as any required entry obligation.</summary>
    /// <param name="db">Caller-owned setup transaction.</param>
    /// <param name="wait">Original authority and exact terminal result binding.</param>
    /// <param name="parkingLifetime">Maximum early parking duration.</param>
    /// <param name="entry">True only for dedicated local operation registration.</param>
    /// <param name="token">Cancels uncommitted work.</param>
    /// <returns>The matching protected association.</returns>
    internal async Task<SignalWait> InstallAsync(ReleaseCatalogDbContext db, SignalWaitSpec wait,
        TimeSpan parkingLifetime, bool entry, CancellationToken token)
    {
        if (!entry)
        {
            wait.Validate();
        }
        var allowed = await db.Database.SqlQuery<int>(
            $"SELECT COALESCE(HAS_PERMS_BY_NAME('workflow_publication.SignalWaits','OBJECT','INSERT'),0) AS [Value]")
            .SingleAsync(token);
        var specification = JsonSerializer.SerializeToUtf8Bytes(wait);
        if (allowed != 1 || specification.Length > 8192 ||
            parkingLifetime <= TimeSpan.Zero || parkingLifetime > TimeSpan.FromDays(1))
        {
            throw new ReleaseFailure("admission-forbidden");
        }

        var scope = SqlReleaseStore.Address(wait.Scope);
        var run = wait.Target.Run;
        var work = await LockAsync(db, scope, run, token);
        var history = await LoadAsync(db, wait.Scope, run, work, execution: false, token);
        if (history.Entry is { } plan)
        {
            wait.ValidateEntry(plan);
        }
        var start = history.Start;
        if (entry != (history.Entry != null) || start.Admission.Identity.Owner != wait.Owner || start.Admission.Binding.Placement != wait.Target.Placement ||
            start.Context.Tenant != wait.Tenant || start.Context.Correlation != wait.Correlation ||
            !await KnownVisitAsync(db, history, work, wait, token))
        {
            throw new ReleaseFailure("admission-forbidden");
        }

        var reference = Encode(wait.Reference);
        var digest = BindingDigest(history.Proof, specification, parkingLifetime.Ticks);
        var existing = await db.Set<SignalWait>().FindAsync([scope, reference], token);
        if (existing != null)
        {
            if (existing.EvidenceDigest != digest || RestoreWait(existing, history) != wait)
            {
                throw new ReleaseFailure("signal-conflict");
            }
            return existing;
        }
        await SqlReleaseAuthoring.DemandAvailableAsync(db, scope, start.Admission.Selection.Metadata.Deployment.Target, token, admitted: true);
        if (work == null)
        {
            db.Add(new SignalWork
            {
                ScopeId = scope,
                RunId = run,
                GroupId = wait.Target.Placement.GroupId,
                Generation = wait.Target.Placement.Generation,
                ConfigurationDigest = start.Admission.Selection.Metadata.Digest
            });
        }
        var binding = new SignalWait
        {
            ScopeId = scope,
            RunId = run,
            Reference = reference,
            Specification = specification,
            ParkingTicks = parkingLifetime.Ticks,
            EvidenceDigest = digest
        };
        db.Add(binding);
        await db.SaveChangesAsync(token);
        token.ThrowIfCancellationRequested();
        return binding;
    }

    private static async Task<bool> KnownVisitAsync(ReleaseCatalogDbContext db, History history, SignalWork? work,
        SignalWaitSpec wait, CancellationToken token)
    {
        var visit = wait.Target.Visit;
        if (wait.IsInitial)
        {
            return visit == $"start/{history.Start.Context.Occurrence:N}";
        }
        if (history.Start.Confirmation is not { } initial)
        {
            return false;
        }
        if (visit == initial.VisitId)
        {
            return true;
        }
        if (work == null)
        {
            return false;
        }
        // Older protected decisions may arrive late. They remain bound to their original visit.
        var current = await LatestAsync(db, work, history, token);
        return visit == current?.NextVisitId || await db.Set<SignalFact>().AnyAsync(x =>
            x.ScopeId == work.ScopeId && x.RunId == work.RunId && x.Stage == "reserved" && x.VisitId == visit, token);
    }

    /// <summary>Serializes reservation and intervention against the same run, including an absent row.</summary>
    /// <param name="db">Transaction with serializable isolation.</param>
    /// <param name="scope">Catalog and environment.</param>
    /// <param name="run">Public run identifier.</param>
    /// <param name="token">Cancels the lock request.</param>
    /// <returns>Original ordered work if installed.</returns>
    internal static Task<SignalWork?> LockAsync(ReleaseCatalogDbContext db, string scope, Guid run, CancellationToken token) =>
        db.Set<SignalWork>().FromSqlInterpolated($"""
            SELECT * FROM [workflow_publication].[SignalWork] WITH (UPDLOCK)
            WHERE [ScopeId]={scope} AND [RunId]={run}
            """).SingleOrDefaultAsync(token);

    /// <summary>Restricts candidate discovery to the installed qualifiers before applying any batch limit.</summary>
    /// <param name="db">Catalog used to discover due or pending work.</param>
    /// <param name="binding">Optional physical assignment of this host.</param>
    /// <param name="worker">Original deployment and placement being scanned.</param>
    /// <param name="execution">True for native signal repair, false for entry delivery.</param>
    /// <returns>Original dispatches eligible for the caller's tenant and workload.</returns>
    internal static IQueryable<StartDispatch> Dispatches(ReleaseCatalogDbContext db, PlacementBinding? binding,
        StartWorker worker, bool execution)
    {
        var starts = db.Set<StartDispatch>();
        if (binding == null)
        {
            return starts;
        }
        binding.Demand(worker, execution);
        var tenant = binding.Installation.Tenant;
        var workload = binding.Installation.Workload;
        return starts.Where(start => start.Tenant == tenant && start.Workload == workload);
    }

    /// <summary>Checks the original admission and dispatch, including the installed profile for entry starts.</summary>
    /// <param name="db">Guarded transaction containing the start.</param>
    /// <param name="scope">Trusted release boundary.</param>
    /// <param name="run">Public run to restore.</param>
    /// <param name="work">Existing signal progress when checking a registered wait.</param>
    /// <param name="execution">True for a continuation worker, false for setup and owner delivery.</param>
    /// <param name="token">Cancels pending reads.</param>
    /// <returns>Checked start facts and exact historical deployment.</returns>
    internal async Task<History> LoadAsync(ReleaseCatalogDbContext db, ReleaseScope scope, Guid run,
        SignalWork? work, bool execution, CancellationToken token)
    {
        var id = SqlReleaseStore.Address(scope);
        var row = await db.Set<StartDispatch>().FindAsync([id, run], token) ?? throw new ReleaseFailure("missing-start");
        var (admission, _, proof) = await SqlCaseAdmissionStore.RestoreStartAsync(db, scope, row, token, registration.LocalEntry);
        if (work != null && (work.GroupId != admission.Binding.Placement.GroupId ||
            work.Generation != admission.Binding.Placement.Generation || work.ConfigurationDigest != admission.Selection.Metadata.Digest))
        {
            throw new ReleaseFailure("corrupt-signal");
        }
        var facts = db.Set<StartDispatchFact>();
        var authorized = await facts.FindAsync([id, run, "authorized"], token);
        var confirmed = await facts.FindAsync([id, run, "confirmed"], token);
        var start = StartEvidence.Restore(row, admission, proof, authorized, confirmed);
        var metadata = admission.Selection.Metadata;
        Binding?.Demand(PlacementOrigin.From(start), metadata.Deployment, execution);
        var entry = metadata.Manifest.Slots.Count == 0 ? null : await SqlReleaseStore.ReadLocalEntryAsync(db,
            registration.LocalEntry ?? throw new ReleaseFailure("deployment-mismatch"), metadata.Deployment, token);
        return new(start, row.EvidenceDigest, confirmed?.AtUtc, entry);
    }

    private static byte[] Encode(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        return [(byte)bytes.Length, .. bytes];
    }

    private static Task<DateTimeOffset> NowAsync(ReleaseCatalogDbContext db, CancellationToken token) =>
        db.Database.SqlQuery<DateTimeOffset>(
            $"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
}

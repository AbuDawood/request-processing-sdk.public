using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Admissions;
using RequestProcessing.Core.Workflow.Events;
using RequestProcessing.Core.Workflow.SqlServer.Events;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Placement;
using RequestProcessing.Core.Workflow.SqlServer.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Timers;

namespace RequestProcessing.Core.Workflow.SqlServer.Dispatch;

/// <summary>Serializes the short ownership decisions for one immutable pending start at a time.</summary>
/// <param name="registration">Trusted directory containing the admission and its deployment.</param>
internal sealed class SqlStartDispatchStore(ReleaseCatalogRegistration registration) : IStartDispatchStore, IPlacementProvider
{
    /// <summary>Gets the trusted binding retained by this catalog registration.</summary>
    public PlacementBinding? Binding => registration.Binding;

    private enum Change
    {
        Acquire,
        Renew,
        Release,
        Authorize,
        Confirm
    }

    /// <summary>Claims an available start or recovers its already confirmed result without a new lease.</summary>
    /// <param name="worker">Installed deployment and placement.</param>
    /// <param name="runId">Admitted public run.</param>
    /// <param name="cancellationToken">Cancels uncommitted work.</param>
    /// <returns>Verified original context, claim and previous evidence.</returns>
    public Task<StartClaim> AcquireAsync(StartWorker worker, Guid runId, CancellationToken cancellationToken) =>
        ApplyAsync(worker, runId, Change.Acquire, null, null, null, cancellationToken);

    /// <summary>Extends the current lease only while the original token remains eligible.</summary>
    /// <param name="worker">Installed deployment and placement.</param>
    /// <param name="claim">Original live claim.</param>
    /// <param name="cancellationToken">Cancels uncommitted work.</param>
    /// <returns>The original claim with its database-clock expiry.</returns>
    public Task<StartClaim> RenewAsync(StartWorker worker, StartClaim claim, CancellationToken cancellationToken) =>
        ApplyAsync(worker, claim.Admission.Receipt.RunId, Change.Renew, claim, null, null, cancellationToken);

    /// <summary>Ends a live lease without disturbing any committed authorization.</summary>
    /// <param name="worker">Installed deployment and placement.</param>
    /// <param name="claim">Original live claim.</param>
    /// <param name="cancellationToken">Cancels uncommitted work.</param>
    /// <returns>Completion after the conditional release.</returns>
    public Task ReleaseAsync(StartWorker worker, StartClaim claim, CancellationToken cancellationToken) =>
        ApplyAsync(worker, claim.Admission.Receipt.RunId, Change.Release, claim, null, null, cancellationToken);

    /// <summary>Records a unique authorization before any provider call can be attempted.</summary>
    /// <param name="worker">Installed deployment and placement.</param>
    /// <param name="claim">Original live claim without a previous send right.</param>
    /// <param name="reference">Stable reference independently checked against durable evidence.</param>
    /// <param name="cancellationToken">Cancels uncommitted work.</param>
    /// <returns>Completion only for a newly committed send right.</returns>
    public Task AuthorizeAsync(StartWorker worker, StartClaim claim, string reference, CancellationToken cancellationToken) =>
        ApplyAsync(worker, claim.Admission.Receipt.RunId, Change.Authorize, claim, reference, null, cancellationToken);

    /// <summary>Links one committed initial visit to the authorization and closes the lease atomically.</summary>
    /// <param name="worker">Installed deployment and placement.</param>
    /// <param name="claim">Live owner of the authorized start or its reconciliation.</param>
    /// <param name="confirmation">Provider observation for this start.</param>
    /// <param name="cancellationToken">Cancels uncommitted work.</param>
    /// <returns>Completion after committing the fenced result.</returns>
    public Task ConfirmAsync(StartWorker worker, StartClaim claim, StartConfirmation confirmation, CancellationToken cancellationToken) =>
        ApplyAsync(worker, claim.Admission.Receipt.RunId, Change.Confirm, claim, null, confirmation, cancellationToken);

    private Task<StartClaim> ApplyAsync(StartWorker worker, Guid runId, Change change, StartClaim? claim, string? proposed,
        StartConfirmation? result, CancellationToken token) => registration.ExecuteGuardedAsync(async db =>
    {
        if (worker.Lease <= TimeSpan.Zero || worker.Lease > TimeSpan.FromHours(1))
        {
            throw new ReleaseFailure("invalid-lease");
        }
        var scope = SqlReleaseStore.Address(worker.Scope);
        // Lock the single dispatch before examining the history or sampling the clock.
        var row = await db.Set<StartDispatch>().FromSqlInterpolated($"""
            SELECT * FROM [workflow_publication].[StartDispatches] WITH (UPDLOCK)
            WHERE [ScopeId]={scope} AND [RunId]={runId}
            """).AsNoTracking().SingleOrDefaultAsync(token) ?? throw new ReleaseFailure("missing-start");
        var (admission, input, proof) = await SqlCaseAdmissionStore.RestoreStartAsync(db, worker.Scope, row, token,
            registration.LocalEntry, registration.Timed);
        if (admission.Binding.Placement != worker.Placement)
        {
            throw new ReleaseFailure("placement-forbidden");
        }
        var metadata = admission.Selection.Metadata;
        if (metadata.Deployment != worker.Deployment || metadata.Digest != worker.ConfigurationDigest ||
            (metadata.IsTimed
                ? registration.Timed?.Deployment != worker.Deployment || Binding == null
                : metadata.Manifest.Slots.Count != 0 && registration.LocalEntry?.Deployment != worker.Deployment))
        {
            throw new ReleaseFailure("deployment-mismatch");
        }
        var timed = metadata.IsTimed ? registration.Timed : null;
        var entry = metadata.Manifest.Slots.Count == 0 || metadata.IsTimed ? null :
            await SqlReleaseStore.ReadLocalEntryAsync(db, registration.LocalEntry!, worker.Deployment, token);
        var facts = db.Set<StartDispatchFact>();
        var authorized = await facts.FindAsync([scope, runId, "authorized"], token);
        var confirmed = await facts.FindAsync([scope, runId, "confirmed"], token);
        var current = StartEvidence.Restore(row, admission, proof, authorized, confirmed);
        Binding?.Demand(PlacementOrigin.From(current), worker.Deployment, true);
        var membership = new PlacementRequest(worker.Scope, worker.Deployment.Target.Id, row.Tenant, row.Workload);
        await SqlPlacementReader.CheckAsync(db, membership, worker.Placement, metadata.Digest, true, token);
        if (change == Change.Acquire && confirmed != null)
        {
            return current;
        }

        var now = await db.Database.SqlQuery<DateTimeOffset>(
            $"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
        if (change == Change.Acquire)
        {
            if (row.LeaseUntilUtc > now)
            {
                throw new ReleaseFailure("claim-busy");
            }
        }
        else if (claim == null || row.ClaimId == null || row.LeaseUntilUtc <= now || !Matches(current, claim, input))
        {
            throw new ReleaseFailure("stale-claim");
        }

        if (change == Change.Renew && claim!.Reference != current.Reference)
        {
            throw new ReleaseFailure("stale-claim");
        }
        if (change is Change.Authorize or Change.Confirm)
        {
            var reference = current.ProviderReference();
            if (change == Change.Authorize)
            {
                if (authorized != null)
                {
                    throw new ReleaseFailure("already-authorized");
                }
                if (proposed != reference || claim!.Reference != null)
                {
                    throw new ReleaseFailure("invalid-reference");
                }
            }
            else
            {
                if (authorized == null || claim!.Reference != reference || result == null)
                {
                    throw new ReleaseFailure("invalid-confirmation");
                }
                result.Verify(reference);
                if (timed != null)
                {
                    if (result.State != timed.Graph.Start || current.Reference != reference)
                    {
                        throw new ReleaseFailure("invalid-confirmation");
                    }
                    SqlTimedWorkflow.Bootstrap(db, timed, current, result, now);
                }
                else if (entry == null)
                {
                    await CheckStateAsync(db, scope, worker.Deployment, result.State, token);
                }
                else if (result.State != entry.RequestState || !entry.Graph.States.ContainsKey(result.State))
                {
                    throw new ReleaseFailure("invalid-confirmation");
                }
            }
            facts.Add(StartEvidence.Fact(row, now, reference, authorized, result));
            if (change == Change.Confirm)
            {
                await SqlWorkflowEvents.PublishAsync(db, registration.Events, admission, current.Context.Tenant,
                    current.Context.Correlation, current.Context.Occurrence, now,
                    static (run, release) => new RunStartedV1(run, release), token);
            }
            await db.SaveChangesAsync(token);
        }

        var acquire = change == Change.Acquire;
        var close = change is Change.Confirm or Change.Release;
        Guid? nextId = acquire ? Guid.NewGuid() : close ? null : row.ClaimId;
        var epoch = acquire ? checked(row.Epoch + 1) : row.Epoch;
        DateTimeOffset? until = change is Change.Acquire or Change.Renew ? now.Add(worker.Lease) : close ? null : row.LeaseUntilUtc;
        // The clock may have advanced during validation or insertion. A failed final fence rolls back the fact too.
        var affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE [workflow_publication].[StartDispatches]
            SET [ClaimId]={nextId}, [Epoch]={epoch}, [LeaseUntilUtc]={until}
            WHERE [ScopeId]={scope} AND [RunId]={runId} AND [Epoch]={row.Epoch}
              AND ({close}=1 OR {until ?? now}>SYSUTCDATETIME())
              AND (({acquire}=1 AND ([ClaimId] IS NULL OR [LeaseUntilUtc]<=SYSUTCDATETIME()))
                OR ({acquire}=0 AND [ClaimId]={row.ClaimId} AND [LeaseUntilUtc]>SYSUTCDATETIME()))
            """, token);
        // A cancellation observed before commit rolls back both the fact and its final fence.
        token.ThrowIfCancellationRequested();
        if (affected != 1)
        {
            throw new ReleaseFailure("stale-claim");
        }
        return acquire
            ? current with
            {
                ClaimId = nextId!.Value,
                Generation = epoch,
                ExpiresUtc = until!.Value
            }
            : claim! with
            {
                ExpiresUtc = until ?? default
            };
    }, token);

    private static bool Matches(StartClaim current, StartClaim supplied, byte[] input)
    {
        var expected = current.Admission;
        var actual = supplied.Admission;
        return supplied.ClaimId == current.ClaimId && supplied.Generation == current.Generation &&
            supplied.ExpiresUtc == current.ExpiresUtc && supplied.Context == current.Context &&
            supplied.Confirmation == null && current.Confirmation == null &&
            actual.Identity == expected.Identity && actual.Purpose == expected.Purpose && actual.Receipt == expected.Receipt &&
            actual.Binding == expected.Binding && actual.Eligibility == expected.Eligibility && actual.RuleRevision == expected.RuleRevision &&
            actual.Selection.Receipt == expected.Selection.Receipt && actual.Selection.Guard == expected.Selection.Guard &&
            actual.Selection.Metadata.Deployment == expected.Selection.Metadata.Deployment && supplied.MatchesInput(input);
    }

    private static async Task CheckStateAsync(ReleaseCatalogDbContext db, string scope, DeploymentPin pin,
        string state, CancellationToken token)
    {
        var row = await db.Set<PublishedArtifact>().AsNoTracking().Where(x =>
            x.ScopeId == scope && x.ReleaseId == pin.Target.Id && x.ReleaseVersion == pin.Target.Version)
            .Select(x => new { x.Source, x.Format }).SingleAsync(token);
        var plan = new WorkflowCompiler().Compile(row.Source, row.Format).Plan;
        if (plan == null || plan.Digest != pin.ReleaseDigest || state != plan.Start || plan.States[state].IsTerminal)
        {
            throw new ReleaseFailure("invalid-confirmation");
        }
    }
}

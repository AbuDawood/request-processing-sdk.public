using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

namespace RequestProcessing.Core.Workflow.SqlServer.Releases;

/// <summary>Claims machine and release revisions in one local transaction.</summary>
/// <param name="registration">Validated SQL allocation.</param>
internal sealed class SqlReleaseStore(ReleaseCatalogRegistration registration) : IReleaseStore
{
    /// <summary>Encodes two validated segments using a separator excluded from their alphabet.</summary>
    /// <param name="scope">Trusted catalog coordinates.</param>
    /// <returns>One unambiguous scoped key.</returns>
    internal static string Address(ReleaseScope scope) => $"{scope.Environment}/{scope.Catalog}";

    /// <summary>Reads the stored artifact together with its referenced machine digest.</summary>
    /// <param name="scope">Authorized catalog.</param>
    /// <param name="key">Exact revision.</param>
    /// <param name="cancellationToken">Cancels pending work.</param>
    /// <returns>The unverified record or null if the release is absent.</returns>
    public Task<ReleaseArtifact?> FindAsync(ReleaseScope scope, ReleaseKey key, CancellationToken cancellationToken) =>
        registration.ExecuteAsync(db => LoadAsync(db, scope, key, cancellationToken), cancellationToken);

    /// <summary>Reads the immutable release while its lifecycle or claim is protected.</summary>
    /// <param name="db">Caller-owned catalog transaction.</param>
    /// <param name="scope">Authorized catalog.</param>
    /// <param name="key">Exact revision.</param>
    /// <param name="cancellationToken">Cancels pending work.</param>
    /// <returns>The stored artifact, or null for an unclaimed revision.</returns>
    internal static async Task<ReleaseArtifact?> LoadAsync(ReleaseCatalogDbContext db, ReleaseScope scope, ReleaseKey key,
        CancellationToken cancellationToken)
    {
        var owner = Address(scope);
        var row = await db.Set<PublishedArtifact>().AsNoTracking().SingleOrDefaultAsync(x =>
            x.ScopeId == owner && x.ReleaseId == key.Id && x.ReleaseVersion == key.Version, cancellationToken);
        if (row is null)
        {
            return null;
        }
        var machine = await db.Set<MachineRevision>().FindAsync([owner, row.MachineId, row.MachineVersion], cancellationToken);
        if (machine is null || row.ScopeId != owner || machine.ScopeId != owner || row.MachineId != machine.MachineId)
        {
            throw new ReleaseFailure("corrupt-artifact");
        }
        return new(scope, new(row.ReleaseId, row.ReleaseVersion), row.Digest, row.MachineId, row.MachineVersion,
            machine.Digest, row.Reader, row.Graph, row.Source, row.Format, row.SourceDigest, row.Publisher, row.Reason, row.AtUtc);
    }

    /// <summary>Checks the stored entry and its installed executable on the caller's transaction.</summary>
    /// <param name="db">Open scoped catalog.</param>
    /// <param name="profile">Local installation approved independently of the stored evidence.</param>
    /// <param name="pin">Deployment retained by the admission.</param>
    /// <param name="token">Cancels the catalog read.</param>
    /// <returns>Exact request and terminal outcome from the verified artifact.</returns>
    internal static async Task<VerifiedEntryPlan> ReadLocalEntryAsync(ReleaseCatalogDbContext db,
        LocalEntryProfile profile, DeploymentPin pin, CancellationToken token)
    {
        if (profile.Deployment != pin)
        {
            throw new ReleaseFailure("deployment-mismatch");
        }
        var artifact = await LoadAsync(db, profile.Manifest.Route.Scope, pin.Target, token)
            ?? throw new ReleaseFailure("missing-release");
        return profile.Verify(artifact);
    }

    /// <summary>Rebuilds the selected timed graph in the same catalog transaction as the worker.</summary>
    /// <param name="db">Scoped catalog and current transaction.</param>
    /// <param name="plan">Independent service and timing installation.</param>
    /// <param name="pin">Historical deployment protected by this transaction.</param>
    /// <param name="token">Cancels pending reads.</param>
    /// <returns>Verified task, graph and policy for the original deployment.</returns>
    internal static async Task<VerifiedTimedPlan> ReadTimedAsync(ReleaseCatalogDbContext db,
        VerifiedTimedPlan plan, DeploymentPin pin, CancellationToken token)
    {
        if (plan.Deployment != pin)
        {
            throw new ReleaseFailure("deployment-mismatch");
        }
        var artifact = await LoadAsync(db, plan.Manifest.Route.Scope, pin.Target, token)
            ?? throw new ReleaseFailure("missing-release");
        return plan.Verify(artifact);
    }

    /// <summary>Claims both keys or returns the existing release. Rejects a conflicting machine when the release is new.</summary>
    /// <param name="candidate">Validated publication.</param>
    /// <param name="cancellationToken">Cancels pending work.</param>
    /// <returns>The committed winner, including its original provenance.</returns>
    public Task<ReleaseArtifact> ClaimAsync(ReleaseArtifact candidate, CancellationToken cancellationToken) =>
        registration.ExecuteGuardedAsync(async db =>
        {
            await SqlReleaseAuthoring.DemandDirectAsync(db, candidate.Scope, candidate.Key, cancellationToken);
            return await ClaimAsync(db, candidate, cancellationToken);
        }, cancellationToken);

    /// <summary>Claims both immutable keys inside the transaction that authorized this publication.</summary>
    /// <param name="db">Caller-owned catalog transaction.</param>
    /// <param name="candidate">Validated publication.</param>
    /// <param name="cancellationToken">Cancels pending work.</param>
    /// <param name="requireNew">Rejects any earlier claim when issuing a new reviewed publication receipt.</param>
    /// <returns>The original artifact for the key, or the newly claimed publication.</returns>
    internal static async Task<ReleaseArtifact> ClaimAsync(ReleaseCatalogDbContext db, ReleaseArtifact candidate,
        CancellationToken cancellationToken, bool requireNew = false)
    {
        var owner = Address(candidate.Scope);
        var existing = await LoadAsync(db, candidate.Scope, candidate.Key, cancellationToken);
        if (existing != null)
        {
            return requireNew ? throw new ReleaseFailure("release-conflict") : existing;
        }
        var machine = await db.Set<MachineRevision>().FindAsync(
            [owner, candidate.MachineId, candidate.MachineVersion], cancellationToken);
        if (machine is null)
        {
            db.Add(new MachineRevision
            {
                ScopeId = owner,
                MachineId = candidate.MachineId,
                MachineVersion = candidate.MachineVersion,
                Digest = candidate.MachineDigest
            });
            await db.SaveChangesAsync(cancellationToken);
        }
        else if (machine.Digest != candidate.MachineDigest)
        {
            throw new ReleaseFailure("machine-conflict");
        }
        db.Add(new PublishedArtifact
        {
            ScopeId = owner,
            ReleaseId = candidate.Key.Id,
            ReleaseVersion = candidate.Key.Version,
            MachineId = candidate.MachineId,
            MachineVersion = candidate.MachineVersion,
            Digest = candidate.Digest,
            Reader = candidate.Reader,
            Graph = candidate.Graph,
            Source = candidate.Source,
            Format = candidate.Format,
            SourceDigest = candidate.SourceDigest,
            Publisher = candidate.Publisher,
            Reason = candidate.Reason,
            AtUtc = candidate.AtUtc
        });
        await db.SaveChangesAsync(cancellationToken);
        return candidate;
    }
}

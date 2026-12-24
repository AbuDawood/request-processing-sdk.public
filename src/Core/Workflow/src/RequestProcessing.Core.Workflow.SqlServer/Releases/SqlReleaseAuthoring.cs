using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

namespace RequestProcessing.Core.Workflow.SqlServer.Releases;

/// <summary>Serializes draft edits and lifecycle decisions with immutable claims and current route changes.</summary>
/// <param name="registration">Verified SQL installation for this catalog.</param>
/// <param name="authority">Host authorizer and verifier of independent placement evidence.</param>
internal sealed class SqlReleaseAuthoring(ReleaseCatalogRegistration registration, IAuthoringAuthority authority)
    : IReleaseAuthoringStore
{
    private static async Task<bool> InstalledAsync(ReleaseCatalogDbContext db, CancellationToken ct)
    {
        // Only an exact, populated historical prefix can use the pre-authoring operations.
        // Missing permissions, unknown migrations or a partially installed latest schema fail closed.
        var model = db.Database.GetMigrations().ToArray();
        var installed = await db.Database.SqlQuery<string>(
            $"SELECT [MigrationId] AS [Value] FROM [workflow_publication].[__EFMigrationsHistory]")
            .OrderBy(x => x).ToArrayAsync(ct);
        if (installed.Length == 0 || !installed.SequenceEqual(model.Take(installed.Length), StringComparer.Ordinal) ||
            model.Length < 10 || model[8] != "20261217144515_ScheduleTimedTasks" || model[9] != "20261217160943_ReviewReleases")
        {
            throw new ReleaseFailure("authoring-unavailable");
        }
        return installed.Length >= 10;
    }

    private static async Task RequireInstalledAsync(ReleaseCatalogDbContext db, CancellationToken ct)
    {
        if (!await InstalledAsync(db, ct))
        {
            throw new ReleaseFailure("authoring-unavailable");
        }
    }

    /// <summary>Prevents a direct claim from bypassing review of a reserved key.</summary>
    /// <param name="db">Current serializable transaction.</param>
    /// <param name="scope">Catalog of the direct publication.</param>
    /// <param name="key">Requested immutable revision.</param>
    /// <param name="ct">Cancels pending reads.</param>
    /// <returns>Completion when the direct path may claim this revision.</returns>
    internal static async Task DemandDirectAsync(ReleaseCatalogDbContext db, ReleaseScope scope, ReleaseKey key,
        CancellationToken ct)
    {
        if (await InstalledAsync(db, ct) && await Drafts(db, SqlReleaseStore.Address(scope), key).AnyAsync(ct))
        {
            throw new ReleaseFailure("draft-reserved");
        }
    }

    /// <summary>Guards new selection and admission, or a new input for a previously admitted run.</summary>
    /// <param name="db">Current serializable transaction.</param>
    /// <param name="owner">Original catalog address.</param>
    /// <param name="key">Exact release from the selection or admitted run.</param>
    /// <param name="ct">Cancels pending reads.</param>
    /// <param name="admitted">Allows a retired release to drain its existing runs.</param>
    /// <returns>Completion when the current stage permits the requested work.</returns>
    internal static async Task DemandAvailableAsync(ReleaseCatalogDbContext db, string owner, ReleaseKey key,
        CancellationToken ct, bool admitted = false)
    {
        if (!await InstalledAsync(db, ct))
        {
            return;
        }
        var stages = await History(db, owner, key).Select(x => x.Stage).ToListAsync(ct);
        if (stages.Contains("Archived"))
        {
            throw new ReleaseFailure("release-archived");
        }
        if (!admitted && stages.Contains("Retired"))
        {
            throw new ReleaseFailure("release-retired");
        }
    }

    private static IQueryable<DraftRevision> Drafts(ReleaseCatalogDbContext db, string owner, ReleaseKey key) =>
        db.Set<DraftRevision>().AsNoTracking().Where(x => x.ScopeId == owner && x.ReleaseId == key.Id &&
            x.ReleaseVersion == key.Version);

    private static IQueryable<ReleaseLifecycle> History(ReleaseCatalogDbContext db, string owner, ReleaseKey key) =>
        db.Set<ReleaseLifecycle>().AsNoTracking().Where(x => x.ScopeId == owner && x.ReleaseId == key.Id &&
            x.ReleaseVersion == key.Version);

    private static Task<DateTimeOffset> NowAsync(ReleaseCatalogDbContext db, CancellationToken ct) =>
        db.Database.SqlQuery<DateTimeOffset>(
            $"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(ct);

    private static string Digest(string source) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)));

    private static DraftRecord Record(ReleaseScope scope, DraftRevision row)
    {
        if (row.SourceDigest != Digest(row.Source))
        {
            throw new ReleaseFailure("corrupt-draft");
        }
        return new(new(scope, new(row.ReleaseId, row.ReleaseVersion), row.Revision - 1, row.ChangeId, row.Format,
            row.Source, row.Actor, row.Reason), row.Revision, row.SourceDigest, row.AtUtc);
    }

    /// <summary>Appends an edit only at the expected revision of an unpublished key.</summary>
    /// <param name="edit">Authorized immutable edit and expected prior revision.</param>
    /// <param name="ct">Cancels uncommitted work.</param>
    /// <returns>The saved revision, including its original provenance on replay.</returns>
    public Task<DraftRecord> SaveAsync(DraftEdit edit, CancellationToken ct) =>
        registration.ExecuteGuardedAsync(async db =>
        {
            authority.Demand(edit.Scope, edit.Key, "save", edit.Actor);
            await RequireInstalledAsync(db, ct);
            var owner = SqlReleaseStore.Address(edit.Scope);
            var original = await db.Set<DraftRevision>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.ScopeId == owner && x.ChangeId == edit.ChangeId, ct);
            if (original != null)
            {
                var receipt = Record(edit.Scope, original);
                return receipt.Edit == edit ? receipt : throw new ReleaseFailure("change-conflict");
            }
            var current = await Drafts(db, owner, edit.Key).MaxAsync(x => (long?)x.Revision, ct) ?? 0;
            if (current != edit.ExpectedRevision || current == long.MaxValue)
            {
                throw new ReleaseFailure("stale-draft");
            }
            if (await db.Set<PublishedArtifact>().AnyAsync(x => x.ScopeId == owner &&
                x.ReleaseId == edit.Key.Id && x.ReleaseVersion == edit.Key.Version, ct))
            {
                throw new ReleaseFailure("release-conflict");
            }
            var row = new DraftRevision
            {
                ScopeId = owner,
                ReleaseId = edit.Key.Id,
                ReleaseVersion = edit.Key.Version,
                Revision = current + 1,
                Format = edit.Format,
                Source = edit.Source,
                SourceDigest = Digest(edit.Source),
                Actor = edit.Actor,
                Reason = edit.Reason,
                ChangeId = edit.ChangeId,
                AtUtc = await NowAsync(db, ct)
            };
            db.Add(row);
            await db.SaveChangesAsync(ct);
            return Record(edit.Scope, row);
        }, ct);

    /// <summary>Reads the requested historical revision or the latest saved edit.</summary>
    /// <param name="scope">Authorized catalog.</param>
    /// <param name="key">Exact publication key.</param>
    /// <param name="revision">Explicit revision or null for latest.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The original edit, or null if absent.</returns>
    public Task<DraftRecord?> ReadAsync(ReleaseScope scope, ReleaseKey key, long? revision, CancellationToken ct) =>
        registration.ExecuteGuardedAsync(async db =>
        {
            await RequireInstalledAsync(db, ct);
            var drafts = Drafts(db, SqlReleaseStore.Address(scope), key);
            var row = revision.HasValue ? await drafts.SingleOrDefaultAsync(x => x.Revision == revision, ct) :
                await drafts.OrderByDescending(x => x.Revision).FirstOrDefaultAsync(ct);
            return row == null ? null : Record(scope, row);
        }, ct);

    private static Task<ReleaseLifecycle?> PreviousAsync(ReleaseCatalogDbContext db, string owner, Guid changeId,
        CancellationToken ct) =>
        db.Set<ReleaseLifecycle>().AsNoTracking().SingleOrDefaultAsync(x => x.ScopeId == owner && x.ChangeId == changeId, ct);

    /// <summary>Checks the exact saved revision and claims its release and review receipt in one commit.</summary>
    /// <param name="review">Authorized review of the original bytes and installation.</param>
    /// <param name="create">Recompiles the draft against current pins for a new claim.</param>
    /// <param name="ct">Cancels uncommitted work.</param>
    /// <returns>The claimed artifact with its first publication provenance.</returns>
    public Task<ReleaseArtifact> PublishAsync(DraftReview review, Func<ReleaseArtifact> create, CancellationToken ct) =>
        registration.ExecuteGuardedAsync(async db =>
        {
            authority.Demand(review.Scope, review.Key, "publish", review.Publisher);
            await RequireInstalledAsync(db, ct);
            var owner = SqlReleaseStore.Address(review.Scope);
            var previous = await PreviousAsync(db, owner, review.ChangeId, ct);
            if (previous != null)
            {
                if (previous.Stage != "Published" || previous.ReleaseId != review.Key.Id ||
                    previous.ReleaseVersion != review.Key.Version || previous.DraftRevision != review.Revision ||
                    previous.ReviewDigest != review.ReviewDigest || previous.Actor != review.Publisher || previous.Reason != review.Reason)
                {
                    throw new ReleaseFailure("change-conflict");
                }
                var original = await SqlReleaseStore.LoadAsync(db, review.Scope, review.Key, ct);
                if (original == null || original.Scope != review.Scope || original.Key != review.Key ||
                    original.SourceDigest != review.SourceDigest || original.Digest != previous.PlanDigest ||
                    original.Publisher != previous.Actor || original.Reason != previous.Reason || original.AtUtc != previous.AtUtc)
                {
                    throw new ReleaseFailure("corrupt-artifact");
                }
                return original;
            }

            var draft = await Drafts(db, owner, review.Key).OrderByDescending(x => x.Revision).FirstOrDefaultAsync(ct);
            if (draft == null || draft.Revision != review.Revision)
            {
                throw new ReleaseFailure("stale-draft");
            }
            var candidate = create();
            ReleaseAuthoring.VerifyReview(Record(review.Scope, draft), review, candidate,
                authority.Resolve(review.Scope, review.Key));
            var winner = await SqlReleaseStore.ClaimAsync(db, candidate, ct, requireNew: true);
            db.Add(new ReleaseLifecycle
            {
                ScopeId = owner,
                ReleaseId = review.Key.Id,
                ReleaseVersion = review.Key.Version,
                Stage = "Published",
                DraftRevision = review.Revision,
                PlanDigest = candidate.Digest,
                ReviewDigest = review.ReviewDigest,
                ChangeId = review.ChangeId,
                Actor = candidate.Publisher,
                Reason = candidate.Reason,
                AtUtc = candidate.AtUtc
            });
            await db.SaveChangesAsync(ct);
            return winner;
        }, ct);

    private static ReleaseDisposition Receipt(ReleaseScope scope, ReleaseLifecycle row) =>
        new(scope, new(row.ReleaseId, row.ReleaseVersion), row.Stage, row.PlanDigest,
            row.ChangeId, row.Actor, row.Reason, row.AtUtc, row.CoverageDigest);

    /// <summary>Commits a guarded one-way lifecycle step, preserving the original command receipt on retry.</summary>
    /// <param name="change">Authorized transition and expected artifact identity.</param>
    /// <param name="ct">Cancels uncommitted work.</param>
    /// <returns>The retained lifecycle decision.</returns>
    public Task<ReleaseDisposition> ChangeAsync(LifecycleChange change, CancellationToken ct) =>
        registration.ExecuteGuardedAsync(async db =>
        {
            var key = change.Key;
            var scope = change.Scope;
            var owner = SqlReleaseStore.Address(scope);
            var action = change.Stage switch
            {
                "Retired" when change.Coverage == null => "retire",
                "Archived" when change.Coverage != null => "archive",
                _ => throw new ReleaseFailure("invalid-lifecycle")
            };
            authority.Demand(scope, key, action, change.Actor);
            await RequireInstalledAsync(db, ct);
            if (change.Coverage is { } coverage && (coverage.Digest is not { Length: 64 } ||
                !coverage.Digest.All(char.IsAsciiHexDigitLower) || !coverage.Complete || !coverage.Drained ||
                !coverage.RecoveryReady || coverage.Generation <= 0 || coverage.ValidUntilUtc.Offset != TimeSpan.Zero))
            {
                throw new ReleaseFailure("archive-incomplete");
            }
            var previous = await PreviousAsync(db, owner, change.ChangeId, ct);
            if (previous != null)
            {
                if (previous.ReleaseId != key.Id || previous.ReleaseVersion != key.Version ||
                    previous.Stage != change.Stage || previous.PlanDigest != change.PlanDigest ||
                    previous.Actor != change.Actor || previous.Reason != change.Reason ||
                    previous.CoverageDigest != change.Coverage?.ReceiptDigest || change.Coverage?.ValidUntilUtc <= previous.AtUtc)
                {
                    throw new ReleaseFailure("change-conflict");
                }
                return Receipt(scope, previous);
            }

            var artifact = await SqlReleaseStore.LoadAsync(db, scope, key, ct) ?? throw new ReleaseFailure("missing-release");
            if (artifact.Digest != change.PlanDigest)
            {
                throw new ReleaseFailure("digest-mismatch");
            }
            var history = await History(db, owner, key).ToArrayAsync(ct);
            if (history.Any(x => x.Stage == "Archived" || x.PlanDigest != artifact.Digest) ||
                history.Any(x => x.Stage == "Retired") != (change.Stage == "Archived"))
            {
                throw new ReleaseFailure("invalid-lifecycle");
            }
            if (await db.Set<RouteHead>().AnyAsync(x => x.ScopeId == owner && x.ReleaseId == key.Id &&
                x.ReleaseVersion == key.Version, ct))
            {
                throw new ReleaseFailure("release-active");
            }
            if (change.Stage == "Archived")
            {
                await ArchiveChecks.DemandDrainedAsync(db, owner, artifact, ct);
            }
            var now = await NowAsync(db, ct);
            if (change.Coverage is { } proof && (proof.ValidUntilUtc <= now ||
                !authority.VerifyArchive(scope, key, artifact.Digest, proof, now)))
            {
                throw new ReleaseFailure("archive-incomplete");
            }
            var row = new ReleaseLifecycle
            {
                ScopeId = owner,
                ReleaseId = key.Id,
                ReleaseVersion = key.Version,
                Stage = change.Stage,
                PlanDigest = artifact.Digest,
                CoverageDigest = change.Coverage?.ReceiptDigest,
                Actor = change.Actor,
                Reason = change.Reason,
                ChangeId = change.ChangeId,
                AtUtc = now
            };
            db.Add(row);
            await db.SaveChangesAsync(ct);
            if (change.Coverage is { } checkedCoverage && checkedCoverage.ValidUntilUtc <= await NowAsync(db, ct))
            {
                throw new ReleaseFailure("archive-incomplete");
            }
            return Receipt(scope, row);
        }, ct);

    /// <summary>Reads the highest committed stage, including publications created before reviewed drafts.</summary>
    /// <param name="scope">Authorized catalog.</param>
    /// <param name="key">Exact release revision.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>Current decision or null if unpublished. Direct publications have no change identifier.</returns>
    public Task<ReleaseDisposition?> StatusAsync(ReleaseScope scope, ReleaseKey key, CancellationToken ct) =>
        registration.ExecuteGuardedAsync<ReleaseDisposition?>(async db =>
        {
            await RequireInstalledAsync(db, ct);
            var artifact = await SqlReleaseStore.LoadAsync(db, scope, key, ct);
            if (artifact == null)
            {
                return null;
            }
            var history = await History(db, SqlReleaseStore.Address(scope), key).ToListAsync(ct);
            var current = history.SingleOrDefault(x => x.Stage == "Archived") ??
                history.SingleOrDefault(x => x.Stage == "Retired") ?? history.SingleOrDefault(x => x.Stage == "Published");
            if (current == null)
            {
                return new(scope, key, "Published", artifact.Digest, Guid.Empty, artifact.Publisher, artifact.Reason, artifact.AtUtc, null);
            }
            return current.PlanDigest == artifact.Digest ? Receipt(scope, current) : throw new ReleaseFailure("corrupt-artifact");
        }, ct);
}

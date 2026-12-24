using System.Globalization;
using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Inspection;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Releases;

namespace RequestProcessing.Core.Workflow.SqlServer.Inspection;

/// <summary>Rebuilds a bounded local snapshot using a dedicated, read-only SQL principal.</summary>
public sealed class SqlWorkflowInspection : IInspectionSource
{
    private const int RunLimit = 32;
    private readonly ReleaseCatalogRegistration catalog;
    private readonly Func<ReleaseKey, string, EntryPolicy?> policy;

    /// <summary>Registers the reader independently of all execution and message delivery bindings.</summary>
    /// <param name="catalog">Scoped registration carrying only the inspection credential.</param>
    /// <param name="policy">Trusted lookup by historical release and binding digest. Return null for unavailable versions.</param>
    public SqlWorkflowInspection(ReleaseCatalogRegistration catalog, Func<ReleaseKey, string, EntryPolicy?> policy)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(policy);
        this.catalog = catalog;
        this.policy = policy;
    }

    /// <summary>Reads service-free and entry histories. Withholds timed and unknown readers and flags incomplete coverage.</summary>
    /// <param name="grant">Current host grant, checked by the inspection reader before each query.</param>
    /// <param name="cancellationToken">Cancels a pending read without touching execution.</param>
    /// <returns>Detached evidence with source coverage, never a command or execution lease.</returns>
    public async Task<InspectionSlice> ReadAsync(InspectionGrant grant, CancellationToken cancellationToken)
    {
        if (grant is not { Scope: not null, Placement: not null, PermissionRevision: > 0 } ||
            !Coordinate(grant.Owner) || !Coordinate(grant.Actor) ||
            grant.Tenant != null && !Coordinate(grant.Tenant) ||
            grant.SubjectNamespace != null && !Coordinate(grant.SubjectNamespace) ||
            grant.Purpose != null && !Coordinate(grant.Purpose))
        {
            throw new ReleaseFailure("inspection-forbidden");
        }
        try
        {
            return await catalog.ExecuteGuardedAsync(db => ReadAsync(db, grant, cancellationToken), cancellationToken);
        }
        catch (ReleaseFailure) when (!cancellationToken.IsCancellationRequested)
        {
            return new([], DateTimeOffset.UtcNow, Partial: true, Stale: true, Available: false);
        }
    }

    // Check before sending varchar parameters: SQL comparisons pad trailing spaces even under BIN2.
    private static bool Coordinate(string? value) => value is { Length: >= 1 and <= 80 } &&
        char.IsAsciiLetter(value[0]) && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    private async Task<InspectionSlice> ReadAsync(ReleaseCatalogDbContext db, InspectionGrant grant, CancellationToken ct)
    {
        // Refuse writer, deployment and payload-reading credentials even on the correct private allocation.
        var allowed = await db.Database.SqlQuery<int>($"""
            SELECT CASE WHEN ORIGINAL_LOGIN() = SUSER_SNAME()
              AND HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','CREATE TABLE')=0
              AND HAS_PERMS_BY_NAME('workflow_publication.PurposeAdmissions','OBJECT','INSERT')=0
              AND HAS_PERMS_BY_NAME('workflow_publication.PurposeAdmissions','OBJECT','SELECT','Input','COLUMN')=0
              AND HAS_PERMS_BY_NAME('workflow_publication.EntryWork','OBJECT','UPDATE','ClaimId','COLUMN')=0
              AND HAS_PERMS_BY_NAME('workflow_publication.EntryWork','OBJECT','SELECT','OwnerKey','COLUMN')=0
              AND HAS_PERMS_BY_NAME('workflow_publication.SignalInputs','OBJECT','SELECT','Result','COLUMN')=0
              AND HAS_PERMS_BY_NAME('workflow_publication.EventPublications','OBJECT','SELECT','Body','COLUMN')=0
              AND HAS_PERMS_BY_NAME('workflow_publication.EventDeliveries','OBJECT','UPDATE','StagedUtc','COLUMN')=0
              THEN 1 ELSE 0 END AS [Value]
            """).SingleAsync(ct);
        if (allowed != 1)
        {
            throw new ReleaseFailure("inspection-forbidden");
        }
        var scope = SqlReleaseStore.Address(grant.Scope);
        var eligible =
            from run in db.Set<PurposeAdmission>().AsNoTracking()
            join binding in db.Set<CaseBinding>() on new
            {
                run.ScopeId,
                run.CaseId
            }
                equals new
                {
                    binding.ScopeId,
                    binding.CaseId
                }
            join start in db.Set<StartDispatch>() on new
            {
                run.ScopeId,
                run.RunId
            }
                equals new
                {
                    start.ScopeId,
                    start.RunId
                }
            join activation in db.Set<SelectionChange>() on new
            {
                run.ScopeId,
                run.RouteId,
                Generation = run.Activation
            }
                equals new
                {
                    activation.ScopeId,
                    activation.RouteId,
                    activation.Generation
                }
            join machine in db.Set<PublishedArtifact>() on new
            {
                activation.ScopeId,
                activation.ReleaseId,
                activation.ReleaseVersion
            }
                equals new
                {
                    machine.ScopeId,
                    machine.ReleaseId,
                    machine.ReleaseVersion
                }
            where run.ScopeId == scope && start.Tenant == grant.Tenant &&
                run.GroupId == grant.Placement.GroupId && run.Generation == grant.Placement.Generation &&
                binding.Owner == grant.Owner && (grant.SubjectNamespace == null || binding.SubjectNamespace == grant.SubjectNamespace) &&
                (grant.Purpose == null || run.Purpose == grant.Purpose)
            select new
            {
                run.RunId,
                run.Purpose,
                run.AcceptedUtc,
                run.ConfigurationDigest,
                Pinned = activation.ConfigurationDigest,
                binding.SubjectNamespace,
                Correlation = grant.Correlation && grant.Diagnostics ? start.Correlation : null,
                start.EvidenceDigest,
                activation.ReleaseId,
                activation.ReleaseVersion,
                machine.MachineId,
                machine.MachineVersion,
                machine.Reader
            };
        if (grant.Release != null)
        {
            var tokens = grant.Release.Split('@');
            if (tokens.Length != 2 || !Coordinate(tokens[0]) ||
                !int.TryParse(tokens[1], NumberStyles.None, CultureInfo.InvariantCulture,
                    out var version) || version < 1 || version.ToString(CultureInfo.InvariantCulture) != tokens[1])
            {
                throw new ReleaseFailure("inspection-forbidden");
            }
            var releaseId = tokens[0];
            eligible = eligible.Where(x => x.ReleaseId == releaseId && x.ReleaseVersion == version);
        }
        var anchors = await eligible.OrderBy(x => x.RunId).Take(RunLimit + 1).ToArrayAsync(ct);
        var runs = new List<RunEvidence>();
        var partial = anchors.Length > RunLimit;
        var unsupported = false;
        long backlog = 0;
        DateTimeOffset? oldest = null;
        DateTimeOffset? latest = null;
        DateTimeOffset? projected = null;
        foreach (var anchor in anchors.Take(RunLimit))
        {
            // A timed run's confirmed start does not describe its later task decisions or current visit.
            if (anchor.Reader is not (1 or 2))
            {
                unsupported = true;
                continue;
            }
            if (anchor.ConfigurationDigest != anchor.Pinned)
            {
                partial = true;
                continue;
            }
            var release = new ReleaseKey(anchor.ReleaseId, anchor.ReleaseVersion);
            var machine = FormattableString.Invariant($"{anchor.MachineId}@{anchor.MachineVersion}");
            var proof = new SqlRunEvidence(db, scope, anchor.RunId, anchor.AcceptedUtc);
            try
            {
                await proof.LoadAsync(anchor.EvidenceDigest, anchor.ConfigurationDigest, release, policy, grant, ct);
            }
            catch (ReleaseFailure)
            {
                partial = true;
                continue;
            }
            runs.Add(new(grant.Scope, grant.Tenant, grant.Placement, grant.Owner, anchor.SubjectNamespace, anchor.Purpose,
                anchor.RunId.ToString("N"), release.Id, FormattableString.Invariant($"{release.Id}@{release.Version}"),
                machine, anchor.AcceptedUtc, proof.HighWater, proof.Observations,
                anchor.Correlation));
            backlog += proof.Backlog;
            partial |= proof.HighWater > proof.Observations.Count;
            if (oldest == null || proof.OldestReadyUtc < oldest)
            {
                oldest = proof.OldestReadyUtc;
            }
            if (latest == null || proof.LatestUtc > latest)
            {
                latest = proof.LatestUtc;
            }
            var through = proof.Observations.LastOrDefault()?.AtUtc ?? anchor.AcceptedUtc;
            if (projected == null || through > projected)
            {
                projected = through;
            }
        }
        var observed = await db.Database.SqlQuery<DateTimeOffset>(
            $"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(ct);
        partial |= unsupported;
        var available = !unsupported || runs.Count > 0;
        return new(runs.AsReadOnly(), observed, partial, partial, available, backlog, oldest, latest, projected);
    }
}

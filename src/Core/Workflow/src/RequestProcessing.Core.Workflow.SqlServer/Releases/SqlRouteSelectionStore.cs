using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

namespace RequestProcessing.Core.Workflow.SqlServer.Releases;

/// <summary>Atomically replaces the scoped selection and appends one history row.</summary>
/// <param name="registration">Validated SQL allocation.</param>
internal sealed class SqlRouteSelectionStore(ReleaseCatalogRegistration registration) : IConfiguredSelectionStore
{
    /// <summary>Encodes a validated route within its separate catalog scope.</summary>
    /// <param name="route">Trusted slash-free segments.</param>
    /// <returns>The ordinal key shared by activation and admission.</returns>
    internal static string Address(ReleaseRouteKey route) => $"{route.Coordinate}/{route.Purpose}/{route.Variant}";

    private static RouteSelection Current(RouteHead? head) => head == null
        ? new(null, 0) : new(new(head.ReleaseId, head.ReleaseVersion), head.Generation);

    private static SelectionReceipt Receipt(SelectionChange row)
    {
        var prior = row.PreviousId is null ? null : new ReleaseKey(row.PreviousId, row.PreviousVersion!.Value);
        return new(row.ChangeId, new(new(prior, row.Generation - 1),
            new(new(row.ReleaseId, row.ReleaseVersion), row.Generation), row.Actor, row.Reason, row.AtUtc));
    }

    /// <summary>Conditionally changes the head and appends one change or returns the original receipt on retry.</summary>
    /// <param name="route">Bound selection coordinates.</param>
    /// <param name="proposal">Verified target and exact expectation.</param>
    /// <param name="cancellationToken">Cancels pending work.</param>
    /// <returns>The committed change with this identifier or a stale-selection failure.</returns>
    public Task<SelectionReceipt> CommitAsync(ReleaseRouteKey route, SelectionReceipt proposal, CancellationToken cancellationToken) =>
        CommitChangeAsync(route, proposal, null, cancellationToken);

    /// <summary>Commits the configured change or recovers the original receipt after a retry.</summary>
    /// <param name="route">Trusted route coordinates.</param>
    /// <param name="proposal">Checked change and deployment.</param>
    /// <param name="cancellationToken">Cancels before commit.</param>
    /// <returns>The original receipt with the exact matching deployment.</returns>
    public async Task<ConfiguredSelection> CommitConfiguredAsync(ReleaseRouteKey route, ConfiguredSelection proposal,
        CancellationToken cancellationToken)
    {
        var saved = await CommitChangeAsync(route, proposal.Receipt, proposal.Metadata, cancellationToken);
        return new(saved, proposal.Metadata);
    }

    private Task<SelectionReceipt> CommitChangeAsync(ReleaseRouteKey route, SelectionReceipt proposal,
        ActivationMetadata? metadata, CancellationToken cancellationToken) =>
        registration.ExecuteGuardedAsync(async db =>
        {
            var owner = SqlReleaseStore.Address(route.Scope);
            var address = Address(route);
            var head = await db.Set<RouteHead>().FindAsync([owner, address], cancellationToken);
            var existing = await db.Set<SelectionChange>().AsNoTracking().SingleOrDefaultAsync(x =>
                x.ScopeId == owner && x.RouteId == address && x.ChangeId == proposal.Id, cancellationToken);
            if (existing != null)
            {
                var previous = await EvidenceAsync(db, route, existing, cancellationToken, registration.LocalEntry, registration.Timed);
                if (previous is { Manifest.Slots.Count: > 0 })
                {
                    await VerifyPublicationAsync(db, owner, previous, cancellationToken, registration.LocalEntry, registration.Timed);
                }
                if (previous?.Digest != metadata?.Digest)
                {
                    throw new ReleaseFailure("change-conflict");
                }
                return Receipt(existing);
            }
            var change = proposal.Change;
            if (Current(head) != change.Previous)
            {
                throw new ReleaseFailure("stale-selection");
            }
            var target = change.Current.Release!;
            await SqlReleaseAuthoring.DemandAvailableAsync(db, owner, target, cancellationToken);
            if (metadata != null)
            {
                await VerifyPublicationAsync(db, owner, metadata, cancellationToken, registration.LocalEntry, registration.Timed);
            }
            if (head is null)
            {
                db.Add(new RouteHead
                {
                    ScopeId = owner,
                    RouteId = address,
                    Generation = change.Current.Generation,
                    ReleaseId = target.Id,
                    ReleaseVersion = target.Version
                });
            }
            else
            {
                // Generation, release family and version are all EF concurrency tokens.
                head.Generation = change.Current.Generation;
                head.ReleaseId = target.Id;
                head.ReleaseVersion = target.Version;
            }
            await db.SaveChangesAsync(cancellationToken);
            db.Add(new SelectionChange
            {
                ScopeId = owner,
                RouteId = address,
                Generation = change.Current.Generation,
                ChangeId = proposal.Id,
                ConfigurationDigest = metadata?.Digest,
                PreviousId = change.Previous.Release?.Id,
                PreviousVersion = change.Previous.Release?.Version,
                ReleaseId = target.Id,
                ReleaseVersion = target.Version,
                Actor = change.Actor,
                Reason = change.Reason,
                AtUtc = change.AtUtc
            });
            await db.SaveChangesAsync(cancellationToken);
            if (metadata != null)
            {
                db.Add(new RouteConfiguration
                {
                    ScopeId = owner,
                    RouteId = address,
                    Generation = change.Current.Generation,
                    Evidence = metadata.Encode()
                });
                await db.SaveChangesAsync(cancellationToken);
            }
            return proposal;
        }, cancellationToken);

    /// <summary>Loads one configuration with the current head protected for the duration of the read.</summary>
    /// <param name="route">Authorized route.</param>
    /// <param name="generation">Exact history key, or null to require the current generation.</param>
    /// <param name="expected">Optional current guard.</param>
    /// <param name="cancellationToken">Cancels pending reads.</param>
    /// <returns>A verified immutable selection before releasing shared locks.</returns>
    public Task<ConfiguredSelection> ReadConfiguredAsync(ReleaseRouteKey route, long? generation, ConfigurationGuard? expected,
        CancellationToken cancellationToken) =>
        registration.ExecuteGuardedAsync(db =>
            GuardAsync(db, route, generation, expected, cancellationToken, registration.LocalEntry, registration.Timed), cancellationToken);

    /// <summary>Rechecks scoped head and evidence using the caller's serializable transaction without committing it.</summary>
    /// <param name="db">The catalog unit of work that retains shared locks through its final commit.</param>
    /// <param name="route">Trusted address.</param>
    /// <param name="generation">Optional historical generation for inspection only.</param>
    /// <param name="expected">The current decision to protect when supplied.</param>
    /// <param name="token">Cancels pending queries.</param>
    /// <param name="localEntry">Explicit installation for reader-two activation or admission.</param>
    /// <param name="timed">Exact historical installation for timed activations.</param>
    /// <returns>The exact verified generation. The caller still owns the surrounding transaction.</returns>
    internal static async Task<ConfiguredSelection> GuardAsync(ReleaseCatalogDbContext db, ReleaseRouteKey route,
        long? generation, ConfigurationGuard? expected, CancellationToken token, LocalEntryProfile? localEntry = null,
        VerifiedTimedPlan? timed = null)
    {
        if (db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != System.Data.IsolationLevel.Serializable
            || (generation.HasValue && expected != null))
        {
            throw new InvalidOperationException("A protected current read requires the catalog transaction.");
        }
        var owner = SqlReleaseStore.Address(route.Scope);
        var address = Address(route);
        var head = await db.Set<RouteHead>().AsNoTracking().SingleOrDefaultAsync(x =>
            x.ScopeId == owner && x.RouteId == address, token);
        var current = Current(head);
        if (expected != null && expected.Selection != current)
        {
            throw new ReleaseFailure("stale-selection");
        }
        SelectionChange row;
        if (expected != null)
        {
            // Preflight already inspected the immutable chain. Keep the admission guard independent of its length.
            if (head == null || head.Generation <= 0)
            {
                throw new ReleaseFailure("no-selection");
            }
            var history = db.Set<SelectionChange>().AsNoTracking()
                .Where(x => x.ScopeId == owner && x.RouteId == address);
            var tail = await history.OrderByDescending(x => x.Generation).Take(2).ToListAsync(token);
            row = tail.FirstOrDefault() ?? throw new ReleaseFailure("corrupt-history");
            var prior = tail.Count == 2 ? Receipt(tail[1]).Change.Current : new RouteSelection(null, 0);
            var change = Receipt(row).Change;
            if (change.Current != current || change.Previous != prior)
            {
                throw new ReleaseFailure("corrupt-history");
            }
        }
        else
        {
            var rows = await db.Set<SelectionChange>().AsNoTracking()
                .Where(x => x.ScopeId == owner && x.RouteId == address)
                .OrderBy(x => x.Generation).ToListAsync(token);
            _ = Snapshot(head, rows);
            if (head == null && !generation.HasValue)
            {
                throw new ReleaseFailure("no-selection");
            }
            row = rows.SingleOrDefault(x => x.Generation == (generation ?? current.Generation))
                ?? throw new ReleaseFailure("missing-generation");
        }
        var metadata = await EvidenceAsync(db, route, row, token, localEntry, timed)
            ?? throw new ReleaseFailure("unconfigured-selection");
        if (expected != null && expected.Digest != metadata.Digest)
        {
            throw new ReleaseFailure("stale-selection");
        }
        await VerifyPublicationAsync(db, owner, metadata, token, localEntry, timed);
        return new(Receipt(row), metadata);
    }

    private static async Task VerifyPublicationAsync(ReleaseCatalogDbContext db, string owner,
        ActivationMetadata metadata, CancellationToken token, LocalEntryProfile? localEntry, VerifiedTimedPlan? timed)
    {
        var pin = metadata.Deployment;
        if (metadata.IsTimed)
        {
            if (timed == null || SqlReleaseStore.Address(timed.Manifest.Route.Scope) != owner)
            {
                throw new ReleaseFailure("unsupported-reader");
            }
            await SqlReleaseStore.ReadTimedAsync(db, timed, pin, token);
            return;
        }
        if (metadata.Manifest.Slots.Count != 0)
        {
            if (localEntry == null || SqlReleaseStore.Address(localEntry.Manifest.Route.Scope) != owner)
            {
                throw new ReleaseFailure("unsupported-reader");
            }
            await SqlReleaseStore.ReadLocalEntryAsync(db, localEntry, pin, token);
            return;
        }

        var artifact = await db.Set<PublishedArtifact>().AsNoTracking()
            .Where(x => x.ScopeId == owner && x.ReleaseId == pin.Target.Id && x.ReleaseVersion == pin.Target.Version)
            .Select(x => new { x.Reader, x.Digest })
            .SingleOrDefaultAsync(token)
            ?? throw new ReleaseFailure("missing-release");
        if (artifact.Reader != 1 || artifact.Digest != pin.ReleaseDigest)
        {
            throw new ReleaseFailure(artifact.Reader != 1 ? "unsupported-reader" : "digest-mismatch");
        }
    }

    private static async Task<ActivationMetadata?> EvidenceAsync(ReleaseCatalogDbContext db, ReleaseRouteKey route,
        SelectionChange change, CancellationToken token, LocalEntryProfile? localEntry, VerifiedTimedPlan? timed)
    {
        var child = await db.Set<RouteConfiguration>().AsNoTracking().SingleOrDefaultAsync(x =>
            x.ScopeId == change.ScopeId && x.RouteId == change.RouteId && x.Generation == change.Generation, token);
        if (child == null && change.ConfigurationDigest == null)
        {
            return null;
        }
        if (child == null || change.ConfigurationDigest == null)
        {
            throw new ReleaseFailure("corrupt-configuration");
        }
        return ActivationMetadata.Restore(route, Receipt(change), change.ConfigurationDigest, child.Evidence, localEntry, timed);
    }

    /// <summary>Reads committed history and head together.</summary>
    /// <param name="route">Bound selection coordinates.</param>
    /// <param name="cancellationToken">Cancels pending work.</param>
    /// <returns>An immutable snapshot, initially empty at generation zero.</returns>
    public Task<SelectionSnapshot> InspectAsync(ReleaseRouteKey route, CancellationToken cancellationToken) =>
        registration.ExecuteAsync(async db =>
        {
            var owner = SqlReleaseStore.Address(route.Scope);
            var address = Address(route);
            var head = await db.Set<RouteHead>().FindAsync([owner, address], cancellationToken);
            var rows = await db.Set<SelectionChange>().AsNoTracking()
                .Where(x => x.ScopeId == owner && x.RouteId == address)
                .OrderBy(x => x.Generation).ToListAsync(cancellationToken);
            return Snapshot(head, rows);
        }, cancellationToken, inspection: true);

    private static SelectionSnapshot Snapshot(RouteHead? head, List<SelectionChange> rows)
    {
        var history = rows.Select(Receipt).ToArray();
        var prior = new RouteSelection(null, 0);
        foreach (var receipt in history)
        {
            if (receipt.Change.Previous != prior)
            {
                throw new ReleaseFailure("corrupt-history");
            }
            prior = receipt.Change.Current;
        }
        return prior == Current(head) ? new SelectionSnapshot(prior, Array.AsReadOnly(history))
            : throw new ReleaseFailure("corrupt-history");
    }
}

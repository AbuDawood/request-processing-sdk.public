using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using RequestProcessing.Core.Workflow.Events;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Releases;

namespace RequestProcessing.Core.Workflow.SqlServer.Events;

/// <summary>Summarizes durable producer work for one approved subscription generation.</summary>
/// <param name="Pending">Obligations still awaiting a transport handoff.</param>
/// <param name="Staged">Obligations committed to the transport, independent of consumer progress.</param>
/// <param name="OldestPendingUtc">Oldest pending source time, absent when none remain.</param>
public sealed record SubscriptionStatus(long Pending, long Staged, DateTimeOffset? OldestPendingUtc);

/// <summary>Activates immutable subscriber policies and tracks their independent handoffs.</summary>
/// <param name="catalog">Private source database with role-specific permissions.</param>
/// <param name="authority">Current service authorization, independent of the stored policy.</param>
public sealed class SqlSubscriptionStore(ReleaseCatalogRegistration catalog, ISubscriptionAuthority authority)
{
    /// <summary>Activates one generation for future producer transactions only.</summary>
    /// <param name="subscription">Approved generation, destination and policy.</param>
    /// <param name="ct">Cancels before activation commits.</param>
    /// <returns>Completion after insertion or verification of an identical registration.</returns>
    public Task ActivateAsync(WorkflowSubscription subscription, CancellationToken ct = default) =>
        catalog.ExecuteGuardedAsync(async db =>
        {
            Require(authority, subscription, SubscriptionAction.Activate);
            var origin = subscription.Origin;
            var scope = SqlReleaseStore.Address(origin.Catalog);
            var registry = db.Set<EventSubscription>();
            var same = registry.Where(x => x.ScopeId == scope && x.Tenant == origin.Tenant &&
                x.GroupId == origin.Placement.GroupId && x.PlacementGeneration == origin.Placement.Generation);
            if (await same.AnyAsync(x => x.Source != origin.Source || x.Scope != origin.Scope, ct) ||
                await registry.AnyAsync(x => x.Source == origin.Source && (x.Scope != origin.Scope ||
                    x.ScopeId != scope || x.Tenant != origin.Tenant || x.GroupId != origin.Placement.GroupId ||
                    x.PlacementGeneration != origin.Placement.Generation), ct) ||
                await registry.AnyAsync(x => x.Destination == subscription.Destination &&
                    (x.SubscriptionId != subscription.Id || x.Source != origin.Source), ct))
            {
                throw new ReleaseFailure("subscription-conflict");
            }
            var current = await same.AsNoTracking().Where(x => x.SubscriptionId == subscription.Id)
                .OrderByDescending(x => x.Generation).FirstOrDefaultAsync(ct);
            if (current != null && current.Generation >= subscription.Generation)
            {
                return Matches(current, subscription) ? true : throw new ReleaseFailure("subscription-conflict");
            }
            registry.Add(new EventSubscription
            {
                Source = origin.Source,
                Scope = origin.Scope,
                ScopeId = scope,
                Tenant = origin.Tenant,
                GroupId = origin.Placement.GroupId,
                PlacementGeneration = origin.Placement.Generation,
                SubscriptionId = subscription.Id,
                Generation = subscription.Generation,
                Destination = subscription.Destination,
                Digest = subscription.Digest,
                AtUtc = await NowAsync(db, ct)
            });
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);

    /// <summary>Reads counts and lag evidence without returning event content or private addresses.</summary>
    /// <param name="subscription">Exact activated policy, including its generation.</param>
    /// <param name="ct">Cancels inspection.</param>
    /// <returns>Authorized handoff status for this recipient only.</returns>
    public Task<SubscriptionStatus> StatusAsync(WorkflowSubscription subscription, CancellationToken ct = default) =>
        catalog.ExecuteGuardedAsync(async db =>
        {
            await VerifyAsync(db, subscription, SubscriptionAction.Inspect, ct);
            var deliveries = db.Set<EventDelivery>().Where(x => x.Source == subscription.Origin.Source &&
                x.SubscriptionId == subscription.Id && x.Generation == subscription.Generation);
            var pending = deliveries.Where(x => x.StagedUtc == null);
            var oldest = await pending.Join(db.Set<EventPublication>(), x => new { x.Source, x.EventId },
                x => new { x.Source, x.EventId }, (_, fact) => (DateTimeOffset?)fact.AtUtc).MinAsync(ct);
            return new SubscriptionStatus(await pending.LongCountAsync(ct),
                await deliveries.LongCountAsync(x => x.StagedUtc != null, ct), oldest);
        }, ct);

    /// <summary>Hands one pending publication to the sender using its own connection and transaction.</summary>
    /// <param name="subscription">Approved recipient and historical policy.</param>
    /// <param name="connection">Open connection issued by the selected producer.</param>
    /// <param name="stage">Stages an outbox message in the same transaction as the handoff marker.</param>
    /// <param name="ct">Cancels uncommitted work.</param>
    /// <returns>The stable delivery identity, or null if nothing remains for this generation.</returns>
    internal Task<Guid?> StageAsync(WorkflowSubscription subscription, SqlConnection connection,
        Func<SqlTransaction, Guid, WorkflowEvent, CancellationToken, Task> stage, CancellationToken ct) =>
        catalog.ExecuteAsync<Guid?>(async db =>
        {
            await VerifyAsync(db, subscription, SubscriptionAction.Deliver, ct);
            var origin = subscription.Origin;
            var pending = db.Set<EventDelivery>().FromSqlInterpolated($"""
                SELECT * FROM [workflow_publication].[EventDeliveries] WITH (UPDLOCK)
                WHERE [Source]={origin.Source} AND [SubscriptionId]={subscription.Id}
                  AND [Generation]={subscription.Generation} AND [StagedUtc] IS NULL
                """);
            var row = await pending.Join(db.Set<EventPublication>(), x => new { x.Source, x.EventId },
                x => new { x.Source, x.EventId }, (delivery, publication) => new { delivery, publication })
                .OrderBy(x => x.publication.AtUtc).ThenBy(x => x.publication.EventId).FirstOrDefaultAsync(ct);
            if (row == null)
            {
                return null;
            }
            var saved = row.publication;
            var fact = WorkflowEventCodec.Decode(saved.Body);
            if (saved.Scope != origin.Scope || saved.ScopeId != SqlReleaseStore.Address(origin.Catalog) ||
                saved.Tenant != origin.Tenant || saved.GroupId != origin.Placement.GroupId ||
                saved.PlacementGeneration != origin.Placement.Generation || saved.EventId != fact.Id ||
                saved.AtUtc != fact.TimeUtc || saved.Type != fact.Type || saved.RunId.ToString("N") != fact.Data.RunId ||
                saved.Digest != SqlWorkflowEvents.Digest(saved.Body) || !subscription.Matches(fact))
            {
                throw new ReleaseFailure("corrupt-publication");
            }

            var tx = (SqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
            await stage(tx, row.delivery.DeliveryId, fact, ct);
            row.delivery.StagedUtc = await NowAsync(db, ct);
            Require(authority, subscription, SubscriptionAction.Deliver);
            await db.SaveChangesAsync(ct);
            return row.delivery.DeliveryId;
        }, ct, sender: connection);

    /// <summary>Checks the entire historical route, independently of the incoming payload.</summary>
    /// <param name="row">Immutable activation record.</param>
    /// <param name="subscription">Trusted host configuration.</param>
    /// <returns>True only for the exact installation.</returns>
    internal static bool Matches(EventSubscription row, WorkflowSubscription subscription) =>
        row.Source == subscription.Origin.Source && row.Scope == subscription.Origin.Scope &&
        row.ScopeId == SqlReleaseStore.Address(subscription.Origin.Catalog) && row.Tenant == subscription.Origin.Tenant &&
        row.GroupId == subscription.Origin.Placement.GroupId && row.PlacementGeneration == subscription.Origin.Placement.Generation &&
        row.SubscriptionId == subscription.Id && row.Generation == subscription.Generation &&
        row.Destination == subscription.Destination && row.Digest == subscription.Digest;

    /// <summary>Checks current access to an operation on the exact registered recipient.</summary>
    /// <param name="authority">Trusted, independently configured grant source.</param>
    /// <param name="subscription">Approved recipient policy.</param>
    /// <param name="action">Operation requiring permission.</param>
    internal static void Require(ISubscriptionAuthority authority, WorkflowSubscription subscription, SubscriptionAction action)
    {
        if (subscription == null || authority == null || !authority.Allows(subscription, action))
        {
            throw new ReleaseFailure("subscription-forbidden");
        }
    }

    /// <summary>Samples the authoritative UTC clock within the current transaction.</summary>
    /// <param name="db">Private source or consumer database.</param>
    /// <param name="ct">Cancels the clock read.</param>
    /// <returns>SQL Server UTC time.</returns>
    internal static Task<DateTimeOffset> NowAsync(ReleaseCatalogDbContext db, CancellationToken ct) =>
        db.Database.SqlQuery<DateTimeOffset>($"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(ct);

    private async Task VerifyAsync(ReleaseCatalogDbContext db, WorkflowSubscription subscription,
        SubscriptionAction action, CancellationToken ct)
    {
        Require(authority, subscription, action);
        var row = await db.Set<EventSubscription>().FindAsync(
            [subscription.Origin.Source, subscription.Id, subscription.Generation], ct);
        if (row == null || !Matches(row, subscription))
        {
            throw new ReleaseFailure("subscription-missing");
        }
    }
}

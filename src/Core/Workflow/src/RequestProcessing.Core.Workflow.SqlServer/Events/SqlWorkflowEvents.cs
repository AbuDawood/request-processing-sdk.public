using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Events;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Releases;

namespace RequestProcessing.Core.Workflow.SqlServer.Events;

/// <summary>Stages a verified workflow milestone and its selected deliveries in the transaction of origin.</summary>
internal sealed class SqlWorkflowEvents
{
    private readonly WorkflowEventSource origin;
    private readonly ISubscriptionAuthority authority;
    private readonly Dictionary<string, WorkflowSubscription> installed;

    /// <summary>Freezes the producer and all available generations without activating a subscription.</summary>
    /// <param name="origin">Trusted producer and original deployment coordinates.</param>
    /// <param name="authority">Checks the current authorization of each selected recipient.</param>
    /// <param name="subscriptions">Current and preinstalled future policies.</param>
    internal SqlWorkflowEvents(WorkflowEventSource origin, ISubscriptionAuthority authority,
        WorkflowSubscription[] subscriptions)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(subscriptions);
        this.origin = origin;
        this.authority = authority;
        installed = new(StringComparer.Ordinal);
        foreach (var item in subscriptions)
        {
            if (item == null || item.Origin != origin || !installed.TryAdd(item.Digest, item))
            {
                throw new ReleaseFailure("subscription-conflict");
            }
        }
    }

    /// <summary>Hashes canonical event content independently of delivery identity.</summary>
    /// <param name="body">Structured event bytes.</param>
    /// <returns>Lowercase SHA-256.</returns>
    internal static string Digest(byte[] body) => Convert.ToHexStringLower(SHA256.HashData(body));

    /// <summary>Retains the fact and all obligations with the caller's pending evidence.</summary>
    /// <param name="db">Serializable transaction that verified the source decision.</param>
    /// <param name="publisher">Producer installed on this catalog, absent on older deployments.</param>
    /// <param name="admission">Original winning release and run.</param>
    /// <param name="tenant">Tenant verified from the original start.</param>
    /// <param name="correlation">Opaque original correlation.</param>
    /// <param name="occurrence">Verified start occurrence.</param>
    /// <param name="time">UTC instant of the source decision.</param>
    /// <param name="milestone">Constructs only the supported verified fact.</param>
    /// <param name="ct">Cancels the transaction before the transition commits.</param>
    /// <returns>Completion after staging all inserts in the caller's context.</returns>
    internal static async Task PublishAsync(ReleaseCatalogDbContext db, SqlWorkflowEvents? publisher,
        AdmissionRecord admission, string? tenant, string correlation, Guid occurrence, DateTimeOffset time,
        Func<string, string, WorkflowFact> milestone, CancellationToken ct)
    {
        var scope = SqlReleaseStore.Address(admission.Identity.Scope);
        var placement = admission.Binding.Placement;
        var registry = db.Set<EventSubscription>();
        var candidates = registry.Where(x => x.ScopeId == scope && x.Tenant == tenant &&
            x.GroupId == placement.GroupId && x.PlacementGeneration == placement.Generation);
        if (publisher == null)
        {
            try
            {
                // Even an unconfigured worker must hold the range through commit to serialize with activation.
                if (await candidates.AnyAsync(ct))
                {
                    throw new ReleaseFailure("subscription-missing");
                }
            }
            catch (SqlException error) when (error.Number == 208)
            {
                // Earlier catalog stages have no registry. Permission failures on an upgraded catalog propagate.
            }
            return;
        }

        var source = publisher.origin;
        if (source.Catalog != admission.Identity.Scope || source.Tenant != tenant || source.Placement != placement)
        {
            throw new ReleaseFailure("subscription-forbidden");
        }
        var current = await candidates.AsNoTracking().Where(x => !registry.Any(y =>
            y.Source == x.Source && y.SubscriptionId == x.SubscriptionId && y.Generation > x.Generation))
            .ToListAsync(ct);
        var run = admission.Receipt.RunId;
        var target = admission.Selection.Metadata.Deployment.Target;
        var data = milestone(run.ToString("N"), FormattableString.Invariant($"{target.Id}@{target.Version}"));
        var fact = new WorkflowEvent(Guid.NewGuid().ToString("N"), source.Source, source.Scope, time,
            correlation, occurrence.ToString("N"), data);
        var body = WorkflowEventCodec.Encode(fact);
        db.Add(new EventPublication
        {
            Source = fact.Source,
            EventId = fact.Id,
            Scope = fact.Scope,
            ScopeId = scope,
            RunId = run,
            Tenant = tenant,
            GroupId = placement.GroupId,
            PlacementGeneration = placement.Generation,
            Type = fact.Type,
            AtUtc = time,
            Body = body,
            Digest = Digest(body)
        });
        foreach (var row in current)
        {
            if (!publisher.installed.TryGetValue(row.Digest, out var subscription) ||
                !SqlSubscriptionStore.Matches(row, subscription))
            {
                throw new ReleaseFailure("subscription-missing");
            }
            if (!subscription.Matches(fact))
            {
                continue;
            }
            SqlSubscriptionStore.Require(publisher.authority, subscription, SubscriptionAction.Publish);
            db.Add(new EventDelivery
            {
                DeliveryId = Guid.NewGuid(),
                Source = fact.Source,
                EventId = fact.Id,
                SubscriptionId = row.SubscriptionId,
                Generation = row.Generation
            });
        }
    }
}

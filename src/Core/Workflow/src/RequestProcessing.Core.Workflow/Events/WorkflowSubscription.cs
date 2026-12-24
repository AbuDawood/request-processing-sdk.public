using System.Security.Cryptography;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Events;

/// <summary>Binds a public producer and scope key to private trusted routing coordinates.</summary>
/// <param name="Source">Stable producer URN.</param>
/// <param name="Scope">Opaque public isolation key unique to the registered source partition.</param>
/// <param name="Catalog">Environment and catalog that own the run.</param>
/// <param name="Tenant">Exact trusted tenant or null for the tenantless partition.</param>
/// <param name="Placement">Original placement and generation.</param>
public sealed record WorkflowEventSource(string Source, string Scope, ReleaseScope Catalog,
    string? Tenant, PlacementRef Placement);

/// <summary>Names the independent authorization decisions used during a subscription's lifetime.</summary>
public enum SubscriptionAction
{
    /// <summary>Register or advance an installed destination.</summary>
    Activate,
    /// <summary>Publish a fact to the pinned route.</summary>
    Publish,
    /// <summary>Receive and process the original delivery.</summary>
    Deliver,
    /// <summary>Read projection and receipt evidence.</summary>
    Inspect,
    /// <summary>Resume one quarantined delivery after review.</summary>
    Redrive,
    /// <summary>Rebuild an isolated projection from retained evidence.</summary>
    Rebuild
}

/// <summary>Checks the caller against the installed route and the current host policy.</summary>
public interface ISubscriptionAuthority
{
    /// <summary>Evaluates a fresh grant without trusting incoming message metadata.</summary>
    /// <param name="subscription">Complete pinned route and authorization coordinates.</param>
    /// <param name="action">Requested operation.</param>
    /// <returns>True only for an explicitly authorized operation.</returns>
    bool Allows(WorkflowSubscription subscription, SubscriptionAction action);
}

/// <summary>Freezes an approved consumer identity, generation, destination and type allowlist.</summary>
public sealed class WorkflowSubscription
{
    /// <summary>Copies and validates a route selected by the deployment host.</summary>
    /// <param name="id">Stable consumer identifier shared by replicas.</param>
    /// <param name="origin">Trusted producer partition, independent of the public body.</param>
    /// <param name="destination">Approved logical destination.</param>
    /// <param name="generation">Positive routing generation.</param>
    /// <param name="attemptLimit">Processing budget including the first attempt.</param>
    /// <param name="types">Distinct supported type names with major versions.</param>
    public WorkflowSubscription(string id, WorkflowEventSource origin, string destination, long generation,
        int attemptLimit, IEnumerable<string> types)
    {
        var names = types?.Take(6).Order(StringComparer.Ordinal).ToArray();
        if (!WorkflowEventCodec.Token(id) || !WorkflowEventCodec.Token(destination) ||
            origin is not { Catalog: not null, Placement: not null } ||
            !WorkflowEventCodec.Producer(origin.Source) || !WorkflowEventCodec.Token(origin.Scope) ||
            origin.Tenant != null && !WorkflowEventCodec.Token(origin.Tenant, 80) ||
            generation < 1 || attemptLimit is < 1 or > 16 || names is not { Length: >= 1 and <= 5 } ||
            !names.All(WorkflowEventCodec.Supported) || names.Distinct(StringComparer.Ordinal).Count() != names.Length)
        {
            throw new ReleaseFailure("invalid-subscription");
        }

        Id = id;
        Origin = origin;
        Destination = destination;
        Generation = generation;
        AttemptLimit = attemptLimit;
        Types = Array.AsReadOnly(names);
        Digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "workflow.subscription.v1",
            Id,
            origin.Source,
            origin.Scope,
            origin.Catalog.Environment,
            origin.Catalog.Catalog,
            origin.Tenant,
            origin.Placement.GroupId,
            placementGeneration = origin.Placement.Generation,
            Destination,
            Generation,
            AttemptLimit,
            Types
        })));
    }

    /// <summary>Identifies one durable consumer across restarts and replicas.</summary>
    public string Id
    {
        get;
    }

    /// <summary>Gets the required producer identity and access coordinates.</summary>
    public WorkflowEventSource Origin
    {
        get;
    }

    /// <summary>Gets the sole installed route name.</summary>
    public string Destination
    {
        get;
    }

    /// <summary>Gets the pinned route revision.</summary>
    public long Generation
    {
        get;
    }

    /// <summary>Gets the maximum number of processing attempts before quarantine.</summary>
    public int AttemptLimit
    {
        get;
    }

    /// <summary>Gets a read-only copy of the approved event types.</summary>
    public IReadOnlyList<string> Types
    {
        get;
    }

    /// <summary>Identifies all registration terms using a stable ordering of the allowlist.</summary>
    public string Digest
    {
        get;
    }

    /// <summary>Matches delivered public coordinates after transport authentication.</summary>
    /// <param name="message">Decoded and validated event.</param>
    /// <returns>Whether this registration covers that source, scope and type.</returns>
    public bool Matches(WorkflowEvent message) =>
        message?.Data != null && message.Source == Origin.Source && message.Scope == Origin.Scope &&
        Types.Contains(message.Type, StringComparer.Ordinal);
}

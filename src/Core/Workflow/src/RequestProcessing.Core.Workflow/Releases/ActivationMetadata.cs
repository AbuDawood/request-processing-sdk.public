using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Definitions;

namespace RequestProcessing.Core.Workflow.Releases;

/// <summary>Reconstructs pinned deployments and requires explicit local installation for entry metadata.</summary>
public sealed class ActivationMetadata
{
    private const string Format = "workflow-activation/1";
    private const string EntryFormat = "workflow-entry-manifest/1";
    private const string TimedFormat = "workflow-timed-manifest/1";
    private readonly byte[] bytes;

    private sealed record Envelope(string Format, int Reader, [property: JsonPropertyName("route")] ReleaseRouteKey Route, long Generation, Guid ChangeId,
        DeploymentPin Deployment, string ManifestFormat, CapabilityRef Profile, CapabilityRef Rule, byte[] Manifest,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CapabilityRef? ResultUnit,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Owner,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Producer);

    private ActivationMetadata(ReleaseRouteKey route, SelectionReceipt receipt, DeploymentPin deployment, HostManifest manifest,
        CapabilityRef? resultUnit = null, VerifiedTimedPlan? timed = null)
    {
        IsTimed = timed != null;
        Deployment = deployment;
        Manifest = manifest;
        var local = manifest.Slots.Count != 0;
        bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope(Format, timed != null ? 3 : local ? 2 : 1, route, receipt.Change.Current.Generation,
            receipt.Id, deployment, timed != null ? TimedFormat : local ? EntryFormat : HostManifest.Format,
            manifest.Profile, manifest.Selection, manifest.Encode(), resultUnit, timed?.Owner, timed?.Producer));
        if (bytes.Length > 16384)
        {
            throw new ReleaseFailure("configuration-too-large");
        }
        Digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    /// <summary>Identifies activations that require a verified timed task installation.</summary>
    public bool IsTimed
    {
        get;
    }

    /// <summary>Names the independently pinned deployment.</summary>
    public DeploymentPin Deployment
    {
        get;
    }

    /// <summary>Supplies the exact checked manifest with detached canonical bytes.</summary>
    public HostManifest Manifest
    {
        get;
    }

    /// <summary>Identifies the complete scoped configuration and command.</summary>
    public string Digest
    {
        get;
    }

    /// <summary>Exports immutable evidence for storage.</summary>
    /// <returns>A new byte array with the versioned evidence.</returns>
    public byte[] Encode() => bytes.ToArray();

    private static HostManifest Rebuild(ReleaseRouteKey route, DeploymentPin pin, CapabilityRef profile, CapabilityRef rule)
    {
        var permissions = new BindingProfile(profile.Id, profile.Version, route, []);
        var selection = new SelectionRule(rule.Id, rule.Version, route, pin.Target, permissions.Reference);
        if (profile != permissions.Reference || rule != selection.Reference)
        {
            throw new ReleaseFailure("corrupt-configuration");
        }
        var plan = new BindingPlan(pin.Manifest.Id, pin.Manifest.Version, permissions, selection, [], []);
        var manifest = new BindingValidator(new ServiceRegistry(route.Scope, [])).Check(plan);
        manifest.Verify(pin.Manifest);
        return manifest;
    }

    /// <summary>Binds a checked service-free release to one new change.</summary>
    /// <param name="receipt">Proposed audit entry.</param>
    /// <param name="pin">Trusted deployment facts.</param>
    /// <param name="activation">Result of the catalog-bound gate.</param>
    /// <returns>Canonical metadata for this generation only.</returns>
    internal static ActivationMetadata Create(SelectionReceipt receipt, DeploymentPin pin, CheckedActivation activation)
    {
        var source = activation.Manifest;
        var reconstructed = Rebuild(source.Route, pin, source.Profile, source.Selection);
        if (!source.Encode().SequenceEqual(reconstructed.Encode()))
        {
            throw new ReleaseFailure("corrupt-configuration");
        }
        return new(source.Route, receipt, pin, reconstructed);
    }

    /// <summary>Binds a verified local release to the exact installed execution profile.</summary>
    /// <param name="receipt">Proposed activation record.</param>
    /// <param name="profile">Installed local release and executable.</param>
    /// <returns>Canonical reader-two activation evidence.</returns>
    internal static ActivationMetadata CreateLocal(SelectionReceipt receipt, LocalEntryProfile profile) =>
        new(profile.Manifest.Route, receipt, profile.Deployment ?? throw new ReleaseFailure("unsupported-reader"), profile.Manifest, profile.ResultUnit);

    /// <summary>Binds the original timed policy and its admission authorities to this generation.</summary>
    /// <param name="receipt">Proposed activation record.</param>
    /// <param name="plan">Verified installation under its independently approved deployment.</param>
    /// <returns>The canonical reader-three activation.</returns>
    internal static ActivationMetadata CreateTimed(SelectionReceipt receipt, VerifiedTimedPlan plan) =>
        new(plan.Manifest.Route, receipt, plan.Deployment ?? throw new ReleaseFailure("unsupported-reader"),
            plan.Manifest, timed: plan);

    /// <summary>Requires a complete canonical encoding consistent with its independently stored history key and digest.</summary>
    /// <param name="route">Trusted scope and route.</param>
    /// <param name="receipt">Actual owning history entry.</param>
    /// <param name="digest">Digest retained on that entry.</param>
    /// <param name="evidence">Original configuration bytes.</param>
    /// <returns>The reconstructed immutable deployment and policy.</returns>
    public static ActivationMetadata Restore(ReleaseRouteKey route, SelectionReceipt receipt, string digest, byte[] evidence) =>
        Restore(route, receipt, digest, evidence, null);

    /// <summary>Rechecks an activation with optional independent local installation evidence.</summary>
    /// <param name="route">Trusted historical route.</param>
    /// <param name="receipt">Immutable change receipt.</param>
    /// <param name="digest">Configuration identity pinned by that receipt.</param>
    /// <param name="evidence">Stored canonical metadata.</param>
    /// <param name="localEntry">Exact installation required for an entry activation.</param>
    /// <returns>The matching deployment, manifest and immutable bytes.</returns>
    public static ActivationMetadata Restore(ReleaseRouteKey route, SelectionReceipt receipt, string digest,
        byte[] evidence, LocalEntryProfile? localEntry) => Restore(route, receipt, digest, evidence, localEntry, null);

    /// <summary>Rechecks the activation against its explicitly installed historical reader.</summary>
    /// <param name="route">Trusted route and scope.</param>
    /// <param name="receipt">Original activation record.</param>
    /// <param name="digest">Original configuration digest.</param>
    /// <param name="evidence">Retained activation bytes.</param>
    /// <param name="localEntry">Optional reader-two installation.</param>
    /// <param name="timed">Optional reader-three installation.</param>
    /// <returns>The exact verified activation and service metadata.</returns>
    public static ActivationMetadata Restore(ReleaseRouteKey route, SelectionReceipt receipt, string digest,
        byte[] evidence, LocalEntryProfile? localEntry, VerifiedTimedPlan? timed)
    {
        if (evidence is not { Length: > 0 and <= 16384 } || Convert.ToHexStringLower(SHA256.HashData(evidence)) != digest)
        {
            throw new ReleaseFailure("corrupt-configuration");
        }
        try
        {
            var data = JsonSerializer.Deserialize<Envelope>(evidence);
            if (data is not { Deployment: { Manifest: not null }, Profile: not null, Rule: not null })
            {
                throw new ReleaseFailure("corrupt-configuration");
            }
            var pin = data.Deployment;
            pin.Validate();
            var manifest = (data.Format, data.Reader, data.ManifestFormat) switch
            {
                (Format, 1, HostManifest.Format) => Rebuild(route, pin, data.Profile, data.Rule),
                (Format, 2, EntryFormat) when localEntry?.Deployment != null =>
                    localEntry.Deployment == pin && localEntry.Manifest.Route == route
                        ? localEntry.Manifest : throw new ReleaseFailure("deployment-mismatch"),
                (Format, 3, TimedFormat) when timed?.Deployment != null =>
                    timed.Deployment == pin && timed.Manifest.Route == route
                        ? timed.Manifest : throw new ReleaseFailure("deployment-mismatch"),
                _ => throw new ReleaseFailure("unsupported-reader")
            };
            var result = new ActivationMetadata(route, receipt, pin, manifest, data.Reader == 2 ? localEntry!.ResultUnit : null,
                data.Reader == 3 ? timed : null);
            if (pin.Target != receipt.Change.Current.Release || !evidence.SequenceEqual(result.bytes))
            {
                throw new ReleaseFailure("corrupt-configuration");
            }
            return result;
        }
        catch (Exception error) when (error is JsonException or BindingFailure or ArgumentException)
        {
            throw new ReleaseFailure("corrupt-configuration");
        }
    }
}

using System.Buffers;
using System.Text;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;

namespace RequestProcessing.Core.Workflow.Releases;

/// <summary>Describes a verified entry publication without granting activation or invocation rights.</summary>
/// <param name="Key">Exact release revision.</param>
/// <param name="Digest">Canonical release digest including its portable dependencies.</param>
/// <param name="Publisher">First publisher's trusted identity.</param>
/// <param name="Reason">Reason for first publication.</param>
/// <param name="AtUtc">First publication time in UTC.</param>
/// <param name="MachineDigest">Identity of the referenced machine independent of its release.</param>
/// <param name="Binding">Exact entry declaration approved for this release.</param>
public sealed record EntryPublication(ReleaseKey Key, string Digest, string Publisher, string Reason,
    DateTimeOffset AtUtc, string MachineDigest, CapabilityRef Binding);

/// <summary>Rebuilds reader-2 evidence from the checked source and trusted historical metadata.</summary>
internal sealed class EntryPublicationReader
{
    private readonly BindingPlan _plan;
    private sealed record Linked(JsonElement Machine, IReadOnlyDictionary<string, WorkflowState> States,
        byte[] Graph, string MachineDigest);

    /// <summary>Retains the independently checked publication manifest.</summary>
    internal HostManifest Manifest
    {
        get;
    }

    /// <summary>Retains the sole installed entry descriptor.</summary>
    internal EntryBindingDescriptor Descriptor
    {
        get;
    }
    private readonly EntryOperationValidator _validator;

    /// <summary>Checks an independently trusted host manifest before contacting the catalog.</summary>
    /// <param name="scope">Authorized publication scope.</param>
    /// <param name="registry">Installed declarations with their original typed schemas.</param>
    /// <param name="plan">Host rules and the selected release.</param>
    /// <param name="expected">Expected scoped manifest revision and digest.</param>
    internal EntryPublicationReader(ReleaseScope scope, ServiceRegistry registry, BindingPlan plan, HostManifestRef expected)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(registry);
        var manifest = new BindingValidator(registry).ValidateEntry(plan);
        manifest.Verify(expected);
        if (manifest.Route.Scope != scope)
        {
            throw new BindingFailure("selection-mismatch", "/selection");
        }
        ReleaseScope.Validate(manifest.Target);
        _plan = plan;
        Manifest = manifest;
        Descriptor = registry.Find(manifest.Slots.Values.Single()).Entry!;
        _validator = new EntryOperationValidator(registry);
    }

    /// <summary>Builds a portable entry artifact only after the complete authoring review succeeds.</summary>
    /// <param name="source">Original submitted text.</param>
    /// <param name="format">Authored JSON or YAML syntax.</param>
    /// <param name="publisher">Authenticated publisher.</param>
    /// <param name="reason">Publication justification.</param>
    /// <param name="atUtc">Publication time in UTC.</param>
    /// <returns>The checked candidate including exact dependency evidence.</returns>
    internal ReleaseArtifact Prepare(string source, string format, string publisher, string reason, DateTimeOffset atUtc) =>
        Artifact(Link(source, format), source, format, publisher, reason, atUtc);

    private Linked Link(string source, string format)
    {
        JsonElement document = default;
        IReadOnlyDictionary<string, WorkflowState> states = null!;
        var diagnostics = _validator.Inspect(source, format, _plan, (value, linked) => (document, states) = (value, linked));
        if (diagnostics.Count != 0)
        {
            throw new ReleaseFailure(diagnostics[0].Code, diagnostics[0]);
        }
        var (graph, machineDigest) = EntrySimulationPlan.EncodeGraph(document, Descriptor.Contract.Reference,
            Descriptor.Reference, Descriptor.Policy);
        return new(document.GetProperty("machine"), states, graph, machineDigest);
    }

    private ReleaseArtifact Artifact(Linked linked, string source, string format, string publisher, string reason, DateTimeOffset atUtc)
    {
        var machineId = ReleaseScope.Coordinate(linked.Machine.GetProperty("id").GetString()!);
        var sourceDigest = WorkflowDataCodec.Hash(Encoding.UTF8.GetBytes(source));
        return new(_plan.Selection.Route.Scope, _plan.Selection.Target, WorkflowDataCodec.Hash(linked.Graph), machineId,
            linked.Machine.GetProperty("version").GetInt32(), linked.MachineDigest, 2, Envelope(linked.Graph, sourceDigest, format),
            source, format, sourceDigest, publisher, reason, atUtc);
    }

    /// <summary>Projects one executable request for a checked host installation.</summary>
    /// <param name="profile">Installed execution mode and historical pins.</param>
    /// <param name="source">Independently supplied source for offline preparation.</param>
    /// <param name="format">Source syntax for offline preparation.</param>
    /// <param name="artifact">When supplied, requires exact restoration of the stored source and dependency bytes.</param>
    /// <returns>The single-request graph with the original policy-bound digest.</returns>
    internal VerifiedEntryPlan PrepareLocal(LocalEntryProfile profile, string source, string format, ReleaseArtifact? artifact = null)
    {
        var linked = artifact == null ? Link(source, format) : Check(artifact);
        return new(linked.Machine, linked.States, WorkflowDataCodec.Hash(linked.Graph), linked.MachineDigest, profile);
    }

    /// <summary>Checks every stored identity and byte of the envelope before returning the first receipt.</summary>
    /// <param name="artifact">The stored winner or historical row.</param>
    /// <returns>Verified publication metadata without an executable plan.</returns>
    internal EntryPublication Verify(ReleaseArtifact artifact)
    {
        _ = Check(artifact);
        return new(artifact.Key, artifact.Digest, artifact.Publisher, artifact.Reason, artifact.AtUtc,
            artifact.MachineDigest, Descriptor.Reference);
    }

    private Linked Check(ReleaseArtifact artifact)
    {
        if (artifact.Reader != 2)
        {
            throw new ReleaseFailure("unsupported-reader");
        }
        if (artifact.Source is null || artifact.Format is not ("yaml" or "json") ||
            string.IsNullOrWhiteSpace(artifact.Publisher) || string.IsNullOrWhiteSpace(artifact.Reason) ||
            artifact.AtUtc.Offset != TimeSpan.Zero)
        {
            throw new ReleaseFailure("corrupt-artifact");
        }
        try
        {
            var linked = Link(artifact.Source, artifact.Format);
            var rebuilt = Artifact(linked, artifact.Source, artifact.Format, artifact.Publisher, artifact.Reason, artifact.AtUtc);
            if (artifact != rebuilt)
            {
                throw new ReleaseFailure("corrupt-artifact");
            }
            return linked;
        }
        catch (ReleaseFailure failure) when (failure.Diagnostic is not null)
        {
            throw new ReleaseFailure("corrupt-artifact");
        }
    }

    private string Envelope(byte[] graph, string sourceDigest, string format)
    {
        // Preserve canonical descriptor and graph bytes. Source evidence belongs only to the first receipt.
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("descriptor");
            writer.WriteRawValue(Descriptor.Encode());
            writer.WriteString("format", "workflow-entry/2");
            writer.WritePropertyName("graph");
            writer.WriteRawValue(graph);
            writer.WriteString("sourceDigest", sourceDigest);
            writer.WriteString("sourceFormat", format);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}

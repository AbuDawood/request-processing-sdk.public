using System.Text.Json;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Capabilities;

/// <summary>Checks one direct or command operation against the installation chosen by the trusted host.</summary>
public sealed class LocalEntryProfile
{
    private readonly EntryPublicationReader _reader;

    /// <summary>Checks the direct installation before an executable can be selected.</summary>
    /// <param name="registry">Original typed declarations for the private scope.</param>
    /// <param name="plan">Approved binding and selection rule.</param>
    /// <param name="expected">Independently pinned host manifest.</param>
    /// <param name="handler">Installed capability handler.</param>
    /// <param name="connector">Installed local connector.</param>
    /// <param name="correlation">Trusted correlation mapping.</param>
    /// <param name="receiptQuery">Independent owner receipt reader.</param>
    /// <param name="authority">Registered effect owner.</param>
    /// <param name="producer">Only authorized terminal reply producer.</param>
    public LocalEntryProfile(ServiceRegistry registry, BindingPlan plan, HostManifestRef expected,
        CapabilityRef handler, CapabilityRef connector, CapabilityRef correlation, CapabilityRef receiptQuery,
        CapabilityRef authority, CapabilityRef producer)
        : this(registry, plan, expected, handler, connector, correlation, receiptQuery, authority, producer, null, null, null)
    {
    }

    /// <summary>Installs a command with distinct dispatch and reply transaction owners.</summary>
    /// <param name="registry">Original typed declarations for the private scope.</param>
    /// <param name="plan">Approved binding and selection rule.</param>
    /// <param name="expected">Independently pinned host manifest.</param>
    /// <param name="handler">Installed capability handler.</param>
    /// <param name="connector">Installed command connector.</param>
    /// <param name="correlation">Trusted correlation mapping.</param>
    /// <param name="receiptQuery">Independent owner receipt reader.</param>
    /// <param name="authority">Registered effect owner.</param>
    /// <param name="producer">Only authorized terminal reply producer.</param>
    /// <param name="resultEvent">Approved result message revision.</param>
    /// <param name="dispatchUnit">Enlisted workflow sender.</param>
    /// <param name="resultUnit">Independent owner sender.</param>
    /// <returns>The verified installation for offline preparation or deployment.</returns>
    public static LocalEntryProfile ForCommand(ServiceRegistry registry, BindingPlan plan, HostManifestRef expected,
        CapabilityRef handler, CapabilityRef connector, CapabilityRef correlation, CapabilityRef receiptQuery,
        CapabilityRef authority, CapabilityRef producer, CapabilityRef resultEvent, CapabilityRef dispatchUnit,
        CapabilityRef resultUnit)
    {
        ArgumentNullException.ThrowIfNull(resultEvent);
        return new(registry, plan, expected, handler, connector, correlation, receiptQuery, authority, producer,
            resultEvent, dispatchUnit, resultUnit);
    }

    private LocalEntryProfile(ServiceRegistry registry, BindingPlan plan, HostManifestRef expected,
        CapabilityRef handler, CapabilityRef connector, CapabilityRef correlation, CapabilityRef receiptQuery,
        CapabilityRef authority, CapabilityRef producer, CapabilityRef? resultEvent, CapabilityRef? dispatchUnit,
        CapabilityRef? resultUnit)
    {
        ArgumentNullException.ThrowIfNull(expected);
        _reader = new EntryPublicationReader(expected.Scope, registry, plan, expected);
        var delivery = Descriptor.Delivery;
        var evidence = Descriptor.Evidence;
        if (delivery.Handler != handler || delivery.Connector != connector || delivery.Correlation != correlation ||
            evidence.ReceiptQuery == null || evidence.ReceiptQuery != receiptQuery || evidence.ResultEvent != resultEvent ||
            evidence.Authority != authority || evidence.Producer != producer || Descriptor.Contract.Outcomes.Count != 1 ||
            EntryRegistration.Alias(receiptQuery) == EntryRegistration.Alias(connector) ||
            (resultEvent == null
                ? Descriptor.HasSenderUnit || delivery.Kind != "direct" ||
                  delivery.Transactions is not [{ Mode: "noEnlistment", Unit: null }]
                : !Descriptor.HasSenderUnit || delivery.Kind != "command" ||
                  delivery.Transactions is not [{ Mode: "outbox", Unit: var unit }] || unit != dispatchUnit ||
                  dispatchUnit?.Id != "workflow.dispatch" || resultUnit == null || resultUnit.Id == dispatchUnit.Id ||
                  resultEvent.Id == connector.Id || resultEvent.Id == receiptQuery.Id || connector.Id == receiptQuery.Id))
        {
            throw new BindingFailure("unsupported-execution", "/slots/" + Descriptor.Slot);
        }
        DispatchUnit = dispatchUnit;
        ResultUnit = resultUnit;
    }

    private LocalEntryProfile(LocalEntryProfile original, DeploymentPin pin)
    {
        _reader = original._reader;
        Deployment = pin;
        DispatchUnit = original.DispatchUnit;
        ResultUnit = original.ResultUnit;
    }

    /// <summary>Identifies the installed command path, which requires an enlisted sender.</summary>
    public bool IsCommand => DispatchUnit != null;

    /// <summary>Names the sole outcome authorized by the installed contract.</summary>
    public string Outcome => Descriptor.Contract.Outcomes.Keys.Single();

    /// <summary>Identifies the workflow sender for command installations.</summary>
    public CapabilityRef? DispatchUnit
    {
        get;
    }

    /// <summary>Identifies the owner sender for command installations.</summary>
    public CapabilityRef? ResultUnit
    {
        get;
    }

    /// <summary>Derives the logical command before dispatch independently of lease attempts.</summary>
    /// <param name="operation">Stable operation identity for the pinned request visit.</param>
    /// <param name="startOccurrence">Immutable original Start cause.</param>
    /// <returns>The command occurrence used as the reply cause.</returns>
    public Guid CommandId(string operation, Guid startOccurrence)
    {
        if (!IsCommand || !Signals.SignalWaitSpec.Hex(operation) || startOccurrence == Guid.Empty)
        {
            throw new ReleaseFailure("invalid-entry");
        }
        var hash = WorkflowDataCodec.Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "workflow-command-id/1",
            operation,
            startOccurrence,
            binding = Descriptor.Reference,
            DispatchUnit,
            ResultUnit
        }));
        return Guid.ParseExact(hash[..32], "N");
    }

    /// <summary>Supplies the independently checked route and slot manifest.</summary>
    public HostManifest Manifest => _reader.Manifest;

    /// <summary>Provides the exact validated execution terms and typed readers.</summary>
    public EntryBindingDescriptor Descriptor => _reader.Descriptor;

    /// <summary>Identifies the installed executable, absent during offline preparation.</summary>
    public DeploymentPin? Deployment
    {
        get;
    }

    /// <summary>Returns a new profile bound to one approved deployment without changing this profile.</summary>
    /// <param name="pin">Trusted release, manifest, provider and executable identities.</param>
    /// <returns>The installation required for activation and historical recovery.</returns>
    public LocalEntryProfile WithDeployment(DeploymentPin pin)
    {
        ArgumentNullException.ThrowIfNull(pin);
        pin.Validate();
        if (pin.Manifest != Manifest.Reference || pin.Target != Manifest.Target ||
            Deployment != null && Deployment != pin)
        {
            throw new ReleaseFailure("deployment-mismatch");
        }
        return new LocalEntryProfile(this, pin);
    }

    /// <summary>Compiles the installed worker's source against the same policy as the publisher.</summary>
    /// <param name="source">Trusted single-entry document.</param>
    /// <param name="format">Document syntax, JSON or YAML.</param>
    /// <returns>Verified graph for independent executable derivation.</returns>
    public VerifiedEntryPlan Prepare(string source, string format) =>
        Check(_reader.PrepareLocal(this, source, format));

    /// <summary>Reconstructs a stored release and requires the exact entry graph and descriptor evidence.</summary>
    /// <param name="artifact">Full publication including original source and machine identity.</param>
    /// <returns>The verified release for this installation.</returns>
    public VerifiedEntryPlan Verify(ReleaseArtifact artifact) =>
        Check(_reader.PrepareLocal(this, artifact.Source, artifact.Format, artifact));

    private VerifiedEntryPlan Check(VerifiedEntryPlan plan) =>
        Deployment == null || plan.Graph.Digest == Deployment.ReleaseDigest
            ? plan : throw new ReleaseFailure("digest-mismatch");
}

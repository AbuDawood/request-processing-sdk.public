using RequestProcessing.Core.Workflow.Capabilities;

namespace RequestProcessing.Core.Workflow.Releases;

/// <summary>Identifies an operator-approved executable for a specific release and host policy.</summary>
/// <param name="Target">Immutable release revision.</param>
/// <param name="ReleaseDigest">Independent compiler identity.</param>
/// <param name="Manifest">Expected scoped policy and canonical digest.</param>
/// <param name="Provider">Opaque provider family.</param>
/// <param name="ProviderVersion">Positive revision of the provider binding, independent of its graph.</param>
/// <param name="Executable">Artifact identifier, revision and exact binary digest.</param>
public sealed record DeploymentPin(ReleaseKey Target, string ReleaseDigest, HostManifestRef Manifest,
    string Provider, int ProviderVersion, ExecutableRef Executable)
{
    /// <summary>Checks bounded names, exact revisions and digest syntax before contacting storage.</summary>
    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Target);
        ArgumentNullException.ThrowIfNull(Manifest);
        ArgumentNullException.ThrowIfNull(Executable);
        _ = new CapabilityRef(Target.Id, Target.Version, ReleaseDigest);
        CapabilityRef.Name(Provider);
        CapabilityRef.Revision(ProviderVersion);
    }
}

/// <summary>Names the precise selection observed by a prospective guarded operation.</summary>
/// <param name="Selection">Release key and monotonic generation.</param>
/// <param name="Digest">Digest covering the scoped deployment and change identity.</param>
public sealed record ConfigurationGuard(RouteSelection Selection, string Digest);

/// <summary>Returns the immutable audit entry together with its verified deployment.</summary>
/// <param name="Receipt">Committed change including the original operator and time.</param>
/// <param name="Metadata">Checked evidence belonging to that change.</param>
public sealed record ConfiguredSelection(SelectionReceipt Receipt, ActivationMetadata Metadata)
{
    /// <summary>Identifies this snapshot for a conditional current read.</summary>
    public ConfigurationGuard Guard => new(Receipt.Change.Current, Metadata.Digest);
}

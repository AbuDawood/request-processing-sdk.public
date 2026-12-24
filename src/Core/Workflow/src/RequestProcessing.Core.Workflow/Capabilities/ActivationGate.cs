using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Capabilities;

/// <summary>Pairs a verified service-free release with the exact checked host manifest, before any route write.</summary>
public sealed class CheckedActivation
{
    /// <summary>Retains both independent identities after all compatibility checks.</summary>
    /// <param name="release">Exact published release read from the trusted catalog.</param>
    /// <param name="manifest">Checked policy for the same scoped route and release key.</param>
    internal CheckedActivation(VerifiedRelease release, HostManifest manifest)
    {
        Release = release;
        Manifest = manifest;
    }

    /// <summary>Gives the published artifact and immutable plan with their original digest.</summary>
    public VerifiedRelease Release
    {
        get;
    }

    /// <summary>Gives the independent host policy and its exact manifest reference.</summary>
    public HostManifest Manifest
    {
        get;
    }
}

/// <summary>Checks compatibility with the current service-free publication format. Owns no route writer.</summary>
/// <param name="reader">Trusted catalog reader that verifies the stored graph, format and compiler identity.</param>
public sealed class ActivationGate(IReleaseReader reader)
{
    /// <summary>Verifies the intended target and refuses every nonempty service selection for reader one.</summary>
    /// <param name="route">Trusted activation route.</param>
    /// <param name="target">Intended release revision.</param>
    /// <param name="releaseDigest">Expected release digest, independent of host policy.</param>
    /// <param name="manifest">Complete checked host selection.</param>
    /// <param name="expected">Independently pinned scoped manifest identity.</param>
    /// <param name="cancellationToken">Cancels the publication read.</param>
    /// <returns>A verified pairing only. This check cannot commit an activation or admit a case.</returns>
    public async Task<CheckedActivation> CheckAsync(ReleaseRouteKey route, ReleaseKey target, string releaseDigest,
        HostManifest manifest, HostManifestRef expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        manifest.Verify(expected);
        if (manifest.Route != route || manifest.Target != target)
        {
            throw new BindingFailure("selection-mismatch", "/selection");
        }
        var release = await reader.ReadAsync(route.Scope, target, releaseDigest, cancellationToken);
        var artifact = release.Artifact;
        if (artifact.Reader != 1)
        {
            throw new BindingFailure("unsupported-reader", "/release");
        }
        if (artifact.Scope != route.Scope || artifact.Key != target || artifact.Digest != releaseDigest
            || release.Plan.Digest != releaseDigest || release.Plan.ReleaseId != target.Id
            || release.Plan.ReleaseVersion != target.Version)
        {
            throw new BindingFailure("release-mismatch", "/release");
        }
        if (manifest.Slots.Count != 0)
        {
            throw new BindingFailure("unsupported-bindings", "/slots");
        }
        return new CheckedActivation(release, manifest);
    }
}

using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Definitions;

namespace RequestProcessing.Core.Workflow.Releases;

/// <summary>Publishes and resolves revisions using the workflow/1 compiler and an atomic store.</summary>
/// <param name="store">Private catalog persistence.</param>
/// <param name="compiler">Offline profile validator and linker.</param>
/// <param name="clock">Trusted publication clock.</param>
public sealed class DurableReleaseCatalog(IReleaseStore store, WorkflowCompiler compiler, TimeProvider clock) : IReleaseReader
{
    /// <summary>Claims both immutable keys without selecting a release.</summary>
    /// <param name="scope">Trusted catalog.</param>
    /// <param name="source">Complete source retained on first acceptance.</param>
    /// <param name="format">Authored syntax.</param>
    /// <param name="publisher">Publisher identity supplied by the host.</param>
    /// <param name="reason">Nonblank justification.</param>
    /// <param name="cancellationToken">Cancels pending work.</param>
    /// <returns>The original publication for equivalent content.</returns>
    public async Task<VerifiedRelease> PublishAsync(ReleaseScope scope, string source, string format,
        string publisher, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(publisher);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var compilation = compiler.Compile(source, format);
        if (compilation.Plan is not { } plan)
        {
            var error = compilation.Diagnostics[0];
            throw new ReleaseFailure(error.Code, error);
        }
        var candidate = ReleaseArtifact.Create(scope, plan, source, format, publisher, reason, clock.GetUtcNow().ToUniversalTime());
        ReleaseScope.Validate(candidate.Key);
        ReleaseScope.Coordinate(candidate.MachineId);
        var winner = await store.ClaimAsync(candidate, cancellationToken);
        var verified = winner.Verify(compiler, scope, candidate.Key);
        return winner.Digest == plan.Digest ? verified : throw new ReleaseFailure("release-conflict");
    }

    /// <summary>Loads and validates exactly one scoped publication.</summary>
    /// <param name="scope">Trusted catalog.</param>
    /// <param name="key">Exact release revision.</param>
    /// <param name="digest">Expected lowercase compiler digest.</param>
    /// <param name="cancellationToken">Cancels pending work.</param>
    /// <returns>The verified first publication or a release failure.</returns>
    public async Task<VerifiedRelease> ReadAsync(ReleaseScope scope, ReleaseKey key, string digest,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ReleaseScope.Validate(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(digest);
        var found = await store.FindAsync(scope, key, cancellationToken) ?? throw new ReleaseFailure("missing-release");
        var verified = found.Verify(compiler, scope, key);
        return verified.Plan.Digest == digest ? verified : throw new ReleaseFailure("digest-mismatch");
    }

    /// <summary>Publishes one immutable timed release or returns the verified original publication.</summary>
    /// <param name="plan">Independently verified task, host and calendar policy.</param>
    /// <param name="publisher">Authenticated publisher.</param>
    /// <param name="reason">Nonblank justification.</param>
    /// <param name="cancellationToken">Cancels publication before commit.</param>
    /// <returns>Provenance of the original publication for this release identity.</returns>
    public async Task<TimedPublication> PublishTimedAsync(VerifiedTimedPlan plan, string publisher, string reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(publisher);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var candidate = TimedPublication.Create(plan, publisher, reason, clock.GetUtcNow().ToUniversalTime());
        ReleaseScope.Validate(candidate.Key);
        var winner = await store.ClaimAsync(candidate, cancellationToken);
        if (winner.Digest != candidate.Digest)
        {
            throw new ReleaseFailure("release-conflict");
        }
        plan.Verify(winner);
        return new(winner.Key, winner.Digest, winner.Publisher, winner.Reason, winner.AtUtc);
    }

    /// <summary>Recompiles the stored timed release against its independent historical installation.</summary>
    /// <param name="plan">Expected deployment, authority and task dependencies.</param>
    /// <param name="cancellationToken">Cancels the catalog read.</param>
    /// <returns>A newly verified graph for the exact requested installation.</returns>
    public async Task<VerifiedTimedPlan> ReadTimedAsync(VerifiedTimedPlan plan,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var artifact = await store.FindAsync(plan.Manifest.Route.Scope, plan.Manifest.Target, cancellationToken)
            ?? throw new ReleaseFailure("missing-release");
        return plan.Verify(artifact);
    }

    /// <summary>Reads the exact installed entry without allowing a service-free fallback.</summary>
    /// <param name="profile">Trusted local installation and deployment pin.</param>
    /// <param name="digest">Original release digest from the protected deployment.</param>
    /// <param name="cancellationToken">Cancels the publication read.</param>
    /// <returns>The verified initial request and its declared terminal outcome.</returns>
    public async Task<VerifiedEntryPlan> ReadLocalEntryAsync(LocalEntryProfile profile, string digest,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var pin = profile.Deployment ?? throw new ReleaseFailure("unsupported-reader");
        if (pin.ReleaseDigest != digest)
        {
            throw new ReleaseFailure("digest-mismatch");
        }
        var artifact = await store.FindAsync(profile.Manifest.Route.Scope, pin.Target, cancellationToken)
            ?? throw new ReleaseFailure("missing-release");
        return profile.Verify(artifact);
    }

    /// <summary>Claims an inert entry revision using an independently approved host manifest.</summary>
    /// <param name="scope">Trusted catalog.</param>
    /// <param name="source">Complete single-entry source.</param>
    /// <param name="format">Authored syntax.</param>
    /// <param name="registry">Installed durable declarations.</param>
    /// <param name="plan">Exact host rules and candidate link.</param>
    /// <param name="expected">Approved manifest identity.</param>
    /// <param name="publisher">Publisher identity supplied by the host.</param>
    /// <param name="reason">Nonblank justification.</param>
    /// <param name="cancellationToken">Cancels pending work.</param>
    /// <returns>The verified first receipt for equivalent content.</returns>
    public async Task<EntryPublication> PublishEntryAsync(ReleaseScope scope, string source, string format,
        ServiceRegistry registry, BindingPlan plan, HostManifestRef expected, string publisher, string reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publisher);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var reader = new EntryPublicationReader(scope, registry, plan, expected);
        var candidate = reader.Prepare(source, format, publisher, reason, clock.GetUtcNow().ToUniversalTime());
        var winner = await store.ClaimAsync(candidate, cancellationToken);
        return winner.Digest == candidate.Digest ? reader.Verify(winner) : throw new ReleaseFailure("release-conflict");
    }

    /// <summary>Rechecks a historical entry against an exact release and the approved host evidence.</summary>
    /// <param name="scope">Trusted catalog.</param>
    /// <param name="key">Exact release revision.</param>
    /// <param name="digest">Expected canonical release digest.</param>
    /// <param name="registry">Installed historical declarations.</param>
    /// <param name="plan">Host rules and exact historical link.</param>
    /// <param name="expected">Approved manifest identity.</param>
    /// <param name="cancellationToken">Cancels pending work.</param>
    /// <returns>The verified first receipt without any execution rights.</returns>
    public async Task<EntryPublication> ReadEntryAsync(ReleaseScope scope, ReleaseKey key, string digest,
        ServiceRegistry registry, BindingPlan plan, HostManifestRef expected, CancellationToken cancellationToken = default)
    {
        ReleaseScope.Validate(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(digest);
        var reader = new EntryPublicationReader(scope, registry, plan, expected);
        if (key != plan.Selection.Target)
        {
            throw new BindingFailure("selection-mismatch", "/selection");
        }
        var found = await store.FindAsync(scope, key, cancellationToken) ?? throw new ReleaseFailure("missing-release");
        var verified = reader.Verify(found);
        return verified.Digest == digest ? verified : throw new ReleaseFailure("digest-mismatch");
    }
}

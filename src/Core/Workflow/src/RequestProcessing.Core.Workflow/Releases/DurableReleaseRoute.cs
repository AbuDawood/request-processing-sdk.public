using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Definitions;

namespace RequestProcessing.Core.Workflow.Releases;

/// <summary>Selects a verified publication for one route. Rollback is a new change.</summary>
/// <param name="route">Trusted route bound to one catalog.</param>
/// <param name="reader">Exact publication reader.</param>
/// <param name="store">Atomic head and history persistence.</param>
/// <param name="clock">Trusted activation clock.</param>
public sealed class DurableReleaseRoute(ReleaseRouteKey route, IReleaseReader reader, IRouteSelectionStore store, TimeProvider clock)
{
    private readonly VerifiedTimedPlan? _timed;
    private readonly LocalEntryProfile? _localEntry;

    /// <summary>Opts this route into a single trusted entry installation while retaining ordinary release reads.</summary>
    /// <param name="route">Authorized route coordinates.</param>
    /// <param name="reader">Exact catalog for the selected release.</param>
    /// <param name="store">Atomic selection and history persistence.</param>
    /// <param name="clock">Trusted activation clock.</param>
    /// <param name="localEntry">Optional local installation, absent for ordinary admission.</param>
    public DurableReleaseRoute(ReleaseRouteKey route, IReleaseReader reader, IRouteSelectionStore store, TimeProvider clock,
        LocalEntryProfile? localEntry) : this(route, reader, store, clock) => _localEntry = localEntry;

    /// <summary>Installs the selected reader for publication verification and guarded activation.</summary>
    /// <param name="route">Authorized route.</param>
    /// <param name="reader">Historical catalog reader.</param>
    /// <param name="store">Atomic selection and history persistence.</param>
    /// <param name="clock">Trusted activation clock.</param>
    /// <param name="localEntry">Optional local operation installation.</param>
    /// <param name="timed">Optional timed task installation.</param>
    public DurableReleaseRoute(ReleaseRouteKey route, IReleaseReader reader, IRouteSelectionStore store, TimeProvider clock,
        LocalEntryProfile? localEntry, VerifiedTimedPlan? timed) : this(route, reader, store, clock, localEntry) => _timed = timed;

    /// <summary>Reads a consistent snapshot of the current selection and its history.</summary>
    /// <param name="cancellationToken">Cancels pending work.</param>
    /// <returns>Committed history in generation order.</returns>
    public Task<SelectionSnapshot> InspectAsync(CancellationToken cancellationToken = default) =>
        store.InspectAsync(route, cancellationToken);

    /// <summary>Applies an exact compare-and-swap or reconciles a previously committed change.</summary>
    /// <param name="changeId">Stable nonempty identifier, reused only to retry the same command.</param>
    /// <param name="expected">Previous selection including its generation.</param>
    /// <param name="target">Published release to select.</param>
    /// <param name="digest">Expected compiler digest of that release.</param>
    /// <param name="actor">Trusted operator.</param>
    /// <param name="reason">Justification for this change.</param>
    /// <param name="cancellationToken">Cancels pending work.</param>
    /// <returns>Original committed receipt, even if the head has since advanced.</returns>
    public async Task<SelectionReceipt> ActivateAsync(Guid changeId, RouteSelection expected, ReleaseKey target,
        string digest, string actor, string reason, CancellationToken cancellationToken = default)
    {
        var next = Next(changeId, expected, target, actor, reason);
        await reader.ReadAsync(route.Scope, target, digest, cancellationToken);
        var change = new RouteChange(expected, next, actor, reason, clock.GetUtcNow().ToUniversalTime());
        var receipt = await store.CommitAsync(route, new(changeId, change), cancellationToken);
        RequireSameIntent(changeId, change, receipt);
        return receipt;
    }

    private IConfiguredSelectionStore Configured => store as IConfiguredSelectionStore
        ?? throw new ReleaseFailure("configuration-unsupported");

    private static RouteSelection Next(Guid changeId, RouteSelection expected, ReleaseKey target, string actor, string reason)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (changeId == Guid.Empty || expected.Generation < 0 || (expected.Generation == 0) != (expected.Release is null))
        {
            throw new ArgumentException("Expected a stable change ID and a consistent prior selection.");
        }
        if (expected.Release is { } prior)
        {
            ReleaseScope.Validate(prior);
        }
        return new RouteSelection(target, checked(expected.Generation + 1));
    }

    private static void RequireSameIntent(Guid id, RouteChange change, SelectionReceipt receipt)
    {
        if (receipt.Id != id || receipt.Change != change with
        {
            AtUtc = receipt.Change.AtUtc
        })
        {
            throw new ReleaseFailure("change-conflict");
        }
    }

    /// <summary>Checks a trusted deployment against this route's reader and atomically selects its configuration.</summary>
    /// <param name="changeId">Stable identifier for this intent and its retries.</param>
    /// <param name="expected">Required previous release and generation.</param>
    /// <param name="pin">Independent operator-approved deployment identity.</param>
    /// <param name="manifest">Checked host policy to compare with the deployment.</param>
    /// <param name="actor">Authenticated operator.</param>
    /// <param name="reason">Reason for the activation or rollback.</param>
    /// <param name="cancellationToken">Cancels pending work before commit.</param>
    /// <returns>The exact original generation and pins, including on replay.</returns>
    public async Task<ConfiguredSelection> ActivateConfiguredAsync(Guid changeId, RouteSelection expected, DeploymentPin pin,
        HostManifest manifest, string actor, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pin);
        pin.Validate();
        var next = Next(changeId, expected, pin.Target, actor, reason);
        _ = Configured;
        var checkedActivation = await new ActivationGate(reader).CheckAsync(route, pin.Target, pin.ReleaseDigest,
            manifest, pin.Manifest, cancellationToken);
        var receipt = new SelectionReceipt(changeId, new(expected, next, actor, reason, clock.GetUtcNow().ToUniversalTime()));
        var metadata = ActivationMetadata.Create(receipt, pin, checkedActivation);
        return await CommitAsync(receipt, metadata, cancellationToken);
    }

    /// <summary>Activates only the explicitly installed reader-two deployment and its verified request graph.</summary>
    /// <param name="changeId">Stable command identity.</param>
    /// <param name="expected">Exact prior route generation.</param>
    /// <param name="pin">Proposed deployment and executable.</param>
    /// <param name="actor">Trusted operator.</param>
    /// <param name="reason">Nonblank justification.</param>
    /// <param name="cancellationToken">Cancels before activation is committed.</param>
    /// <returns>First committed configuration for the command.</returns>
    public async Task<ConfiguredSelection> ActivateLocalEntryAsync(Guid changeId, RouteSelection expected,
        DeploymentPin pin, string actor, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pin);
        var next = Next(changeId, expected, pin.Target, actor, reason);
        var installation = await CheckLocalAsync(pin, cancellationToken);
        var receipt = new SelectionReceipt(changeId, new(expected, next, actor, reason, clock.GetUtcNow().ToUniversalTime()));
        return await CommitAsync(receipt, ActivationMetadata.CreateLocal(receipt, installation), cancellationToken);
    }

    /// <summary>Activates the installed timed graph after checking its publication and executable.</summary>
    /// <param name="changeId">Stable activation command.</param>
    /// <param name="expected">Exact prior generation.</param>
    /// <param name="pin">Independently installed timed deployment.</param>
    /// <param name="actor">Authenticated operator.</param>
    /// <param name="reason">Nonblank justification.</param>
    /// <param name="cancellationToken">Cancels before activation commits.</param>
    /// <returns>First committed configuration for the command.</returns>
    public async Task<ConfiguredSelection> ActivateTimedAsync(Guid changeId, RouteSelection expected,
        DeploymentPin pin, string actor, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pin);
        var next = Next(changeId, expected, pin.Target, actor, reason);
        var installation = await CheckTimedAsync(pin, cancellationToken);
        var receipt = new SelectionReceipt(changeId, new(expected, next, actor, reason, clock.GetUtcNow().ToUniversalTime()));
        return await CommitAsync(receipt, ActivationMetadata.CreateTimed(receipt, installation), cancellationToken);
    }

    private Task<VerifiedTimedPlan> CheckTimedAsync(DeploymentPin pin, CancellationToken token)
    {
        if (_timed?.Deployment == null || reader is not DurableReleaseCatalog catalog)
        {
            throw new ReleaseFailure("unsupported-reader");
        }
        if (_timed.Deployment != pin || _timed.Manifest.Route != route)
        {
            throw new ReleaseFailure("deployment-mismatch");
        }
        return catalog.ReadTimedAsync(_timed, token);
    }

    private async Task<LocalEntryProfile> CheckLocalAsync(DeploymentPin pin, CancellationToken token)
    {
        if (_localEntry?.Deployment == null || reader is not DurableReleaseCatalog catalog)
        {
            throw new ReleaseFailure("unsupported-reader");
        }
        if (_localEntry.Deployment != pin || _localEntry.Manifest.Route != route)
        {
            throw new ReleaseFailure("deployment-mismatch");
        }
        await catalog.ReadLocalEntryAsync(_localEntry, pin.ReleaseDigest, token);
        return _localEntry;
    }

    private async Task<ConfiguredSelection> CommitAsync(SelectionReceipt receipt, ActivationMetadata metadata, CancellationToken token)
    {
        var winner = await Configured.CommitConfiguredAsync(route, new(receipt, metadata), token);
        RequireSameIntent(receipt.Id, receipt.Change, winner.Receipt);
        return winner.Metadata.Digest == metadata.Digest ? winner : throw new ReleaseFailure("change-conflict");
    }

    /// <summary>Reads the current verified deployment with an optional in-transaction comparison.</summary>
    /// <param name="expected">Require this exact head and configuration if supplied.</param>
    /// <param name="cancellationToken">Cancels pending reads.</param>
    /// <returns>A verified snapshot. A subsequent detached write needs its own guard.</returns>
    public Task<ConfiguredSelection> CurrentAsync(ConfigurationGuard? expected = null, CancellationToken cancellationToken = default) =>
        ReadAsync(null, expected, cancellationToken);

    /// <summary>Retrieves a prior verified configuration without consulting current host policy.</summary>
    /// <param name="generation">Exact positive generation.</param>
    /// <param name="cancellationToken">Cancels pending reads.</param>
    /// <returns>The historical receipt and pins after publication verification.</returns>
    public Task<ConfiguredSelection> AtAsync(long generation, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(generation);
        return ReadAsync(generation, null, cancellationToken);
    }

    private async Task<ConfiguredSelection> ReadAsync(long? generation, ConfigurationGuard? expected, CancellationToken token)
    {
        var result = await Configured.ReadConfiguredAsync(route, generation, expected, token);
        if (generation.HasValue && result.Guard.Selection.Generation != generation)
        {
            throw new ReleaseFailure("corrupt-history");
        }
        if (expected != null && expected != result.Guard)
        {
            throw new ReleaseFailure("stale-selection");
        }
        var metadata = ActivationMetadata.Restore(route, result.Receipt, result.Metadata.Digest, result.Metadata.Encode(), _localEntry, _timed);
        var pin = metadata.Deployment;
        if (metadata.IsTimed)
        {
            await CheckTimedAsync(pin, token);
        }
        else if (metadata.Manifest.Slots.Count == 0)
        {
            await new ActivationGate(reader).CheckAsync(route, pin.Target, pin.ReleaseDigest, metadata.Manifest, pin.Manifest, token);
        }
        else
        {
            await CheckLocalAsync(pin, token);
        }
        return new(result.Receipt, metadata);
    }
}

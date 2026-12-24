namespace RequestProcessing.Core.Workflow.Releases;

/// <summary>Captures one route selection for use as a compare-and-swap expectation.</summary>
/// <param name="Release">Selected public release key, or null before first activation.</param>
/// <param name="Generation">Revision of the selection, starting at zero and increasing on each activation.</param>
public sealed record RouteSelection(ReleaseKey? Release, long Generation);

/// <summary>Describes one accepted activation or rollback in the route's history.</summary>
/// <param name="Previous">Selection replaced by this change.</param>
/// <param name="Current">Selection applied to subsequent starts.</param>
/// <param name="Actor">Identity supplied by the trusted rehearsal host.</param>
/// <param name="Reason">Host-provided explanation for the selection.</param>
/// <param name="AtUtc">UTC time of this change according to the rehearsal clock.</param>
public sealed record RouteChange(RouteSelection Previous, RouteSelection Current, string Actor, string Reason, DateTimeOffset AtUtc);

/// <summary>Owns the current release, history and start receipts of a single in-memory rehearsal route.</summary>
public sealed class ReleaseRoute
{
    private readonly ReleaseCatalog catalog;
    private readonly TimeProvider clock;
    private readonly Lock gate = new();
    private readonly List<RouteChange> history = new();
    private readonly Dictionary<string, WorkflowAdmission> admissions = new(StringComparer.Ordinal);
    private RouteSelection current = new(null, 0);
    private PublishedRelease? selected;
    private bool bound;

    /// <summary>Creates an unselected route with its own start keys and activation history.</summary>
    /// <param name="catalog">Publication scope from which this route can select releases.</param>
    /// <param name="clock">Clock for the activation history, defaulting to the system UTC clock.</param>
    public ReleaseRoute(ReleaseCatalog catalog, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        this.catalog = catalog;
        this.clock = clock ?? TimeProvider.System;
    }

    /// <summary>Captures the current selection and generation together, initially null and zero.</summary>
    public RouteSelection Current
    {
        get
        {
            lock (gate)
            {
                return current;
            }
        }
    }

    /// <summary>Returns a stable snapshot of committed route changes in generation order.</summary>
    public IReadOnlyList<RouteChange> History
    {
        get
        {
            lock (gate)
            {
                return Array.AsReadOnly(history.ToArray());
            }
        }
    }

    /// <summary>Selects a published release for future starts and advances the generation, including on rollback.</summary>
    /// <param name="target">Exact public release in this route's catalog.</param>
    /// <param name="expected">Prior release and generation observed by the caller.</param>
    /// <param name="actor">Nonblank actor recorded in the route history.</param>
    /// <param name="reason">Nonblank justification for this activation.</param>
    /// <returns>The new selection, including its incremented generation.</returns>
    /// <exception cref="InvalidOperationException">The target is unpublished or the expectation is stale.</exception>
    /// <exception cref="ArgumentException">A required argument is missing or an audit field is blank.</exception>
    public RouteSelection Activate(ReleaseKey target, RouteSelection expected, string actor, string reason)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        // Publications are immutable and never removed during a rehearsal.
        var release = catalog.Resolve(target);
        var atUtc = clock.GetUtcNow().ToUniversalTime();
        lock (gate)
        {
            if (expected != current)
            {
                throw new InvalidOperationException("The expected release or generation does not match the current route.");
            }

            var next = new RouteSelection(release.Key, checked(current.Generation + 1));
            history.Add(new RouteChange(current, next, actor, reason, atUtc));
            selected = release;
            current = next;
            return next;
        }
    }

    /// <summary>Admits a new start once or returns the original receipt before consulting the active selection.</summary>
    /// <param name="startKey">Nonblank case-sensitive key unique to a start within this route.</param>
    /// <param name="inputIdentity">Nonblank immutable identity of the caller's inputs.</param>
    /// <returns>The same immutable admission for every matching retry, even after route changes.</returns>
    /// <exception cref="ArgumentException">The start key or input identity is absent or blank.</exception>
    /// <exception cref="InvalidOperationException">A retry conflicts with the original input or no release is selected.</exception>
    public WorkflowAdmission Admit(string startKey, string inputIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(startKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(inputIdentity);
        lock (gate)
        {
            if (admissions.TryGetValue(startKey, out var original))
            {
                if (original.InputIdentity != inputIdentity)
                {
                    throw new InvalidOperationException("The start key was already used with different inputs.");
                }

                return original;
            }

            if (selected == null)
            {
                throw new InvalidOperationException("Select a published release before admitting a start.");
            }

            var receipt = new WorkflowAdmission(startKey, inputIdentity, current.Generation, selected);
            admissions.Add(startKey, receipt);
            return receipt;
        }
    }

    /// <summary>Assigns the only rehearsal allowed to open sessions on this route for its lifetime.</summary>
    /// <exception cref="InvalidOperationException">A rehearsal already owns or previously owned this route.</exception>
    internal void BindRehearsal()
    {
        lock (gate)
        {
            if (bound)
            {
                throw new InvalidOperationException("This route is already bound to a rehearsal.");
            }

            bound = true;
        }
    }
}

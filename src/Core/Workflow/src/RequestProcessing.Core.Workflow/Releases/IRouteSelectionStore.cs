namespace RequestProcessing.Core.Workflow.Releases;

/// <summary>Identifies one committed change across retries.</summary>
/// <param name="Id">Stable caller-supplied operation identifier within a route.</param>
/// <param name="Change">Immutable selection and audit evidence.</param>
public sealed record SelectionReceipt(Guid Id, RouteChange Change);

/// <summary>Groups the current selection and ordered history at a consistent read point.</summary>
/// <param name="Current">Head of the route.</param>
/// <param name="History">Snapshot of committed changes in generation order.</param>
public sealed record SelectionSnapshot(RouteSelection Current, IReadOnlyList<SelectionReceipt> History);

/// <summary>Owns atomic route transitions independently of case execution.</summary>
public interface IRouteSelectionStore
{
    /// <summary>Conditionally changes the head and appends one change or returns the original receipt on retry.</summary>
    /// <param name="route">Bound selection coordinates.</param>
    /// <param name="proposal">Verified target and exact expectation.</param>
    /// <param name="cancellationToken">Cancels pending work.</param>
    /// <returns>The committed change with this identifier or a stale-selection failure.</returns>
    Task<SelectionReceipt> CommitAsync(ReleaseRouteKey route, SelectionReceipt proposal, CancellationToken cancellationToken);

    /// <summary>Reads committed history and head together.</summary>
    /// <param name="route">Bound selection coordinates.</param>
    /// <param name="cancellationToken">Cancels pending work.</param>
    /// <returns>An immutable snapshot, initially empty at generation zero.</returns>
    Task<SelectionSnapshot> InspectAsync(ReleaseRouteKey route, CancellationToken cancellationToken);
}

/// <summary>Adds atomic configuration persistence without requiring a release-only adapter to support it.</summary>
public interface IConfiguredSelectionStore : IRouteSelectionStore
{
    /// <summary>Commits one checked activation or returns its exact original receipt.</summary>
    /// <param name="route">Authorized route coordinates.</param>
    /// <param name="proposal">Proposed change and checked configuration.</param>
    /// <param name="cancellationToken">Cancels before commit.</param>
    /// <returns>The committed generation and immutable evidence.</returns>
    Task<ConfiguredSelection> CommitConfiguredAsync(ReleaseRouteKey route, ConfiguredSelection proposal,
        CancellationToken cancellationToken);

    /// <summary>Reads a historical generation or guards the current head through the local read transaction.</summary>
    /// <param name="route">Authorized route coordinates.</param>
    /// <param name="generation">Exact positive generation, or null for the head.</param>
    /// <param name="expected">Optional requirement for a current read.</param>
    /// <param name="cancellationToken">Cancels pending work.</param>
    /// <returns>One complete snapshot, failing closed on absent or inconsistent evidence.</returns>
    Task<ConfiguredSelection> ReadConfiguredAsync(ReleaseRouteKey route, long? generation, ConfigurationGuard? expected,
        CancellationToken cancellationToken);
}

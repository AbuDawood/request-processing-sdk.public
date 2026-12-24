namespace RequestProcessing.Core.Workflow.Releases;

/// <summary>Defines the local atomic boundary for a catalog's immutable revisions.</summary>
public interface IReleaseStore
{
    /// <summary>Claims both keys or returns the existing release. Rejects a conflicting machine when the release is new.</summary>
    /// <param name="candidate">Validated publication.</param>
    /// <param name="cancellationToken">Cancels pending work.</param>
    /// <returns>The committed winner, including its original provenance.</returns>
    Task<ReleaseArtifact> ClaimAsync(ReleaseArtifact candidate, CancellationToken cancellationToken);

    /// <summary>Reads the stored artifact together with its referenced machine digest.</summary>
    /// <param name="scope">Authorized catalog.</param>
    /// <param name="key">Exact revision.</param>
    /// <param name="cancellationToken">Cancels pending work.</param>
    /// <returns>The unverified record or null if the release is absent.</returns>
    Task<ReleaseArtifact?> FindAsync(ReleaseScope scope, ReleaseKey key, CancellationToken cancellationToken);
}

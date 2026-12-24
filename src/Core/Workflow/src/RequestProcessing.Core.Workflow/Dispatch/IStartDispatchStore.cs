namespace RequestProcessing.Core.Workflow.Dispatch;

/// <summary>Fences each write by live worker eligibility, exact deployment, claim identity, generation and database time.</summary>
public interface IStartDispatchStore
{
    /// <summary>Restores a scoped admission and acquires its lease unless confirmation already exists.</summary>
    /// <param name="worker">Trusted installed worker binding.</param>
    /// <param name="runId">Public identifier of one committed admission.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>The current claim including existing authorization, or the original confirmation without a lease.</returns>
    Task<StartClaim> AcquireAsync(StartWorker worker, Guid runId, CancellationToken cancellationToken);

    /// <summary>Extends only the original, still-live claim.</summary>
    /// <param name="worker">Trusted installed worker binding.</param>
    /// <param name="claim">Current execution token and admitted context.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>The same claim with its renewed expiry.</returns>
    Task<StartClaim> RenewAsync(StartWorker worker, StartClaim claim, CancellationToken cancellationToken);

    /// <summary>Releases a live claim without erasing any durable send or confirmation evidence.</summary>
    /// <param name="worker">Trusted installed worker binding.</param>
    /// <param name="claim">Only the current owner may release its lease.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>Completion after the fenced release commits.</returns>
    Task ReleaseAsync(StartWorker worker, StartClaim claim, CancellationToken cancellationToken);

    /// <summary>Appends the sole send authorization. An existing fact must refuse any additional send.</summary>
    /// <param name="worker">Trusted installed worker binding.</param>
    /// <param name="claim">Live claim without prior authorization.</param>
    /// <param name="reference">Stable provider reference derived from the scoped admission.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>Completion only upon a newly committed authorization.</returns>
    Task AuthorizeAsync(StartWorker worker, StartClaim claim, string reference, CancellationToken cancellationToken);

    /// <summary>Appends the verified initial visit against the existing authorization and closes the lease.</summary>
    /// <param name="worker">Trusted installed worker binding.</param>
    /// <param name="claim">Live claim carrying the original authorization reference.</param>
    /// <param name="confirmation">Unique committed milestone from the installed provider.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>Completion after the evidence and lease closure commit together.</returns>
    Task ConfirmAsync(StartWorker worker, StartClaim claim, StartConfirmation confirmation, CancellationToken cancellationToken);
}

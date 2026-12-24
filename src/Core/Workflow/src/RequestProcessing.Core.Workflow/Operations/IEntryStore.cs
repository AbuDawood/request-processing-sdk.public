using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Signals;

namespace RequestProcessing.Core.Workflow.Operations;

/// <summary>Owns committed invocation rights and database-clock recovery claims.</summary>
public interface IEntryStore
{
    /// <summary>Installs one immutable obligation and protected wait under trusted setup authority.</summary>
    /// <typeparam name="T">Installed local argument type.</typeparam>
    /// <param name="worker">Pinned deployment and group.</param>
    /// <param name="runId">Run with a confirmed native request visit.</param>
    /// <param name="input">Original canonical operation input.</param>
    /// <param name="cancellationToken">Cancels uncommitted work.</param>
    /// <returns>The original obligation, including on identical setup replay.</returns>
    Task<LocalEntryIntent> RegisterAsync<T>(StartWorker worker, Guid runId, WorkflowPayload<T> input,
        CancellationToken cancellationToken = default);

    /// <summary>Finds confirmed eligible visits still missing protected setup.</summary>
    /// <param name="worker">Pinned deployment and group.</param>
    /// <param name="limit">Maximum number of runs from one to one hundred.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>Confirmed public runs awaiting registration.</returns>
    Task<IReadOnlyList<Guid>> PendingAsync(StartWorker worker, int limit, CancellationToken cancellationToken = default);

    /// <summary>Discovers pending obligations without conferring ownership.</summary>
    /// <param name="worker">Pinned deployment and group.</param>
    /// <param name="limit">Maximum number of runs from one to one hundred.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>Eligible public runs in due order.</returns>
    Task<IReadOnlyList<Guid>> DueAsync(StartWorker worker, int limit, CancellationToken cancellationToken = default);

    /// <summary>Claims pending work or returns the previously stored terminal receipt.</summary>
    /// <param name="worker">Pinned deployment, group and lease.</param>
    /// <param name="runId">Public run owning the operation.</param>
    /// <param name="cancellationToken">Cancels uncommitted work.</param>
    /// <returns>Current ownership, prior authorization and investigation progress.</returns>
    Task<EntryClaim> AcquireAsync(StartWorker worker, Guid runId, CancellationToken cancellationToken = default);

    /// <summary>Reauthorizes cached disclosure against the original intent and current grant.</summary>
    /// <param name="worker">Installed deployment and group.</param>
    /// <param name="claim">Previously completed operation.</param>
    /// <param name="grant">Current authenticated response permission.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>Original verified receipt when disclosure remains permitted.</returns>
    Task<SignalReceipt> CheckReceiptAsync(StartWorker worker, EntryClaim claim, AdmissionAccess grant,
        CancellationToken cancellationToken = default);

    /// <summary>Extends a live lease without changing the operation or its rights.</summary>
    /// <param name="worker">Pinned deployment, group and lease.</param>
    /// <param name="claim">Current verified ownership.</param>
    /// <param name="cancellationToken">Cancels uncommitted work.</param>
    /// <returns>The original claim with renewed expiry.</returns>
    Task<EntryClaim> RenewAsync(StartWorker worker, EntryClaim claim, CancellationToken cancellationToken = default);

    /// <summary>Commits a single send right. An uncertain acknowledgement permits lookup only.</summary>
    /// <param name="worker">Pinned deployment and group.</param>
    /// <param name="claim">Current ownership before first dispatch or after an eligible due decision.</param>
    /// <param name="grant">Current host permission for the exact protected response.</param>
    /// <param name="cancellationToken">Cancels uncommitted work.</param>
    /// <returns>Ownership with a newly issued authorization. Reuse is refused.</returns>
    Task<EntryClaim> AuthorizeAsync(StartWorker worker, EntryClaim claim, AdmissionAccess grant,
        CancellationToken cancellationToken = default);

    /// <summary>Consumes one durable lookup allowance for the original authorized operation.</summary>
    /// <param name="worker">Pinned deployment and group.</param>
    /// <param name="claim">Currently authorized operation under live ownership.</param>
    /// <param name="grant">Current host permission for the exact protected response.</param>
    /// <param name="cancellationToken">Cancels uncommitted work.</param>
    /// <returns>Ownership with the updated probe count.</returns>
    Task<EntryClaim> ProbeAsync(StartWorker worker, EntryClaim claim, AdmissionAccess grant,
        CancellationToken cancellationToken = default);

    /// <summary>Releases only current ownership while preserving every prior decision.</summary>
    /// <param name="worker">Pinned deployment and group.</param>
    /// <param name="claim">Live owner of the original operation.</param>
    /// <param name="cancellationToken">Cancels uncommitted work.</param>
    /// <returns>Completion after the conditional release.</returns>
    Task ReleaseAsync(StartWorker worker, EntryClaim claim, CancellationToken cancellationToken = default);
}

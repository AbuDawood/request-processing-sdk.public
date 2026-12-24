using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Dispatch;

namespace RequestProcessing.Core.Workflow.Operations;

/// <summary>Records why the invocation stopped or when the same operation may next be attempted.</summary>
/// <param name="Code">Stable, payload-free disposition.</param>
/// <param name="DueUtc">Earliest next reservation on the catalog clock, absent for a final disposition.</param>
public sealed record EntryDecision(string Code, DateTimeOffset? DueUtc);

/// <summary>Applies the original binding's budget to a definitive failure of one background invocation.</summary>
public static class EntryRetry
{
    /// <summary>Chooses a single eligible instant without shortening the service delay or original timeout.</summary>
    /// <param name="policy">Published and independently installed settings.</param>
    /// <param name="authorization">Current invocation with the first reservation's deadline.</param>
    /// <param name="now">Catalog time at the failure decision.</param>
    /// <param name="transient">True only for an eligible failure with no possible external effect.</param>
    /// <param name="retryAfterUtc">Earliest permitted retry reported by the service.</param>
    /// <param name="jitterSeconds">One bounded sample, recorded in the resulting durable due time.</param>
    /// <returns>The time to retry or the reason another attempt is prohibited.</returns>
    public static EntryDecision Decide(EntryPolicy policy, EntryAuthorization authorization, DateTimeOffset now,
        bool transient, DateTimeOffset? retryAfterUtc, int jitterSeconds)
    {
        if (!transient)
        {
            return new("permanent", null);
        }
        if (policy.Retry is not { } retry || policy.ReplayUnknown || policy.SendLimit is < 2 or > 16 ||
            retry.MaxAttempts != policy.SendLimit || retry.ReserveRecoveryRead && !retry.ReadOnly ||
            policy.InvocationSeconds <= 0 || policy.RetentionSeconds < policy.ExpirySeconds ||
            retry.DelaySeconds <= 0 || retry.MaxDelaySeconds < retry.DelaySeconds ||
            retry.JitterSeconds < 0 || jitterSeconds < 0 || jitterSeconds > retry.JitterSeconds ||
            authorization.AttemptNumber < 1 || authorization.AttemptId == Guid.Empty ||
            authorization.AttemptNumber > 1 && authorization.FirstUtc == null ||
            now < authorization.AtUtc || authorization.FirstUtc > authorization.AtUtc ||
            authorization.DeadlineUtc - (authorization.FirstUtc ?? authorization.AtUtc) != TimeSpan.FromSeconds(policy.ExpirySeconds))
        {
            return new("policy-denied", null);
        }
        if (retry.ReserveRecoveryRead && authorization.AttemptNumber == policy.SendLimit - 1)
        {
            // This terminal decision stores no scheduled instant. Never discard a service's later minimum.
            return new(retryAfterUtc > now ? "policy-denied" : "attempt-exhausted", null);
        }
        if (authorization.AttemptNumber >= policy.SendLimit)
        {
            return new("attempt-exhausted", null);
        }

        var exponential = (long)retry.DelaySeconds << (authorization.AttemptNumber - 1);
        var delay = TimeSpan.FromSeconds(Math.Min(exponential + jitterSeconds, retry.MaxDelaySeconds));
        var timeout = TimeSpan.FromSeconds(policy.InvocationSeconds);
        if (authorization.DeadlineUtc - now < delay + timeout)
        {
            return new("window-exhausted", null);
        }
        var due = now + delay;
        if (retryAfterUtc > due)
        {
            due = retryAfterUtc.Value.ToUniversalTime();
        }
        return authorization.DeadlineUtc - due < timeout
            ? new("window-exhausted", null)
            : new("retry-scheduled", due);
    }
}

/// <summary>Attests that a specific invocation ended without an effect or any outstanding commit.</summary>
public sealed class EntryFailure : Exception
{
    /// <summary>Captures only the calling capability's current invocation and bounded retry hints.</summary>
    /// <param name="invocation">Current direct call, never a receipt lookup.</param>
    /// <param name="transient">Whether this failure can clear without changing the input.</param>
    /// <param name="retryAfterUtc">Optional minimum service delay as an absolute time.</param>
    internal EntryFailure(LocalEntryInvocation invocation, bool transient, DateTimeOffset? retryAfterUtc)
        : base("entry-no-effect")
    {
        Invocation = invocation;
        Transient = transient;
        RetryAfterUtc = retryAfterUtc?.ToUniversalTime();
    }

    /// <summary>Identifies the exact installed call that reported this failure.</summary>
    internal LocalEntryInvocation Invocation
    {
        get;
    }

    /// <summary>Identifies the reservation to close under the original lease.</summary>
    public Guid AttemptId => Invocation.AttemptId;

    /// <summary>Indicates whether another invocation could succeed with the same input.</summary>
    public bool Transient
    {
        get;
    }

    /// <summary>Gives the earliest service-permitted retry instant when supplied.</summary>
    public DateTimeOffset? RetryAfterUtc
    {
        get;
    }
}

/// <summary>Describes one immutable event in the scoped attempt history, without application payloads.</summary>
/// <param name="Sequence">Monotone event position in this operation.</param>
/// <param name="AttemptNumber">Invocation count, including the initial attempt.</param>
/// <param name="AttemptId">Committed send authorization to which this event belongs.</param>
/// <param name="Probe">Independent receipt query number, or zero outside a probe.</param>
/// <param name="Stage">Kind of reservation, decision or outcome evidence.</param>
/// <param name="Code">Fixed classification for this event.</param>
/// <param name="AtUtc">Authoritative recording time.</param>
/// <param name="DueUtc">Stored wake time for a scheduled retry.</param>
/// <param name="EvidenceDigest">Digest of authenticated evidence, when present.</param>
public sealed record EntryAttempt(int Sequence, int AttemptNumber, Guid AttemptId, int Probe, string Stage,
    string Code, DateTimeOffset AtUtc, DateTimeOffset? DueUtc, string? EvidenceDigest)
{
    /// <summary>Identifies a read-only receipt operation independently of the original effect and its deliveries.</summary>
    public string? ProbeOperationId => Probe > 0 ? $"{AttemptId:N}/receipt/{Probe}" : null;
}

/// <summary>Owns the durable budget, retry clock and authorized readback of an installed entry.</summary>
public interface IEntryAttemptStore : IEntryStore
{
    /// <summary>Closes one live invocation, retaining its disposition and any next due instant atomically.</summary>
    /// <param name="worker">Worker of the historical deployment.</param>
    /// <param name="claim">Live claim with the issued attempt, subject to a final ownership check.</param>
    /// <param name="grant">Current authority for the exact operation.</param>
    /// <param name="failure">Definitive no-effect evidence from the same invocation.</param>
    /// <param name="cancellationToken">Cancels uncommitted changes without enabling another invocation.</param>
    /// <returns>Committed disposition.</returns>
    Task<EntryDecision> FailAsync(StartWorker worker, EntryClaim claim, AdmissionAccess grant, EntryFailure failure,
        CancellationToken cancellationToken = default);

    /// <summary>Reads original attempt evidence in order after checking the current disclosure grant.</summary>
    /// <param name="worker">Installed worker and placement.</param>
    /// <param name="runId">Original public run.</param>
    /// <param name="grant">Current authenticated response authority.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Detached journal entries for this run.</returns>
    Task<IReadOnlyList<EntryAttempt>> HistoryAsync(StartWorker worker, Guid runId, AdmissionAccess grant,
        CancellationToken cancellationToken = default);
}

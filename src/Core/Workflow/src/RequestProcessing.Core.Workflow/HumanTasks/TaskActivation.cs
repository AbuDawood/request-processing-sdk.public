using System.Collections.Immutable;

namespace RequestProcessing.Core.Workflow.HumanTasks;

/// <summary>Serializes the invariants for one contiguous task under its session's exclusive gate.</summary>
/// <param name="run">Private run identity.</param>
/// <param name="key">Definition key.</param>
/// <param name="ordinal">Increasing activation ordinal.</param>
public sealed class TaskActivation(Guid run, string key, int ordinal)
{
    private readonly Dictionary<string, DecisionReceipt> _receipts = new(StringComparer.Ordinal);
    private long _floor;
    /// <summary>Identifies this round of the task.</summary>
    public int Ordinal { get; } = ordinal;

    /// <summary>Identifies the originating task key.</summary>
    public string Key { get; } = key;

    /// <summary>Indicates irreversible departure from the task.</summary>
    public bool Closed
    {
        get; private set;
    }

    /// <summary>Holds conflicting authoritative evidence for review.</summary>
    public bool Blocked
    {
        get; private set;
    }

    /// <summary>Contains only the currently actionable target.</summary>
    public AssignmentEvidence? Current
    {
        get; private set;
    }

    /// <summary>Retains immutable prior assignment evidence.</summary>
    public ImmutableList<AssignmentEvidence> History { get; private set; } = [];

    /// <summary>Identifies the sole outstanding resolver operation.</summary>
    public ResolutionIntent? Pending
    {
        get; private set;
    }

    /// <summary>Identifies the exclusive human decision in progress.</summary>
    public DecisionReceipt? Reservation
    {
        get; private set;
    }

    /// <summary>Sets the minimum acceptable assignment revision.</summary>
    public long MinimumRevision => Math.Max(_floor, History.Count == 0 ? 0 : History[^1].Revision);

    /// <summary>Suspends interaction when a verified visit starts resolution.</summary>
    /// <param name="intent">Correlated resolver operation.</param>
    public void Begin(ResolutionIntent intent)
    {
        if (Closed || Blocked || Reservation != null || Pending != null || intent.Run != run || intent.Activation != Ordinal
            || intent.MinimumRevision != MinimumRevision)
        {
            throw new InvalidOperationException("Invalid resolver intent.");
        }
        Current = null;
        Pending = intent;
    }

    /// <summary>Evaluates an incoming assignment without granting access before the native checkpoint.</summary>
    /// <param name="reply">Correlated evidence.</param>
    /// <param name="kind">Required outcome kind.</param>
    /// <returns>Ready, stale or conflict.</returns>
    public string Check(AssignmentReply reply, string kind)
    {
        var value = reply.Assignment;
        if (Closed || Blocked || reply.Intent != Pending || Pending == null || value.Revision <= 0
            || value.Revision < MinimumRevision || value.Kind != kind || string.IsNullOrWhiteSpace(value.Target)
            || string.IsNullOrWhiteSpace(value.Reference) || string.IsNullOrWhiteSpace(value.Reason))
        {
            return "stale";
        }
        if (History.Count != 0 && History[^1].Revision == value.Revision && History[^1] != value)
        {
            Blocked = true;
            return "conflict";
        }
        return "ready";
    }

    /// <summary>Installs the verified target following a successful native application.</summary>
    /// <param name="reply">Original correlated result.</param>
    /// <param name="kind">Required target kind.</param>
    public void Confirm(AssignmentReply reply, string kind)
    {
        if (Check(reply, kind) != "ready")
        {
            throw new InvalidOperationException("Unconfirmed target.");
        }
        Pending = null;
        Current = reply.Assignment;
        if (History.Count == 0 || History[^1] != Current)
        {
            History = History.Add(Current);
        }
    }

    /// <summary>Retires assignment authority after a committed change or a non-actionable visit.</summary>
    /// <param name="floor">Lowest revision accepted by the next query.</param>
    public void Suspend(long floor)
    {
        if (Reservation != null || Closed || floor < MinimumRevision)
        {
            throw new InvalidOperationException("Cannot transfer responsibility.");
        }
        _floor = floor;
        Current = null;
        Pending = null;
    }

    /// <summary>Reserves one live attempt for the current eligible actor.</summary>
    /// <param name="attempt">Submitted command.</param>
    /// <param name="digest">Verified typed input digest.</param>
    /// <param name="visit">Current occurrence.</param>
    /// <param name="owner">Current authoritative revision.</param>
    /// <param name="eligible">Current actor and action grant.</param>
    /// <returns>Reservation status without an owner effect.</returns>
    public string Reserve(DecisionAttempt attempt, string digest, int visit, long owner, bool eligible)
    {
        if (!eligible || string.IsNullOrWhiteSpace(attempt.Id))
        {
            return "denied";
        }
        if (_receipts.TryGetValue(attempt.Id, out var prior))
        {
            return prior.Replay(attempt, digest);
        }
        if (Closed || Blocked || attempt.Run != run || attempt.Visit != visit || attempt.Activation != Ordinal
            || attempt.Assignment != Current?.Revision || attempt.Owner != owner || Reservation != null)
        {
            return "conflict";
        }
        Reservation = new DecisionReceipt(attempt, digest, "reserved", Current!.Target);
        _receipts.Add(attempt.Id, Reservation);
        return "reserved";
    }

    /// <summary>Updates one reservation from matching owner evidence.</summary>
    /// <param name="receipt">Verified result for the reserved request.</param>
    public void Settle(DecisionReceipt receipt)
    {
        if (Reservation == null || Reservation.Attempt != receipt.Attempt || Reservation.Digest != receipt.Digest || Reservation.Target != receipt.Target
            || receipt.Status is not ("uncertain" or "refused" or "applied" or "cancelled")
            || receipt.Status == "applied" && receipt.Outcome == null)
        {
            throw new InvalidOperationException("Receipt mismatch.");
        }
        _receipts[receipt.Attempt.Id] = receipt;
        Reservation = receipt.Status == "uncertain" ? receipt : null;
        if (receipt.Status is "applied" or "cancelled")
        {
            Close();
        }
    }

    /// <summary>Ends this activation and removes every live grant.</summary>
    public void Close()
    {
        if (Reservation != null)
        {
            throw new InvalidOperationException("An outstanding decision must be reconciled.");
        }
        Closed = true;
        Current = null;
        Pending = null;
    }
}

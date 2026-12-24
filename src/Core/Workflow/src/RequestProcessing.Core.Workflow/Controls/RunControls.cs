using RequestProcessing.Core.Workflow.Dispatch;

namespace RequestProcessing.Core.Workflow.Controls;

/// <summary>Independent host permissions. Inspection and task grants never imply these rights.</summary>
public enum ControlAction
{
    /// <summary>Read the current gate and individual command receipts.</summary>
    Read,
    /// <summary>Close the gate and confirm a safe checkpoint.</summary>
    Pause,
    /// <summary>Release one exact hold after reconciling pending work.</summary>
    Resume,
    /// <summary>Look up an uncertain result at its original owner.</summary>
    Reconcile,
    /// <summary>Use a separately reserved final read.</summary>
    RetryOperation,
    /// <summary>Review restricted operational history.</summary>
    Audit
}

/// <summary>Describes the installed worker and original admission used for a live access decision.</summary>
/// <param name="Worker">Verified installation including placement and scope.</param>
/// <param name="RunId">Public run identifier.</param>
/// <param name="Tenant">Tenant from the original admission.</param>
/// <param name="Workload">Workload from the original admission.</param>
public sealed record ControlTarget(StartWorker Worker, Guid RunId, string? Tenant, string? Workload);

/// <summary>Provides a trusted host identity and policy for the current call.</summary>
public interface IControlAuthority
{
    /// <summary>Gets the stable opaque principal code for the authenticated caller.</summary>
    string Actor
    {
        get;
    }

    /// <summary>Checks current authority, including scope, placement, tenant and workload.</summary>
    /// <param name="target">Original admission and exact installation.</param>
    /// <param name="action">The single requested privilege.</param>
    /// <returns>True only for a current, explicit grant.</returns>
    bool Allows(ControlTarget target, ControlAction action);
}

/// <summary>Identifies one immutable operational intent. The authenticated principal comes from the host.</summary>
/// <param name="RunId">Public run identifier.</param>
/// <param name="CommandId">Unique idempotency key within the catalog scope.</param>
/// <param name="Action">Requested intervention.</param>
/// <param name="ExpectedRevision">Current control revision, initially zero.</param>
/// <param name="Reason">Opaque reason code, without free text or business details.</param>
/// <param name="HoldId">Exact effective pause command for a resume.</param>
/// <param name="Generation">Exact generation to release.</param>
/// <param name="Operation">Logical identity required for entry intervention.</param>
/// <param name="Sequence">Last observed fact in the original operation journal.</param>
public sealed record ControlCommand(Guid RunId, Guid CommandId, ControlAction Action, long ExpectedRevision,
    string Reason, Guid? HoldId = null, long Generation = 0, string? Operation = null, long? Sequence = null)
{
    /// <summary>Checks bounded public identifiers without consulting mutable run state.</summary>
    public bool Valid => RunId != Guid.Empty && CommandId != Guid.Empty && ExpectedRevision >= 0 && Code(Reason) &&
        Action switch
        {
            ControlAction.Pause => HoldId == null && Generation == 0 && Operation == null && Sequence == null,
            ControlAction.Resume => HoldId.HasValue && HoldId != Guid.Empty && Generation > 0 && Operation == null && Sequence == null,
            ControlAction.Reconcile or ControlAction.RetryOperation => HoldId == null && Generation == 0 &&
                Operation is { Length: > 0 and <= 256 } && Operation.All(ch => ch is >= '!' and <= '~') && Sequence > 0,
            _ => false
        };

    /// <summary>Validates a restricted actor or reason code for storage.</summary>
    /// <param name="value">Opaque identifier from the trusted host.</param>
    /// <returns>True for lower-case ASCII identifiers up to 64 characters.</returns>
    public static bool Code(string? value) => value is { Length: > 0 and <= 64 } &&
        value.All(ch => char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch) || ch == '-');
}

/// <summary>Reports a historical decision or a separate live observation.</summary>
/// <param name="CommandId">Command at this observation, empty before the first hold.</param>
/// <param name="Disposition">Command outcome or current status label.</param>
/// <param name="Stage">Gate at the time of the observation.</param>
/// <param name="Revision">Control revision at the decision.</param>
/// <param name="HoldId">Active hold at the decision, if any.</param>
/// <param name="Generation">Last allocated generation, independent of claim ownership.</param>
/// <param name="AtUtc">Catalog timestamp for the recorded state.</param>
public sealed record ControlReceipt(Guid CommandId, string Disposition, string Stage, long Revision,
    Guid? HoldId, long Generation, DateTimeOffset AtUtc)
{
    /// <summary>Gets whether the result describes a previous request and grants no dispatch.</summary>
    public bool Replayed
    {
        get; init;
    }
}

/// <summary>Restricted audit evidence without owner bodies or private operation arguments.</summary>
/// <param name="Position">Opaque ordering position for this audit stream.</param>
/// <param name="Action">Requested capability.</param>
/// <param name="Actor">Authenticated host principal.</param>
/// <param name="Reason">Bounded reason code.</param>
/// <param name="ExpectedRevision">Revision seen by the caller.</param>
/// <param name="PriorStage">Gate at entry to the command.</param>
/// <param name="Result">Observation at decision time.</param>
/// <param name="Correlation">Original admission correlation.</param>
/// <param name="OperationDigest">Digest of a referenced operation.</param>
/// <param name="Sequence">Original journal position, if supplied.</param>
/// <param name="Evidence">Digest of the observed provider position.</param>
public sealed record ControlObservation(long Position, string Action, string Actor, string Reason, long ExpectedRevision,
    string PriorStage, ControlReceipt Result, string? Correlation, string? OperationDigest, long? Sequence, string? Evidence);

/// <summary>Applies the hold rules to verified checkpoint evidence without owning an executable continuation.</summary>
/// <param name="Stage">Current admission gate.</param>
/// <param name="Revision">Independent control revision.</param>
/// <param name="Generation">Last hold generation.</param>
/// <param name="HoldId">The pause command opening this hold.</param>
/// <param name="ThroughOrdinal">Last fact to process before reopening admission.</param>
public sealed record ControlGate(string Stage = "enabled", long Revision = 0, long Generation = 0,
    Guid? HoldId = null, long ThroughOrdinal = 0)
{
    /// <summary>Orders a new hold or release against the current gate.</summary>
    /// <param name="command">Validated, authorized intent after idempotency checks.</param>
    /// <param name="closed">Whether the provider already committed a terminal checkpoint.</param>
    /// <returns>The next gate and the reason for a change or refusal.</returns>
    public (ControlGate Gate, string Disposition) Request(ControlCommand command, bool closed)
    {
        if (!command.Valid || closed)
        {
            return (this, "refused");
        }
        if (Revision != command.ExpectedRevision || command.Action == ControlAction.Resume &&
            (HoldId != command.HoldId || Generation != command.Generation))
        {
            return (this, "conflict");
        }
        return command.Action switch
        {
            ControlAction.Pause when Stage == "enabled" =>
                (new("pauseRequested", checked(Revision + 1), checked(Generation + 1), command.CommandId), "pending"),
            ControlAction.Resume when Stage == "paused" =>
                (this with
                {
                    Stage = "resumeRequested",
                    Revision = checked(Revision + 1)
                }, "pending"),
            _ => (this, "refused")
        };
    }

    /// <summary>Evaluates the original authorized control against a fresh, serialized provider boundary.</summary>
    /// <param name="closed">A verified terminal checkpoint was committed.</param>
    /// <param name="busy">An earlier claim or possible advancement remains outstanding.</param>
    /// <param name="last">Highest committed input position.</param>
    /// <param name="settled">Highest fully checked input position.</param>
    /// <returns>A pending gate, effective change, or pause superseded by completion.</returns>
    public (ControlGate Gate, string Disposition) Confirm(bool closed, bool busy, long last, long settled)
    {
        if (settled < 0 || last < settled || ThroughOrdinal > last)
        {
            throw new InvalidOperationException("Inconsistent input positions.");
        }
        if (Stage == "pauseRequested" && closed)
        {
            return (new("enabled", checked(Revision + 1), Generation), "superseded");
        }
        if (busy)
        {
            return (this, "pending");
        }
        return Stage switch
        {
            "pauseRequested" => (this with { Stage = "paused", Revision = checked(Revision + 1) }, "effective"),
            "resumeRequested" when settled < last =>
                (this with
                {
                    Stage = "draining",
                    ThroughOrdinal = last,
                    Revision = checked(Revision + 1)
                }, "pending"),
            "draining" when settled < ThroughOrdinal => (this, "pending"),
            "resumeRequested" or "draining" => (new("enabled", checked(Revision + 1), Generation), "effective"),
            _ => (this, "refused")
        };
    }
}

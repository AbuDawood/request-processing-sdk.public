using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Admissions;

/// <summary>Decides retries and new purpose admissions for a stable subject, one protected purpose at a time.</summary>
public sealed class WorkflowCase
{
    private readonly AdmissionCommand command;
    private readonly AdmissionRecord? existing;

    /// <summary>Reconstitutes the binding and the only purpose relevant to this command under directory protection.</summary>
    /// <param name="command">Authorized submission.</param>
    /// <param name="binding">Committed case placement, absent for a new case.</param>
    /// <param name="existing">Receipt evidence for the submitted purpose, if already admitted.</param>
    public WorkflowCase(AdmissionCommand command, PlacementDecision? binding, AdmissionRecord? existing)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (existing != null && (existing.Identity != command.Identity || existing.Purpose != command.Purpose ||
            existing.Binding != binding))
        {
            throw new ReleaseFailure("corrupt-admission");
        }
        this.command = command;
        this.existing = existing;
        Binding = binding;
    }

    /// <summary>Identifies the immutable historical pair when the case already exists.</summary>
    public PlacementDecision? Binding
    {
        get;
    }

    /// <summary>Reconciles both indexes before release or placement selection. Rejects conflicting key reuse.</summary>
    /// <param name="commandRun">Existing association for this producer key, if any.</param>
    /// <returns>The original receipt for equivalent evidence or null for an absent purpose.</returns>
    public AdmissionReceipt? Recover(Guid? commandRun)
    {
        if (commandRun.HasValue && existing?.Receipt.RunId != commandRun)
        {
            throw new ReleaseFailure(existing is null ? "command-conflict" : "reconciliation-required");
        }
        if (existing != null && !existing.Matches(command.Input()))
        {
            throw new ReleaseFailure("command-conflict");
        }
        return existing?.Receipt;
    }

    /// <summary>Determines whether to establish a new binding or inherit the existing one unchanged.</summary>
    /// <param name="candidate">Preflight checked again by the transaction owner.</param>
    /// <param name="runId">New public ID for this purpose only.</param>
    /// <param name="acceptedUtc">Trusted UTC acceptance time.</param>
    /// <returns>Immutable admission to append with one audit fact and start intent.</returns>
    public AdmissionRecord Admit(AdmissionCandidate candidate, Guid runId, DateTimeOffset acceptedUtc)
    {
        if (existing != null || candidate.WasBound != (Binding != null) ||
            Binding != null && Binding != candidate.Binding)
        {
            throw new ReleaseFailure("stale-case");
        }
        var route = candidate.Selection.Metadata.Manifest.Route;
        if (runId == Guid.Empty || acceptedUtc.Offset != TimeSpan.Zero || route.Scope != command.Identity.Scope ||
            route.Purpose != command.Purpose || candidate.Binding is not { Placement: not null, PolicyRevision: > 0 } ||
            candidate.Eligibility is not { MembershipRevision: > 0, GroupRevision: > 0 } || candidate.Rule.Revision <= 0)
        {
            throw new ReleaseFailure("invalid-admission");
        }
        return new(command.Identity, command.Purpose, new(runId, acceptedUtc), Binding ?? candidate.Binding,
            candidate.Selection, candidate.Eligibility, candidate.Rule.Revision, command.Input());
    }
}

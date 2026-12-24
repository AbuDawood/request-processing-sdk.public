using RequestProcessing.Core.Workflow.HumanTasks;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>Connects a verified scripted task session to authenticated in-process interactions.</summary>
public sealed class TaskInteractionAdapter : InteractionSession
{
    private readonly HumanTaskSession _session;

    /// <summary>Installs the trusted tenant and subject owner for this session's original manifest scope.</summary>
    /// <param name="session">Existing verified session, whose lifetime remains owned by the host.</param>
    /// <param name="tenant">Host-selected tenant within the scope.</param>
    /// <param name="owner">Host-selected subject owner.</param>
    /// <param name="maximumInputScalars">Trusted text bound applied in addition to the pinned command contract.</param>
    public TaskInteractionAdapter(HumanTaskSession session, string? tenant, string owner, int maximumInputScalars)
        : base(session.Inspection.Pins.Manifest.Scope, tenant, owner, maximumInputScalars)
    {
        session.BindInteraction(tenant, owner, maximumInputScalars);
        _session = session;
    }

    /// <summary>Reads the eligible task and revision guards together.</summary>
    /// <param name="actor">Current authenticated reviewer.</param>
    /// <param name="token">Cancels observation.</param>
    /// <returns>The actionable view or null.</returns>
    protected override Task<InteractionView?> ViewAsync(Func<string> actor, CancellationToken token) =>
        _session.ObserveAsync(actor, token);

    /// <summary>Processes the current actor's original conditional choice.</summary>
    /// <param name="actor">Current authenticated reviewer.</param>
    /// <param name="decision">Original view and requested action.</param>
    /// <param name="token">Cancels submission or observation.</param>
    /// <returns>The verified disposition.</returns>
    protected override Task<string> DecideAsync(Func<string> actor, InteractionDecision decision, CancellationToken token) =>
        _session.InteractAsync(actor, decision, token);

    /// <summary>Reads the original result or asks its owner for confirmation.</summary>
    /// <param name="actor">Current authenticated reviewer.</param>
    /// <param name="attemptId">Original decision key.</param>
    /// <param name="reconcile">Check owner evidence on uncertainty.</param>
    /// <param name="token">Cancels observation.</param>
    /// <returns>The original status or null for inaccessible attempts.</returns>
    protected override Task<string?> ReceiptAsync(Func<string> actor, string attemptId, bool reconcile, CancellationToken token) =>
        _session.ReceiptAsync(actor, attemptId, reconcile, token);
}

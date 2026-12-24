using System.Collections.Immutable;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.HumanTasks;

/// <summary>Shows the actions and conditional guards observed together for one authenticated reviewer.</summary>
/// <param name="run">Public session identity.</param>
/// <param name="taskKey">Declared human task.</param>
/// <param name="visit">Current state occurrence.</param>
/// <param name="activation">Current task activation.</param>
/// <param name="assignment">Current responsibility revision.</param>
/// <param name="ownerRevision">Expected decision owner revision.</param>
/// <param name="actions">Eligible actions in this observation.</param>
public sealed class InteractionView(Guid run, string taskKey, int visit, int activation, long assignment,
    long ownerRevision, ImmutableArray<string> actions)
{
    /// <summary>Identifies the original run independently of provider details.</summary>
    public Guid Run { get; } = run;

    /// <summary>Names the authored task.</summary>
    public string TaskKey { get; } = taskKey;

    /// <summary>Identifies the current state occurrence.</summary>
    public int Visit { get; } = visit;

    /// <summary>Identifies the open task activation.</summary>
    public int Activation { get; } = activation;

    /// <summary>Identifies the current assignment revision.</summary>
    public long Assignment { get; } = assignment;

    /// <summary>Identifies the expected owner revision.</summary>
    public long OwnerRevision { get; } = ownerRevision;

    /// <summary>Lists only actions available to this reviewer at observation time.</summary>
    public ImmutableArray<string> Actions { get; } = actions;

    /// <summary>Binds the in-process observation to the original installation and authenticated reviewer.</summary>
    internal (Guid Session, IngressIdentity Reviewer)? Binding
    {
        get; init;
    }
}

/// <summary>Requests one action using the exact view returned to the caller.</summary>
/// <param name="View">Original live-session observation.</param>
/// <param name="AttemptId">Stable key of this human choice.</param>
/// <param name="Action">One offered action.</param>
/// <param name="Input">Private text accepted by the installed command contract.</param>
public sealed record InteractionDecision(InteractionView View, string AttemptId, string Action, string Input)
{
    /// <summary>Omits the private command when formatting a request.</summary>
    /// <returns>Fixed request label.</returns>
    public override string ToString() => nameof(InteractionDecision);
}

/// <summary>Reports a decision disposition without disclosing actor, target or command input.</summary>
/// <param name="AttemptId">Original human choice.</param>
/// <param name="Status">Bounded status including uncertain until the original owner confirms.</param>
public sealed record InteractionReceipt(string AttemptId, string Status);

/// <summary>Connects an embedded client to a trusted, serialized task session.</summary>
/// <param name="scope">Catalog owning the pinned task.</param>
/// <param name="tenant">Host-approved tenant within the scope.</param>
/// <param name="owner">Trusted owner of the subject.</param>
/// <param name="maximumInputScalars">Host limit on text independent of the installed command's byte budget.</param>
public abstract class InteractionSession(ReleaseScope scope, string? tenant, string owner, int maximumInputScalars)
{
    /// <summary>Identifies the trusted installation that returned the view.</summary>
    internal Guid Id { get; } = Guid.NewGuid();

    /// <summary>Bounds the number of Unicode scalars allowed in one decision.</summary>
    internal int MaximumInputScalars
    {
        get;
    } = maximumInputScalars is > 0 and <= 4096
        ? maximumInputScalars : throw new ArgumentOutOfRangeException(nameof(maximumInputScalars));

    /// <summary>Restricts calls to one host allocation.</summary>
    internal IngressScopes Scopes { get; } = new([(scope, tenant)]);

    /// <summary>Identifies the only authorized subject owner.</summary>
    internal string Owner { get; } = ReleaseScope.Coordinate(owner);

    /// <summary>Reads eligible actions and their guards atomically.</summary>
    /// <param name="actor">Rechecks the live actor under the session gate.</param>
    /// <param name="token">Cancels observation.</param>
    /// <returns>A fresh observation, or null when no action is available.</returns>
    protected internal abstract Task<InteractionView?> ViewAsync(Func<string> actor, CancellationToken token);

    /// <summary>Conditionally reserves and submits one authorized human choice.</summary>
    /// <param name="actor">Rechecks the live actor under the session gate.</param>
    /// <param name="decision">Original command with its observed guards.</param>
    /// <param name="token">Cancels before submission or during observation.</param>
    /// <returns>Result of this attempt or its exact prior disposition.</returns>
    protected internal abstract Task<string> DecideAsync(Func<string> actor, InteractionDecision decision, CancellationToken token);

    /// <summary>Checks current disclosure rights before reading or reconciling a receipt.</summary>
    /// <param name="actor">Rechecks the live actor under the session gate.</param>
    /// <param name="attemptId">Original decision identifier.</param>
    /// <param name="reconcile">Whether to consult the owner for an uncertain result.</param>
    /// <param name="token">Cancels observation.</param>
    /// <returns>The original status or null without disclosure.</returns>
    protected internal abstract Task<string?> ReceiptAsync(Func<string> actor, string attemptId, bool reconcile, CancellationToken token);
}

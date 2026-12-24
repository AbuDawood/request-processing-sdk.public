using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Telemetry;

namespace RequestProcessing.Core.Workflow.Operations;

/// <summary>Restricts diagnostics to public identifiers and fixed stages.</summary>
/// <param name="DeliveryId">Fresh identifier for this delivery or reconciliation.</param>
/// <param name="RunId">Admitted public run.</param>
/// <param name="AttemptId">Original committed send authorization.</param>
/// <param name="OperationId">Stable scoped operation digest.</param>
/// <param name="Cause">Immediate public occurrence.</param>
/// <param name="Stage">Fixed diagnostic stage.</param>
public sealed record LocalEntryObservation(Guid DeliveryId, Guid RunId, Guid AttemptId, string OperationId,
    Guid Cause, string Stage);

/// <summary>Supplies the owner's original key and provenance without relying on ambient execution state.</summary>
public sealed class LocalEntryInvocation : IOperationContext
{
    private readonly Action<LocalEntryObservation>? _observe;
    private int _observed;

    /// <summary>Detaches the context for a single authorized send or lookup.</summary>
    /// <param name="claim">Confirmed operation with a committed authorization.</param>
    /// <param name="pin">Historical deployment.</param>
    /// <param name="binding">Installed binding requiring the authorized call.</param>
    /// <param name="lookup">Whether only the independent receipt reader may be used.</param>
    /// <param name="observe">Trusted diagnostic sink.</param>
    internal LocalEntryInvocation(EntryClaim claim, DeploymentPin pin, CapabilityRef binding, bool lookup,
        Action<LocalEntryObservation>? observe)
    {
        var intent = claim.Intent;
        Binding = binding;
        RunId = intent.RunId;
        Release = pin.Target;
        ReleaseDigest = pin.ReleaseDigest;
        VisitId = intent.Wait.Target.Visit;
        OperationId = intent.Operation;
        Key = intent.Key;
        InputDigest = intent.InputDigest;
        CorrelationId = intent.Wait.Correlation;
        Cause = intent.Wait.Cause!;
        AttemptId = claim.Authorization!.AttemptId;
        AttemptNumber = claim.Authorization.AttemptNumber;
        IsLookup = lookup;
        _observe = observe;
    }

    /// <summary>Identifies the original authorized binding before a connector sends.</summary>
    internal CapabilityRef Binding
    {
        get;
    }

    /// <summary>Identifies the admitted public run.</summary>
    public Guid RunId
    {
        get;
    }

    /// <summary>Gives the selected release.</summary>
    public ReleaseKey Release
    {
        get;
    }

    /// <summary>Verifies the original published revision.</summary>
    public string ReleaseDigest
    {
        get;
    }

    /// <summary>Identifies the confirmed request visit.</summary>
    public string VisitId
    {
        get;
    }

    /// <summary>Correlates all activity for the same scoped operation.</summary>
    public string OperationId
    {
        get;
    }

    /// <summary>Identifies the committed invocation, including during receipt lookup.</summary>
    public int AttemptNumber
    {
        get;
    }

    /// <summary>Attests that this invocation ended without an effect and no request can still commit.</summary>
    /// <param name="transient">Whether the same input may succeed under the installed retry policy.</param>
    /// <param name="retryAfterUtc">Optional minimum service retry instant.</param>
    /// <returns>An exception for the installed handler to throw only with definitive evidence of no effect.</returns>
    /// <exception cref="ReleaseFailure">A lookup cannot attest the absence of a prior effect.</exception>
    public EntryFailure NoEffect(bool transient, DateTimeOffset? retryAfterUtc = null) =>
        !IsLookup ? new EntryFailure(this, transient, retryAfterUtc) : throw new ReleaseFailure("entry-blocked");

    /// <summary>Supplies the approved historical correlation to the connector.</summary>
    public string CorrelationId
    {
        get;
    }

    /// <summary>Supplies the original occurrence independently of the correlation.</summary>
    public string Cause
    {
        get;
    }

    /// <summary>Supplies the automatically derived owner key.</summary>
    public string Key
    {
        get;
    }

    /// <summary>Identifies the frozen operation input independently of its key.</summary>
    public string InputDigest
    {
        get;
    }

    /// <summary>Identifies the committed send authorization across subsequent lookups.</summary>
    public Guid AttemptId
    {
        get;
    }

    /// <summary>Distinguishes this ephemeral call from the operation and authorization.</summary>
    public Guid DeliveryId { get; } = Guid.NewGuid();

    /// <summary>Indicates that the connector can only read a prior receipt.</summary>
    public bool IsLookup
    {
        get;
    }

    /// <summary>Allows an intentional application observation without accepting arbitrary log data.</summary>
    public void Observe() => Interlocked.Exchange(ref _observed, 1);

    /// <summary>Emits the interaction after handing off to the owner, keeping diagnostics off the send path.</summary>
    /// <param name="stage">Fixed completion or fault stage.</param>
    /// <param name="telemetry">Optional delivery scope retained through handler completion.</param>
    internal void Finish(string stage, WorkflowTelemetry.Delivery? telemetry)
    {
        Record(IsLookup ? "lookup" : "invoke");
        if (Volatile.Read(ref _observed) != 0)
        {
            Record("handler");
            telemetry?.Record("handler");
        }
        Record(stage);
        telemetry?.Record(stage);
    }

    /// <summary>Emits a bounded internal event without giving the sink control over the outcome.</summary>
    /// <param name="stage">Fixed wrapper stage.</param>
    private void Record(string stage)
    {
        try
        {
            _observe?.Invoke(new(DeliveryId, RunId, AttemptId, OperationId, Guid.ParseExact(Cause, "N"), stage));
        }
        catch (Exception)
        {
            // Diagnostics confer neither authority nor permission to retry.
        }
    }
}

/// <summary>Returns an independently recorded owner result for comparison with the original authorization.</summary>
/// <typeparam name="T">Installed result type.</typeparam>
/// <param name="OperationId">Original scoped operation.</param>
/// <param name="Key">Original owner key.</param>
/// <param name="InputDigest">Argument committed with the effect.</param>
/// <param name="Owner">Authoritative effect owner.</param>
/// <param name="Producer">Authenticated reply source.</param>
/// <param name="CorrelationId">Original correlation.</param>
/// <param name="Result">Typed terminal evidence.</param>
public sealed record LocalEntryReceipt<T>(string OperationId, string Key, string InputDigest, CapabilityRef Owner,
    CapabilityRef Producer, string CorrelationId, OperationResult<T> Result);

/// <summary>Owns a fresh DI lifetime for one self-committing call or one read-only receipt query.</summary>
/// <typeparam name="TInput">Installed argument type.</typeparam>
/// <typeparam name="TResult">Installed result type.</typeparam>
public interface ILocalEntryScope<TInput, TResult> : IAsyncDisposable
{
    /// <summary>Identifies the independently installed implementation and its delivery terms.</summary>
    CapabilityRef Binding
    {
        get;
    }

    /// <summary>Commits the effect and keyed receipt together without enlisting in the caller or retrying.</summary>
    /// <param name="context">Trusted key and original authorization.</param>
    /// <param name="input">Detached typed argument.</param>
    /// <param name="cancellationToken">Cooperative invocation deadline.</param>
    /// <returns>The authoritative receipt, or null when unresolved.</returns>
    Task<LocalEntryReceipt<TResult>?> InvokeAsync(LocalEntryInvocation context, TInput input,
        CancellationToken cancellationToken);

    /// <summary>Reads prior evidence without performing or initiating a mutation.</summary>
    /// <param name="context">Same owner key and authorization in a fresh lifetime.</param>
    /// <param name="cancellationToken">Cooperative query deadline.</param>
    /// <returns>The original receipt, or null for missing or pending evidence.</returns>
    Task<LocalEntryReceipt<TResult>?> LookupAsync(LocalEntryInvocation context, CancellationToken cancellationToken);
}

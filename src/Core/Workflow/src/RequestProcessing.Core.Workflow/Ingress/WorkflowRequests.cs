using RequestProcessing.Core.Workflow.Data;

namespace RequestProcessing.Core.Workflow.Ingress;

/// <summary>Submits business input under the host's authenticated identity and installed Start schema.</summary>
/// <typeparam name="TStart">Application input type.</typeparam>
/// <param name="Subject">Stable business subject within the caller's namespace.</param>
/// <param name="Purpose">Business purpose for this subject.</param>
/// <param name="Key">Original producer key to reuse after an uncertain submission.</param>
/// <param name="Input">Business value captured at submission.</param>
/// <param name="Correlation">Optional diagnostic correlation subject to host approval.</param>
public sealed record WorkflowStart<TStart>(string Subject, string Purpose, string Key, TStart Input, string? Correlation = null)
{
    /// <summary>Excludes business fields and opaque keys from incidental formatting.</summary>
    /// <returns>The request kind only.</returns>
    public override string ToString() => nameof(WorkflowStart<TStart>);
}

/// <summary>Submits a terminal result for a previously registered protected reference.</summary>
/// <typeparam name="TResult">Application result type.</typeparam>
/// <param name="Reference">Opaque reference resolved by the host's reply authority.</param>
/// <param name="MessageId">Stable producer delivery identifier.</param>
/// <param name="Result">Canonical named result checked against the original result reader.</param>
/// <param name="Correlation">Optional correlation approved by the host and matching the protected wait.</param>
public sealed record WorkflowSignal<TResult>(string Reference, string MessageId, OperationResult<TResult> Result,
    string? Correlation = null)
{
    /// <summary>Excludes reference, result and delivery metadata from incidental formatting.</summary>
    /// <returns>The request kind only.</returns>
    public override string ToString() => nameof(WorkflowSignal<TResult>);
}

/// <summary>Reports the original authorized admission independently of subsequent execution progress.</summary>
/// <param name="RunId">Public workflow run identifier.</param>
/// <param name="AcceptedUtc">Original admission time.</param>
/// <param name="Purpose">Admitted business purpose.</param>
public sealed record WorkflowInspection(Guid RunId, DateTimeOffset AcceptedUtc, string Purpose);

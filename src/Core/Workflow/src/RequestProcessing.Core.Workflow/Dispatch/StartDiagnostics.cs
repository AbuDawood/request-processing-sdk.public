namespace RequestProcessing.Core.Workflow.Dispatch;

/// <summary>Describes a worker action using only opaque identities and controlled diagnostic codes.</summary>
/// <param name="DeliveryId">Fresh identifier for the current dispatch attempt.</param>
/// <param name="RunId">Public workflow run identifier.</param>
/// <param name="Cause">Original start occurrence causing this delivery.</param>
/// <param name="Stage">Worker phase being observed.</param>
/// <param name="Code">Allowlisted status independent of exception or application text.</param>
public sealed record StartObservation(Guid DeliveryId, Guid RunId, Guid Cause, string Stage, string Code);

/// <summary>Owns one explicit diagnostic scope across asynchronous worker boundaries.</summary>
/// <param name="runId">Checked public run identifier.</param>
/// <param name="cause">Original start occurrence.</param>
/// <param name="observe">Optional worker log sink.</param>
internal sealed class StartDiagnostics(Guid runId, Guid cause, Action<StartObservation>? observe)
{
    /// <summary>Identifies this delivery independently of the durable correlation and start occurrence.</summary>
    internal Guid DeliveryId { get; } = Guid.NewGuid();

    /// <summary>Records one safe observation without allowing a sink failure to affect dispatch.</summary>
    /// <param name="stage">Known worker phase.</param>
    /// <param name="code">Known outcome at this phase.</param>
    internal void Emit(string stage, string code)
    {
        try
        {
            observe?.Invoke(new(DeliveryId, runId, cause, stage, code));
        }
        catch (Exception)
        {
            // Logs are independent of durable authorization and confirmation.
        }
    }
}

namespace RequestProcessing.Core.Workflow.Signals;

/// <summary>Identifies an ordered delivery observation without exposing business or provider data.</summary>
/// <param name="DeliveryId">Unique attempt identity.</param>
/// <param name="RunId">Opaque public run.</param>
/// <param name="Ordinal">Original per-run input order.</param>
/// <param name="Stage">Controlled worker phase.</param>
/// <param name="Code">Controlled outcome code.</param>
public sealed record SignalObservation(Guid DeliveryId, Guid RunId, long Ordinal, string Stage, string Code);

/// <summary>Captures a fresh delivery scope and isolates its optional diagnostic sink.</summary>
/// <param name="request">One verified reserved signal.</param>
/// <param name="observe">Optional structured log observer.</param>
internal sealed class SignalDiagnostics(SignalRequest request, Action<SignalObservation>? observe)
{
    /// <summary>Emits only worker-defined labels and opaque identifiers.</summary>
    /// <param name="stage">Known delivery phase.</param>
    /// <param name="code">Allowlisted status for this phase.</param>
    internal void Emit(string stage, string code) =>
        Report(observe, new(request.DeliveryId, request.RunId, request.Ordinal, stage, code));

    /// <summary>Isolates the observer for both pre-claim and delivery evidence.</summary>
    /// <param name="observer">Optional observer supplied by the host.</param>
    /// <param name="item">Redacted run and phase information.</param>
    internal static void Report(Action<SignalObservation>? observer, SignalObservation item)
    {
        try
        {
            observer?.Invoke(item);
        }
        catch (Exception)
        {
            // Diagnostic failure cannot affect the reserved fact or its durable disposition.
        }
    }
}

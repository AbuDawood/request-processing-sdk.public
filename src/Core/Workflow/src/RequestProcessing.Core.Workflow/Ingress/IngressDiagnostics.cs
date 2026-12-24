using System.Text.Json;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Telemetry;

namespace RequestProcessing.Core.Workflow.Ingress;

/// <summary>Contains only SDK-created diagnostics suitable for structured or rendered logging.</summary>
/// <param name="Interaction">Known interaction kind.</param>
/// <param name="Stage">Entry or exit of this local call.</param>
/// <param name="Code">Allowlisted outcome.</param>
/// <param name="ObservationId">Random per-call link independent of business correlation.</param>
public sealed record IngressObservation(string Interaction, string Stage, string Code, Guid ObservationId);

/// <summary>Isolates diagnostic failures and removes untrusted exception details at the external boundary.</summary>
internal static class IngressDiagnostics
{
    /// <summary>Observes exactly one call without sharing caller state.</summary>
    /// <typeparam name="T">Authorized result type.</typeparam>
    /// <param name="interaction">SDK-defined operation name.</param>
    /// <param name="observe">Optional best-effort sink.</param>
    /// <param name="execute">Interaction to run once.</param>
    /// <param name="token">Cancellation for this call only.</param>
    /// <returns>The authorized result, with sanitized failure codes on refusal.</returns>
    internal static async Task<T> RunAsync<T>(string interaction, Action<IngressObservation>? observe,
        Func<Task<T>> execute, CancellationToken token)
    {
        var id = Guid.NewGuid();
        using var telemetry = WorkflowTelemetry.Begin("ingress", delivery: id);
        void Emit(string stage, string code)
        {
            if (stage == "exit")
            {
                telemetry?.Record(code);
            }
            try
            {
                observe?.Invoke(new(interaction, stage, code, id));
            }
            catch (Exception)
            {
                // An observer failure must never retry or alter a business action.
            }
        }

        Emit("entry", "pending");
        try
        {
            token.ThrowIfCancellationRequested();
            var result = await execute();
            token.ThrowIfCancellationRequested();
            Emit("exit", "completed");
            return result;
        }
        catch (Exception error)
        {
            if (token.IsCancellationRequested)
            {
                Emit("exit", "cancelled");
                throw new OperationCanceledException(token);
            }
            var code = error switch
            {
                ReleaseFailure
                {
                    Code: "admission-forbidden" or "invalid-ingress" or "command-conflict" or
                    "commit-uncertain" or "reconciliation-required" or "admission-contended"
                } failure => failure.Code,
                JsonException or ArgumentException or WorkflowDataException or FormatException => "invalid-ingress",
                _ => "ingress-unavailable"
            };
            Emit("exit", code);
            throw new ReleaseFailure(code);
        }
    }
}

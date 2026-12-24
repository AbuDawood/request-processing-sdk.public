using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>Passes only the identifiers and outcome of a verified answer through the private event store.</summary>
/// <param name="VisitId">Native pointer receiving this result.</param>
/// <param name="OperationId">Authorized logical request.</param>
/// <param name="Digest">Canonical answer digest for checkpoint correlation.</param>
/// <param name="Outcome">Name used by native edge matching.</param>
internal sealed record EntryWake(string VisitId, string OperationId, string Digest, string Outcome);

/// <summary>Arms a private subscription and returns only a correlated, staged answer to the native graph.</summary>
internal sealed class EntryOperationStep : StepBody
{
    /// <summary>Separates native result delivery from ordinary editor signals.</summary>
    internal const string EventName = "editor.entry-result";

    /// <summary>Accepts only the stored result selected for this durable visit by the exclusive native worker.</summary>
    /// <param name="permitted">Verifies the current pointer and exact reserved frame before returning an outcome.</param>
    internal sealed class Durable(Func<IStepExecutionContext, bool> permitted) : StepBody
    {
        /// <summary>Validates the one-entry frame retained on the completed source pointer.</summary>
        /// <param name="data">Stored operation, public visit, terminal fact digest and outcome.</param>
        /// <returns>The authored outcome, or null for an invalid frame or simulated reply.</returns>
        internal static string? Decode(string data) => data.Split('/') switch
        {
            ["entry-1", "1", var operation, var visit, var digest, var outcome]
                when Hex(operation) && Hex(visit) && Hex(digest) => outcome,
            _ => null
        };

        private static bool Hex(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigitLower);

        /// <summary>Arms the entry subscription or validates its reserved result without invoking the owner.</summary>
        /// <param name="context">Private execution context for the actual native visit.</param>
        /// <returns>A wait or the one approved outcome for native edge selection.</returns>
        public override ExecutionResult Run(IStepExecutionContext context)
        {
            var pointer = context.ExecutionPointer;
            var key = SignalStep.Key(context.Workflow.Id, pointer.Id);
            if (!pointer.EventPublished)
            {
                return ExecutionResult.WaitForEvent(EventName, key, DateTime.UnixEpoch);
            }
            if (pointer.EventName != EventName || pointer.EventKey != key || pointer.EventData is not string frame ||
                Decode(frame) is not { } outcome || !SignalStep.Accepts(context.Step, outcome) || !permitted(context))
            {
                throw new InvalidOperationException("Unverified durable entry result.");
            }
            return ExecutionResult.Outcome(outcome);
        }
    }

    /// <summary>Waits for the host's verified answer or hands its name to Workflow Core.</summary>
    /// <param name="context">Engine-owned definition, instance and occurrence.</param>
    /// <returns>The exact private subscription or the service outcome for native routing.</returns>
    public override ExecutionResult Run(IStepExecutionContext context)
    {
        var pointer = context.ExecutionPointer;
        var key = SignalStep.Key(context.Workflow.Id, pointer.Id);
        if (!pointer.EventPublished)
        {
            return ExecutionResult.WaitForEvent(EventName, key, DateTime.UnixEpoch);
        }

        if (pointer.EventName != EventName || pointer.EventKey != key
            || pointer.EventData is not EntryWake reply || reply.VisitId != pointer.Id
            || !SignalStep.Accepts(context.Step, reply.Outcome))
        {
            throw new InvalidOperationException("Uncorrelated entry result.");
        }

        return ExecutionResult.Outcome(reply.Outcome);
    }
}

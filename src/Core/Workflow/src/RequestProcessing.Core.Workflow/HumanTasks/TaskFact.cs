using RequestProcessing.Core.Workflow.Capabilities;

namespace RequestProcessing.Core.Workflow.HumanTasks;

/// <summary>Distinguishes evidence that can supersede an open task.</summary>
public enum FactKind
{
    /// <summary>Re-enter routing with a higher assignment floor.</summary>
    Reassignment,
    /// <summary>Close the task on confirmed owner cancellation.</summary>
    Cancellation,
    /// <summary>Leave or enter the task on an authorized external fact.</summary>
    External
}

/// <summary>Describes one preinstalled incoming message for an exact public visit.</summary>
/// <param name="Id">Stable message identity for this sender.</param>
/// <param name="Name">Authored edge name.</param>
/// <param name="Producer">Fixture authority.</param>
/// <param name="Visit">One-based occurrence ordinal.</param>
/// <param name="Activation">Expected task ordinal or zero outside a task.</param>
/// <param name="Revision">Assignment or owner revision carried by the sender.</param>
/// <param name="Subject">Opaque target subject.</param>
public sealed record TaskFact(string Id, string Name, CapabilityRef Producer, int Visit, int Activation, long Revision, string Subject);

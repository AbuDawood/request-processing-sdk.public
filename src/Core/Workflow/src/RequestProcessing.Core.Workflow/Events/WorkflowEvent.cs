namespace RequestProcessing.Core.Workflow.Events;

/// <summary>Describes a supported committed fact using only opaque public identifiers.</summary>
/// <param name="RunId">Public run identifier.</param>
/// <param name="Release">Original release name and version separated by an at sign.</param>
public abstract record WorkflowFact(string RunId, string Release)
{
    /// <summary>Gets the public event type, including its major version.</summary>
    public string Type => WorkflowEventCodec.TypeName(GetType());

    /// <summary>Identifies the revision stream independently of the delivery route.</summary>
    public string Subject => this switch
    {
        TaskAssignmentChangedV1 task => $"runs/{RunId}/tasks/{task.TaskId}",
        TaskClosedV1 task => $"runs/{RunId}/tasks/{task.TaskId}",
        _ => $"runs/{RunId}"
    };

    /// <summary>Orders supported milestones within a subject, independently of queue order and event time.</summary>
    public long Revision => this switch
    {
        RunAdmittedV1 => 1,
        RunStartedV1 => 2,
        RunCompletedV1 => 3,
        TaskAssignmentChangedV1 task => task.TaskRevision,
        TaskClosedV1 task => task.TaskRevision,
        _ => throw new InvalidOperationException("Unknown workflow fact.")
    };
}

/// <summary>Confirms that the catalog accepted a new run.</summary>
/// <param name="RunId">Original public run.</param>
/// <param name="Release">Pinned release and version.</param>
public sealed record RunAdmittedV1(string RunId, string Release) : WorkflowFact(RunId, Release);

/// <summary>Confirms the first committed execution visit.</summary>
/// <param name="RunId">Original public run.</param>
/// <param name="Release">Pinned release and version.</param>
public sealed record RunStartedV1(string RunId, string Release) : WorkflowFact(RunId, Release);

/// <summary>Confirms a terminal checkpoint without disclosing its business outcome.</summary>
/// <param name="RunId">Original public run.</param>
/// <param name="Release">Pinned release and version.</param>
public sealed record RunCompletedV1(string RunId, string Release) : WorkflowFact(RunId, Release);

/// <summary>Describes a confirmed assignment within an existing task activation.</summary>
/// <param name="RunId">Original public run.</param>
/// <param name="Release">Pinned release and version.</param>
/// <param name="TaskId">Opaque task activation.</param>
/// <param name="TaskRevision">Sequence within the activation.</param>
/// <param name="AssignmentRef">Opaque assignment reference.</param>
/// <param name="AssignmentRevision">Confirmed revision from the assignment owner.</param>
public sealed record TaskAssignmentChangedV1(string RunId, string Release, string TaskId,
    long TaskRevision, string AssignmentRef, long AssignmentRevision) : WorkflowFact(RunId, Release);

/// <summary>Closes a task activation without exposing decision details.</summary>
/// <param name="RunId">Original public run.</param>
/// <param name="Release">Pinned release and version.</param>
/// <param name="TaskId">Opaque task activation.</param>
/// <param name="TaskRevision">Closing sequence within the activation.</param>
public sealed record TaskClosedV1(string RunId, string Release, string TaskId,
    long TaskRevision) : WorkflowFact(RunId, Release);

/// <summary>Captures the original event identity and provenance, independent of individual deliveries.</summary>
/// <param name="Id">Stable event identity within the producer.</param>
/// <param name="Source">Installed producer URI.</param>
/// <param name="Scope">Public isolation key bound to the authorized catalog, tenant and placement.</param>
/// <param name="TimeUtc">Original UTC occurrence.</param>
/// <param name="CorrelationId">Public correlation shared across related actions.</param>
/// <param name="CausationId">Immediate verified cause.</param>
/// <param name="Data">Supported milestone or task fact.</param>
public sealed record WorkflowEvent(string Id, string Source, string Scope, DateTimeOffset TimeUtc,
    string CorrelationId, string CausationId, WorkflowFact Data)
{
    /// <summary>Gets the exact versioned event type.</summary>
    public string Type => Data.Type;

    /// <summary>Identifies the run or activation described by the event.</summary>
    public string Subject => Data.Subject;

    /// <summary>Gets the original revision within the subject.</summary>
    public long Revision => Data.Revision;
}

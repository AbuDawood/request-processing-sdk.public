using System.Globalization;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Events;

/// <summary>Reads and writes the SDK's bounded CloudEvents 1.0 structured JSON profile.</summary>
public static class WorkflowEventCodec
{
    /// <summary>Identifies the structured representation, independently of the transport serializer.</summary>
    public const string MediaType = "application/cloudevents+json";

    private static readonly Dictionary<Type, string> Names = new()
    {
        [typeof(RunAdmittedV1)] = "workflow.run-admitted.v1",
        [typeof(RunStartedV1)] = "workflow.run-started.v1",
        [typeof(RunCompletedV1)] = "workflow.run-completed.v1",
        [typeof(TaskAssignmentChangedV1)] = "workflow.task-assignment-changed.v1",
        [typeof(TaskClosedV1)] = "workflow.task-closed.v1"
    };

    /// <summary>Resolves a supported public contract without trusting a body-supplied CLR type name.</summary>
    /// <param name="type">Installed fact type.</param>
    /// <returns>Its wire type and major version.</returns>
    internal static string TypeName(Type type) => Names.TryGetValue(type, out var name) ? name : throw Invalid();

    /// <summary>Checks whether the specified major version is installed.</summary>
    /// <param name="type">Exact event type.</param>
    /// <returns>Whether an approved decoder exists.</returns>
    internal static bool Supported(string type) => Names.ContainsValue(type);

    /// <summary>Encodes only permitted fields, with a stable representation for duplicate checks.</summary>
    /// <param name="message">Original committed fact and public metadata.</param>
    /// <returns>Detached UTF-8 bytes.</returns>
    public static byte[] Encode(WorkflowEvent message)
    {
        Validate(message);
        var item = message.Data;
        var runId = item.RunId;
        var release = item.Release;
        object data = item switch
        {
            TaskAssignmentChangedV1 task => new
            {
                runId,
                release,
                taskId = task.TaskId,
                taskRevision = task.TaskRevision,
                assignmentRef = task.AssignmentRef,
                assignmentRevision = task.AssignmentRevision
            },
            TaskClosedV1 task => new { runId, release, taskId = task.TaskId, taskRevision = task.TaskRevision },
            _ => new { runId, release }
        };
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            specversion = "1.0",
            id = message.Id,
            source = message.Source,
            type = message.Type,
            subject = message.Subject,
            time = message.TimeUtc.UtcDateTime,
            datacontenttype = "application/json",
            scope = message.Scope,
            correlationid = message.CorrelationId,
            causationid = message.CausationId,
            data
        });
    }

    /// <summary>Rejects ambiguous or unsupported bodies before dispatch to a registered handler.</summary>
    /// <param name="bytes">Structured event bytes from a trusted transport adapter.</param>
    /// <returns>The decoded event. Current subscription and authority checks remain required.</returns>
    public static WorkflowEvent Decode(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is 0 or > 65_536)
        {
            throw Invalid();
        }
        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray(),
                new JsonDocumentOptions { MaxDepth = 2, AllowDuplicateProperties = false });
            var root = document.RootElement;
            string Read(string name) => root.GetProperty(name).GetString() ?? throw Invalid();
            if (root.EnumerateObject().Count() != 11 || Read("specversion") != "1.0" ||
                Read("datacontenttype") != "application/json" || !Read("time").EndsWith('Z') ||
                !root.GetProperty("time").TryGetDateTimeOffset(out var time))
            {
                throw Invalid();
            }

            var body = root.GetProperty("data");
            string Field(string name) => body.GetProperty(name).GetString() ?? throw Invalid();
            long Number(string name) => body.GetProperty(name).GetInt64();
            string id = Field("runId"), release = Field("release");
            WorkflowFact fact = (Read("type"), body.EnumerateObject().Count()) switch
            {
                ("workflow.run-admitted.v1", 2) => new RunAdmittedV1(id, release),
                ("workflow.run-started.v1", 2) => new RunStartedV1(id, release),
                ("workflow.run-completed.v1", 2) => new RunCompletedV1(id, release),
                ("workflow.task-assignment-changed.v1", 6) => new TaskAssignmentChangedV1(id, release,
                    Field("taskId"), Number("taskRevision"), Field("assignmentRef"), Number("assignmentRevision")),
                ("workflow.task-closed.v1", 4) => new TaskClosedV1(id, release, Field("taskId"), Number("taskRevision")),
                _ => throw Invalid()
            };
            var message = new WorkflowEvent(Read("id"), Read("source"), Read("scope"), time,
                Read("correlationid"), Read("causationid"), fact);
            Validate(message);
            return message.Subject == Read("subject") ? message : throw Invalid();
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or
            InvalidOperationException or FormatException or ArgumentException)
        {
            throw Invalid();
        }
    }

    /// <summary>Applies the closed public schema to events received or constructed in process.</summary>
    /// <param name="message">Fact that must remain safe across delivery paths.</param>
    internal static void Validate(WorkflowEvent message)
    {
        if (message?.Data is not { } data || !Token(message.Id) || !Producer(message.Source) ||
            !Token(message.Scope) || !Token(message.CorrelationId) || !Token(message.CausationId) ||
            message.TimeUtc == default || message.TimeUtc.Offset != TimeSpan.Zero ||
            !Token(data.RunId, 120) || !Release(data.Release) || !Names.ContainsKey(data.GetType()) ||
            data.Revision <= 0 || data.Subject.Length > 256)
        {
            throw Invalid();
        }
        if (data is TaskAssignmentChangedV1 task &&
                (!Token(task.TaskId, 120) || !Token(task.AssignmentRef) || task.AssignmentRevision <= 0) ||
            data is TaskClosedV1 closed && !Token(closed.TaskId, 120))
        {
            throw Invalid();
        }
    }

    private static bool Release(string value)
    {
        var fields = value?.Split('@');
        return fields is [var name, var version] && Token(name, 80) && char.IsAsciiLetter(name[0]) &&
            !name.Contains(':') && version.Length > 0 && version[0] != '0' &&
            int.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var revision) && revision > 0;
    }

    /// <summary>Accepts an opaque producer URN and excludes endpoints, user information and query strings.</summary>
    /// <param name="value">Installed source identity.</param>
    /// <returns>Whether the source fits the supported URN form.</returns>
    internal static bool Producer(string value) => Token(value, 256) &&
        value.StartsWith("urn:", StringComparison.Ordinal) &&
        value.Split(':') is [_, var space, _, ..] && space.Length is >= 2 and <= 32 &&
        space.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') && !space.StartsWith('-') && !space.EndsWith('-') &&
        !value.EndsWith(':') && !value.Contains("::", StringComparison.Ordinal);

    /// <summary>Checks an opaque identifier using the same bounded alphabet as the message envelopes.</summary>
    /// <param name="value">Public identifier.</param>
    /// <param name="limit">Maximum permitted length.</param>
    /// <returns>Whether the identifier can be transported.</returns>
    internal static bool Token(string value, int limit = 128) =>
        !string.IsNullOrEmpty(value) && value.Length <= limit && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':' or '@');

    private static ReleaseFailure Invalid() => new("invalid-workflow-event");
}

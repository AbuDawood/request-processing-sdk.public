using System.Text;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Events;
using RequestProcessing.Core.Workflow.Releases;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Events;

/// <summary>Checks structured publication, typed bindings and the two independent delivery studies.</summary>
public sealed class WorkflowEventTests
{
    private static readonly WorkflowEventSource Origin = new("urn:example:portal:workflow", "portal",
        new("Lab", "Router"), "West", new("Reports", 1));

    private static WorkflowEvent Sample(WorkflowFact fact) =>
        new("E-101", Origin.Source, Origin.Scope, DateTimeOffset.UnixEpoch, "C-17", "D-17", fact);

    private static WorkflowSubscription Subscription(params string[] types) =>
        new("example.inbox.v1", Origin, "inbox", 1, 3, types);

    private static JsonElement Study()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "event-delivery.study.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        return document.RootElement.Clone();
    }

    /// <summary>Round trips every automatic milestone without exposing private routing or owner data.</summary>
    [Fact]
    public void RunFactsUseOnePublicSubjectAndIndependentRevisions()
    {
        WorkflowFact[] facts =
        [
            new RunAdmittedV1("R-17", "presence@2"),
            new RunStartedV1("R-17", "presence@2"),
            new RunCompletedV1("R-17", "presence@2")
        ];
        Assert.Equal("application/cloudevents+json", WorkflowEventCodec.MediaType);
        for (var i = 0; i < facts.Length; i++)
        {
            var item = Sample(facts[i]) with
            {
                Id = $"E-{i}"
            };
            var bytes = WorkflowEventCodec.Encode(item);
            Assert.Equal(item, WorkflowEventCodec.Decode(bytes));
            Assert.Equal(i + 1, item.Revision);
            Assert.Equal("runs/R-17", item.Subject);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            Assert.Equal("1.0", root.GetProperty("specversion").GetString());
            Assert.Equal("application/json", root.GetProperty("datacontenttype").GetString());
            Assert.Equal(["runId", "release"], root.GetProperty("data").EnumerateObject().Select(p => p.Name));
            Assert.Equal(11, root.EnumerateObject().Count());
            Assert.DoesNotContain("West", Encoding.UTF8.GetString(bytes));
        }
    }

    /// <summary>Rejects ambiguous input before any handler invocation and never echoes the supplied body.</summary>
    [Fact]
    public void RefusesUnapprovedOrInconsistentWireData()
    {
        var original = Encoding.UTF8.GetString(WorkflowEventCodec.Encode(Sample(new TaskClosedV1("R-17", "presence@2", "T1", 2))));
        foreach (var altered in new[]
        {
            original.Replace("\"id\":", "\"id\":\"other\",\"id\":"),
            original.Replace("\"runId\":", "\"runId\":\"other\",\"runId\":"),
            original.Replace("\"data\":", "\"secret\":\"do-not-echo\",\"data\":"),
            original.Replace("\"taskId\":", "\"privateReply\":true,\"taskId\":"),
            original.Replace("1.0", "2.0"),
            original.Replace("closed.v1", "closed.v2"),
            original.Replace("tasks/T1", "tasks/T2"),
            original.Replace("application/json", "text/plain"),
            original.Replace("1970-01-01T00:00:00Z", "1970-01-01T00:00:00"),
            original.Replace("urn:example:portal:workflow", "https://secret@invalid"),
            original.Replace("presence@2", "presence@0"),
            original.Replace("E-101", "two words"),
            original.Replace("\"taskRevision\":2", "\"taskRevision\":0"),
            original.Replace("\"taskRevision\":2", "\"taskRevision\":\"2\""),
            original.Replace("\"source\":", "\"Source\":"),
            original + "{}",
            "null",
            new string(' ', 65537)
        })
        {
            Assert.NotEqual(original, altered);
            var error = Assert.Throws<ReleaseFailure>(() => WorkflowEventCodec.Decode(Encoding.UTF8.GetBytes(altered)));
            Assert.Equal("invalid-workflow-event", error.Message);
        }

        var sample = Sample(new RunAdmittedV1("R-17", "presence@2"));
        Assert.Throws<ReleaseFailure>(() => WorkflowEventCodec.Encode(sample with { Id = new string('a', 129) }));
        Assert.Throws<ReleaseFailure>(() => WorkflowEventCodec.Encode(sample with { TimeUtc = sample.TimeUtc.ToOffset(TimeSpan.FromHours(1)) }));
        Assert.Throws<ReleaseFailure>(() => WorkflowEventCodec.Encode(sample with { CorrelationId = "raw\nerror" }));
    }

    /// <summary>Verifies independent consumer order, event identity, closure and the named host binding.</summary>
    [Fact]
    public void OriginalStudyKeepsBothProjectionsClosed()
    {
        var study = Study();
        var events = study.GetProperty("events").EnumerateArray().Select(item =>
            WorkflowEventCodec.Decode(Encoding.UTF8.GetBytes(item.GetRawText()))).ToDictionary(item => item.Id);
        var handlers = study.GetProperty("subscriptions").EnumerateArray().Select((config, n) =>
            new WorkflowHandlers(new(config.GetProperty("id").GetString()!, Origin, $"queue{n}", 1, 3,
                config.GetProperty("types").EnumerateArray().Select(t => t.GetString()!)),
                WorkflowHandler.For<TaskClosedV1>((_, _) => new("closed")),
                WorkflowHandler.For<TaskAssignmentChangedV1>((_, task) => new(task.AssignmentRef)))).ToArray();
        foreach (var config in study.GetProperty("subscriptions").EnumerateArray())
        {
            var binding = WorkflowHandlers.Select(config.GetProperty("id").GetString()!, handlers);
            var receipts = new Dictionary<string, byte[]>();
            WorkflowProjection? current = null;
            long revision = 0;
            foreach (var eventId in config.GetProperty("deliveryOrder").EnumerateArray())
            {
                var item = events[eventId.GetString()!];
                var body = WorkflowEventCodec.Encode(item);
                if (!receipts.TryAdd(item.Id, body))
                {
                    Assert.Equal(receipts[item.Id], body);
                }
                else if (item.Revision > revision)
                {
                    current = binding.Project(item);
                    revision = item.Revision;
                }
            }
            var expected = config.GetProperty("expected");
            Assert.Equal(expected.GetProperty("processedIdentities").GetInt32(), receipts.Count);
            Assert.Equal(expected.GetProperty("latestRevision").GetInt64(), revision);
            Assert.Equal("closed", current?.State);
            Assert.False(expected.GetProperty("visible").GetBoolean());
        }
    }

    /// <summary>Checks immutable installation, collisions, missing handlers, unauthorized content and route changes.</summary>
    [Fact]
    public void BindingsRequireExactTypesAndHostOwnedNames()
    {
        var item = Sample(new RunStartedV1("R-17", "demo@1"));
        string[] names = [item.Type];
        var first = Subscription(names);
        names[0] = "other";
        Assert.Equal(item.Type, Assert.Single(first.Types));
        Assert.Equal(first.Digest, Subscription(item.Type).Digest);
        WorkflowSubscription Other(WorkflowEventSource origin, string route, long generation) =>
            new("another", origin, route, generation, 3, first.Types);
        var second = Other(Origin, "INBOX", 2);
        Assert.NotEqual(first.Digest, second.Digest);
        Assert.NotEqual(second.Digest, Other(Origin with
        {
            Tenant = "East"
        }, "INBOX", 2).Digest);
        Assert.NotEqual(second.Digest, Other(Origin, "INBOX", 3).Digest);
        Assert.Throws<ReleaseFailure>(() => Subscription(item.Type, item.Type));
        Assert.Throws<ReleaseFailure>(() => Subscription("workflow.run-started.v2"));
        Assert.Throws<ReleaseFailure>(() => Other(Origin, "caller/route", 1));
        Assert.Throws<ReleaseFailure>(() => Other(Origin, "inbox", 0));
        Assert.Throws<ReleaseFailure>(() => new WorkflowHandlers(first));
        var calls = 0;
        var typed = WorkflowHandler.For<RunStartedV1>((_, _) =>
        {
            calls++;
            return new("running");
        });
        var host = new WorkflowHandlers(first, typed);
        Assert.Throws<ReleaseFailure>(() => WorkflowHandlers.Select("another", host, new(second, typed)));
        Assert.Throws<ReleaseFailure>(() => WorkflowHandlers.Select("missing", host));
        Assert.Throws<ReleaseFailure>(() => host.Project(item with { Source = "urn:example:foreign" }));
        Assert.Throws<ReleaseFailure>(() => host.Project(item with { Scope = "foreign" }));
        Assert.Throws<ReleaseFailure>(() => host.Project(item with { Data = new RunCompletedV1("R-17", "demo@1") }));
        Assert.Equal(0, calls);
        Assert.Equal("running", host.Project(item).State);
        Assert.Equal(1, calls);
        var unsafeCode = new WorkflowHandlers(first, WorkflowHandler.For<RunStartedV1>((_, _) => new("private detail")));
        Assert.Throws<ReleaseFailure>(() => unsafeCode.Project(item));
    }

    /// <summary>Models the scripted host's required intent independently of workflow completion and replay.</summary>
    [Fact]
    public void LateAndDuplicateOwnerEvidenceCannotRepeatTheRequiredNotice()
    {
        var notice = Study().GetProperty("notice");
        var inputs = notice.GetProperty("inputs").EnumerateArray().ToArray();
        var completion = Sample(new RunCompletedV1("R-17", "attendance.presence@2"));
        var reporting = new WorkflowHandlers(Subscription(completion.Type),
            WorkflowHandler.For<RunCompletedV1>((_, _) => new("completed")));
        foreach (var reply in Enumerable.Range(0, 4))
        {
            foreach (var milestone in Enumerable.Range(0, 4).Where(i => i != reply))
            {
                var receipts = new Dictionary<(string?, string?, string?, int), (string? Id, string? Result)>();
                var intents = new List<(string? Purpose, string? Recipient, string? Id)>();
                var conflicts = 0;
                void Record(JsonElement evidence, string? outcome)
                {
                    var key = (notice.GetProperty("scope").GetString(), notice.GetProperty("owner").GetString(),
                        notice.GetProperty("subject").GetString(), evidence.GetProperty("ownerRevision").GetInt32());
                    var result = (evidence.GetProperty("decisionId").GetString(), outcome);
                    if (receipts.TryAdd(key, result))
                    {
                        intents.Add((notice.GetProperty("purpose").GetString(),
                            notice.GetProperty("recipientRef").GetString(), result.Item1));
                    }
                    else if (receipts[key] != result)
                    {
                        conflicts++;
                    }
                }

                for (int i = 0, eventIndex = 0; i < 4; i++)
                {
                    var input = inputs[i == reply ? 1 : i == milestone ? 2 : eventIndex++ == 0 ? 0 : 3];
                    if (input.GetProperty("evidence").GetString() == completion.Type)
                    {
                        Assert.Equal("completed", reporting.Project(completion).State);
                        continue;
                    }
                    Record(input, input.GetProperty("result").GetString());
                }
                Record(inputs[0], "approved");
                Assert.Equal(1, conflicts);
                Assert.Equal("rejected", Assert.Single(receipts).Value.Result);
                Assert.Equal("D-17", Assert.Single(intents).Id);
                Assert.Equal("completed", reporting.Project(WorkflowEventCodec.Decode(WorkflowEventCodec.Encode(completion))).State);
                Assert.Equal(notice.GetProperty("expected").GetProperty("outgoingNoticeIntents").GetInt32(), intents.Count);
            }
        }
    }
}

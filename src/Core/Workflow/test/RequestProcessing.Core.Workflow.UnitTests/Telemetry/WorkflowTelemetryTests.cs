using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Telemetry;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Telemetry;

/// <summary>Checks independent diagnostic lifetimes, bounded fields and optional observers.</summary>
public sealed class WorkflowTelemetryTests
{
    /// <summary>Runs two conflicting ambient callers and checks only the approved trace context crosses threads.</summary>
    /// <returns>Completion after both asynchronous traces restore their independent parents.</returns>
    [Fact]
    public async Task ParallelDeliveriesPreserveTheirOwnContext()
    {
        var completed = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == WorkflowTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = completed.Enqueue
        };
        ActivitySource.AddActivityListener(listener);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int arrived = 0;
        async Task Probe(Guid run, string privateValue)
        {
            using var parent = new Activity("parent").SetIdFormat(ActivityIdFormat.W3C).Start();
            parent.AddBaggage("sensitive", privateValue);
            var logs = new List<WorkflowLog>();
            using (new WorkflowTelemetry(logs.Add).Activate())
            {
                using var delivery = WorkflowTelemetry.Begin("invoke", run, privateValue, privateValue);
                var trace = Activity.Current;
                Assert.NotNull(trace);
                Assert.Equal(parent.TraceId, trace.TraceId);
                Assert.Equal(parent.SpanId, trace.ParentSpanId);
                if (Interlocked.Increment(ref arrived) == 2)
                {
                    gate.SetResult();
                }
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await Task.Yield();
                Assert.Same(trace, Activity.Current);
                delivery!.Record("handler");
                delivery.Record("receipt");
            }
            Assert.Same(parent, Activity.Current);
            Assert.Null(WorkflowTelemetry.Begin("invoke", run));
            Assert.Equal(new[] { "pending", "handler", "receipt" }, logs.Select(x => x.Code));
            Assert.All(logs, log =>
            {
                Assert.Equal(run, log.Fields["RunId"]);
                Assert.True(log.Elapsed >= TimeSpan.Zero);
                Assert.Equal(logs[0].Fields["DeliveryId"], log.Fields["DeliveryId"]);
            });
            Assert.DoesNotContain(privateValue, JsonSerializer.Serialize(logs));
        }

        await Task.WhenAll(Probe(first, "tenant-one-secret"), Probe(second, "tenant-two-secret"));
        var own = completed.Where(x => x.GetTagItem("workflow.RunId") is string id &&
            (id == first.ToString() || id == second.ToString())).ToArray();
        Assert.Equal(2, own.Length);
        Assert.Distinct(own.Select(x => x.TraceId));
        Assert.Distinct(own.Select(x => x.GetTagItem("workflow.DeliveryId")));
        Assert.Distinct(own.Select(x => x.GetTagItem("workflow.CorrelationId")));
        Assert.All(own, x => Assert.Equal("receipt", x.GetTagItem("workflow.code")));
    }

    /// <summary>Proves high-cardinality context stays outside metric labels and records distinct age concepts.</summary>
    [Fact]
    public void MetricsUseOnlyBoundedLabels()
    {
        var measurements = new ConcurrentQueue<(string Name, double Value, string Labels)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument.Meter.Name == WorkflowTelemetry.SourceName)
            {
                source.EnableMeasurementEvents(instrument);
            }
        };
        void Observe(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags) =>
            measurements.Enqueue((instrument.Name, value, string.Join(",", tags.ToArray().Select(x => x.Key + "=" + x.Value))));
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Observe(instrument, value, tags));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Observe(instrument, value, tags));
        listener.Start();
        var now = DateTimeOffset.UnixEpoch.AddDays(1);
        using var active = new WorkflowTelemetry(_ => { }).Activate();
        using (var operation = WorkflowTelemetry.Begin("lookup", Guid.NewGuid(), "secret", "secret"))
        {
            operation!.Record("receipt");
        }
        var health = WorkflowHealth.Observe(now, 3, now.AddSeconds(-87), now.AddSeconds(-611),
            now.AddSeconds(-1), now.AddSeconds(-10), true, false, true);
        Assert.Equal("degraded", health.Status);
        Assert.Contains(measurements, x => x is ("workflow.backlog", 3, "status=degraded"));
        Assert.Contains(measurements, x => x is ("workflow.age", 87, "kind=ready"));
        Assert.Contains(measurements, x => x is ("workflow.age", 611, "kind=wait"));
        Assert.Contains(measurements, x => x is ("workflow.age", 9, "kind=lag"));
        Assert.Contains(measurements, x => x is ("workflow.observations", 1, "boundary=lookup,code=receipt"));
        Assert.Contains(measurements, x => x.Name == "workflow.delivery.duration" && x.Value >= 0);
        Assert.All(measurements, x => Assert.Matches(@"^(boundary=[a-z-]+(,code=[a-z-]+)?|kind=[a-z]+|status=[a-z]+)$", x.Labels));
        Assert.DoesNotContain(measurements, x => x.Labels.Contains("secret", StringComparison.Ordinal));
    }

    /// <summary>Retains the caller's trace and record delivery even if an external trace sampler throws.</summary>
    [Fact]
    public void FailedSamplingCannotReplaceCommittedResult()
    {
        using var parent = new Activity("host").SetIdFormat(ActivityIdFormat.W3C).Start();
        var logs = new List<WorkflowLog>();
        var observed = false;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == WorkflowTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
            {
                if (options.Parent.SpanId == parent.SpanId)
                {
                    observed = true;
                    throw new IOException("private-sampler");
                }
                return ActivitySamplingResult.None;
            }
        };
        ActivitySource.AddActivityListener(listener);
        using var active = new WorkflowTelemetry(logs.Add).Activate();
        using (var delivery = WorkflowTelemetry.Begin("signal"))
        {
            delivery!.Record("completed");
        }
        Assert.True(observed);
        Assert.Same(parent, Activity.Current);
        Assert.Equal(new[] { "pending", "completed" }, logs.Select(x => x.Code));
    }

    /// <summary>Verifies console redaction and receipt evidence during a failed Seq-compatible export.</summary>
    /// <returns>Completion after draining both observations to the console and a reserved, non-listening loopback port.</returns>
    [Fact]
    public async Task SinkOutagePreservesRedactedReceiptEvidence()
    {
        using var port = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        port.ExclusiveAddressUse = true;
        port.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = new Uri($"http://{port.LocalEndPoint}/");
        using var output = new StringWriter();
        var sink = new WorkflowTelemetrySink("review", output, endpoint, "private-key",
            timeout: TimeSpan.FromMilliseconds(400));
        await using (sink)
        using (new WorkflowTelemetry(sink.Write).Activate())
        using (var lookup = WorkflowTelemetry.Begin("lookup", Guid.NewGuid(), "private-correlation",
            "private-cause", operation: "private-operation", visit: "private-visit"))
        {
            lookup!.Record("receipt");
        }

        Assert.Equal(2, sink.Failed);
        Assert.Equal(0, sink.Delivered);
        Assert.Equal(0, sink.Dropped);
        var json = output.ToString();
        Assert.DoesNotContain("private-", json);
        var rows = json.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        Assert.Equal(new[] { "pending", "receipt" }, rows.Select(x => x.GetProperty("Code").GetString()));
        foreach (var key in new[] { "CorrelationId", "Cause", "OperationId", "VisitId" })
        {
            var value = rows[0].GetProperty(key).GetString();
            Assert.Matches("^[0-9a-f]{64}$", value);
            Assert.Equal(value, rows[1].GetProperty(key).GetString());
        }
    }

    /// <summary>Rejects alternate storage and credential settings before any network operation.</summary>
    [Fact]
    public void InvalidSinkSettingsAndConflictingInstallationsFailClosed()
    {
        Assert.Throws<ArgumentException>(() => new WorkflowTelemetrySink("@t"));
        Assert.Throws<ArgumentException>(() => new WorkflowTelemetrySink("RunId"));
        Assert.Throws<ArgumentException>(() => new WorkflowTelemetrySink("app", capacity: 0));
        Assert.Throws<ArgumentException>(() => new WorkflowTelemetrySink("app", apiKey: "secret"));
        foreach (var endpoint in new[] { "http://example.invalid", "https://user@host", "https://host/?key=secret", "https://host/path" })
        {
            Assert.Throws<ArgumentException>(() => new WorkflowTelemetrySink("app", seq: new Uri(endpoint)));
        }
        var telemetry = new WorkflowTelemetry(_ => throw new IOException("private"));
        using var active = telemetry.Activate();
        Assert.Throws<InvalidOperationException>(() => telemetry.Activate());
        Assert.Null(WorkflowTelemetry.Begin("invalid-boundary"));
    }

    /// <summary>Accepts only fixed fields and prevents stale captured contexts from logging after disposal.</summary>
    /// <returns>Completion after inspecting withheld metadata and a released background task.</returns>
    [Fact]
    public async Task DetachedWorkCannotRetainHostOrOverwriteFields()
    {
        var logs = new List<WorkflowLog>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<WorkflowTelemetry.Delivery?> child;
        using (new WorkflowTelemetry(logs.Add, _ => throw new IOException("secret")).Activate())
        {
            child = Task.Run(async () =>
            {
                await gate.Task;
                return WorkflowTelemetry.Begin("lookup");
            });
            using var work = WorkflowTelemetry.Begin("receive", correlation: "secret");
            work!.Record("secret");
        }
        gate.SetResult();
        Assert.Null(await child);
        Assert.Equal("unavailable", logs[1].Code);
        var fields = Assert.IsAssignableFrom<IDictionary<string, object>>(logs[0].Fields);
        Assert.Throws<NotSupportedException>(() => fields["DeliveryId"] = "secret");
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(logs));
    }
}

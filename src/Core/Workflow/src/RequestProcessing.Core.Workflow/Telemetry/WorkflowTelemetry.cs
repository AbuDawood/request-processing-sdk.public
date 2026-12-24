using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;

namespace RequestProcessing.Core.Workflow.Telemetry;

/// <summary>Contains a closed set of diagnostic fields. Only the SDK creates these records.</summary>
public sealed class WorkflowLog
{
    /// <summary>Captures a single bounded observation from a delivery scope.</summary>
    /// <param name="fields">Read-only, approved delivery metadata.</param>
    /// <param name="code">Allowlisted phase or result.</param>
    /// <param name="elapsed">Time since the start of this delivery.</param>
    internal WorkflowLog(IReadOnlyDictionary<string, object> fields, string code, TimeSpan elapsed)
    {
        Fields = fields;
        Code = code;
        Elapsed = elapsed;
    }

    /// <summary>Gets the observation time, independent of business timestamps.</summary>
    public DateTimeOffset AtUtc { get; } = DateTimeOffset.UtcNow;

    /// <summary>Gets SDK-reserved fields without accepting caller-supplied properties.</summary>
    public IReadOnlyDictionary<string, object> Fields
    {
        get;
    }

    /// <summary>Gets the safe diagnostic code.</summary>
    public string Code
    {
        get;
    }

    /// <summary>Gets monotonic delivery time.</summary>
    public TimeSpan Elapsed
    {
        get;
    }
}

/// <summary>Installs optional diagnostic sinks for a host execution without supplying any workflow authority.</summary>
public sealed class WorkflowTelemetry
{
    /// <summary>Identifies the activity source and meter to host collectors.</summary>
    public const string SourceName = "RequestProcessing.Core.Workflow";

    private static readonly AsyncLocal<Binding?> Active = new();
    // A listener can throw even as an instrument is registered. Evaluate each under its own guard.
    private static readonly Lazy<ActivitySource> Traces = new(() => new ActivitySource(SourceName));
    private static readonly Lazy<Meter> Meter = new(() => new Meter(SourceName));
    private static readonly Lazy<Counter<long>> Events = new(() => Meter.Value.CreateCounter<long>("workflow.observations"));
    private static readonly Lazy<Histogram<double>> Duration = new(() => Meter.Value.CreateHistogram<double>("workflow.delivery.duration", "s"));
    private static readonly Lazy<Histogram<long>> Backlog = new(() => Meter.Value.CreateHistogram<long>("workflow.backlog"));
    private static readonly Lazy<Histogram<double>> Age = new(() => Meter.Value.CreateHistogram<double>("workflow.age", "s"));
    private readonly Action<WorkflowLog> emit;
    private readonly Func<IReadOnlyDictionary<string, object>, IDisposable?>? enter;

    /// <summary>Associates a safe event sink and an optional structured logging scope with this host.</summary>
    /// <param name="emit">Nonblocking observer of SDK-created records.</param>
    /// <param name="enter">Optional scope factory for the host logger.</param>
    public WorkflowTelemetry(Action<WorkflowLog> emit, Func<IReadOnlyDictionary<string, object>, IDisposable?>? enter = null)
    {
        this.emit = emit ?? throw new ArgumentNullException(nameof(emit));
        this.enter = enter;
    }

    /// <summary>Enables instrumentation only in this asynchronous flow and its supervised children.</summary>
    /// <returns>A lifetime to dispose after all work in this host scope has finished.</returns>
    /// <exception cref="InvalidOperationException">Another telemetry installation is already active in this flow.</exception>
    public IDisposable Activate()
    {
        if (Active.Value?.Owner != null)
        {
            throw new InvalidOperationException("Workflow telemetry is already active.");
        }
        return Active.Value = new Binding(this);
    }

    private sealed class Binding(WorkflowTelemetry owner) : IDisposable
    {
        /// <summary>Identifies the host until its lifetime ends, including in captured contexts.</summary>
        internal WorkflowTelemetry? Owner = owner;

        /// <inheritdoc/>
        public void Dispose()
        {
            Interlocked.Exchange(ref Owner, null);
            if (ReferenceEquals(Active.Value, this))
            {
                Active.Value = null;
            }
        }
    }

    /// <summary>Opens a diagnostic delivery for an installed adapter. String identifiers are fingerprinted.</summary>
    /// <param name="stage">SDK boundary, such as invoke, lookup, command or receive.</param>
    /// <param name="run">Opaque public workflow run.</param>
    /// <param name="correlation">Stable operational correlation.</param>
    /// <param name="cause">Immediate verified cause.</param>
    /// <param name="delivery">Delivery identifier supplied by the runtime, or a fresh generated identity.</param>
    /// <param name="attempt">Committed invocation identity, also used for its probes.</param>
    /// <param name="operation">Stable logical operation.</param>
    /// <param name="visit">Public visit reference.</param>
    /// <param name="message">Logical message, distinct from this diagnostic delivery.</param>
    /// <returns>A disposable scope, or null when disabled or the boundary is unsupported.</returns>
    public static Delivery? Begin(string stage, Guid? run = null, string? correlation = null, string? cause = null,
        Guid? delivery = null, Guid? attempt = null, string? operation = null, string? visit = null, Guid? message = null)
    {
        if (Active.Value?.Owner is not { } host || stage is not ("ingress" or "dispatch" or "signal" or
            "invoke" or "lookup" or "command" or "publish" or "receive"))
        {
            return null;
        }
        var fields = new Dictionary<string, object>
        {
            ["Boundary"] = stage,
            ["DeliveryId"] = delivery ?? Guid.NewGuid()
        };
        if (run.HasValue)
        {
            fields["RunId"] = run.Value;
        }
        if (attempt.HasValue)
        {
            fields["AttemptId"] = attempt.Value;
        }
        if (message.HasValue)
        {
            fields["MessageId"] = message.Value;
        }
        Add("CorrelationId", correlation);
        Add("Cause", cause);
        Add("OperationId", operation);
        Add("VisitId", visit);
        return new Delivery(host, stage, new ReadOnlyDictionary<string, object>(fields));

        void Add(string name, string? value)
        {
            if (value is { Length: > 0 and <= 256 })
            {
                fields[name] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
            }
        }
    }

    /// <summary>Tracks a single call, probe or transport delivery without driving retry decisions.</summary>
    public sealed class Delivery : IDisposable
    {
        private readonly long started = Stopwatch.GetTimestamp();
        private readonly WorkflowTelemetry host;
        private readonly string stage;
        private readonly IReadOnlyDictionary<string, object> fields;
        private readonly Activity? previous = Activity.Current;
        private readonly Activity? activity;
        private readonly IDisposable? scope;
        private int disposed;
        private bool finished;
        private WorkflowLog? pending;

        /// <summary>Opens the isolated logging scope and activity for an approved boundary.</summary>
        /// <param name="host">Installed sinks.</param>
        /// <param name="stage">Low-cardinality boundary label.</param>
        /// <param name="fields">Read-only diagnostic identifiers.</param>
        internal Delivery(WorkflowTelemetry host, string stage, IReadOnlyDictionary<string, object> fields)
        {
            this.host = host;
            this.stage = stage;
            this.fields = fields;
            try
            {
                var parent = previous == null ? default : new ActivityContext(previous.TraceId, previous.SpanId, previous.ActivityTraceFlags);
                activity = Traces.Value.StartActivity("workflow." + stage, ActivityKind.Internal, parent);
                foreach (var field in fields)
                {
                    activity?.SetTag("workflow." + field.Key, field.Value.ToString());
                }
            }
            catch (Exception)
            {
                Ignore(() => Activity.Current = previous);
            }
            try
            {
                scope = host.enter?.Invoke(fields);
            }
            catch (Exception)
            {
                // A logging provider is optional even when it cannot create scopes.
            }
            if (stage is "invoke" or "lookup")
            {
                // Keep synchronous log writes out of the interval between authorization and owner handoff.
                pending = new WorkflowLog(fields, "pending", Stopwatch.GetElapsedTime(started));
            }
            else
            {
                Write("pending");
            }
        }

        /// <summary>Records an intermediate or final observation, replacing unknown codes with a fixed fallback.</summary>
        /// <param name="code">Approved event code, never a free-form message.</param>
        public void Record(string code)
        {
            if (disposed != 0)
            {
                return;
            }
            var safe = code switch
            {
                "handler" or "authorized" or "submitted" or "reconcile" or "confirmed" or "applied" or "completed" or
                "received" or "staged" or "duplicate" or "conflict" or "blocked" or "failed" or "cancelled" or "receipt" or
                "retry-scheduled" or "attempt-exhausted" or "window-exhausted" or "permanent" or "policy-denied" or
                "command-conflict" or "invalid-ingress" or "admission-forbidden" or "commit-uncertain" or
                "reconciliation-required" or "idle" => code,
                _ => "unavailable"
            };
            finished = safe is not ("handler" or "authorized" or "submitted" or "reconcile");
            Write(safe);
        }

        private void Write(string code)
        {
            if (Interlocked.Exchange(ref pending, null) is { } opening)
            {
                Emit(opening);
            }
            Emit(new WorkflowLog(fields, code, Stopwatch.GetElapsedTime(started)));
        }

        private void Emit(WorkflowLog entry)
        {
            Ignore(() => host.emit(entry));
            Ignore(() => activity?.SetTag("workflow.code", entry.Code));
            Ignore(() => Events.Value.Add(1, new KeyValuePair<string, object?>("boundary", stage),
                new KeyValuePair<string, object?>("code", entry.Code)));
        }

        /// <summary>Stops instrumentation on every exit. A missing decision remains unconfirmed.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }
            if (!finished)
            {
                Write("unconfirmed");
            }
            Ignore(() => Duration.Value.Record(Stopwatch.GetElapsedTime(started).TotalSeconds,
                new KeyValuePair<string, object?>("boundary", stage)));
            Ignore(() => scope?.Dispose());
            Ignore(() => activity?.Dispose());
            Ignore(() => Activity.Current = previous);
        }
    }

    /// <summary>Measures only the authorized aggregate without attaching any run or tenant dimensions.</summary>
    /// <param name="health">Current inspection health.</param>
    internal static void Measure(WorkflowHealth health)
    {
        if (Active.Value?.Owner == null)
        {
            return;
        }
        Ignore(() => Backlog.Value.Record(health.Backlog, new KeyValuePair<string, object?>("status", health.Status)));
        foreach (var (kind, value) in new[] { ("ready", health.ReadyAge), ("wait", health.WaitAge), ("lag", health.ProjectionLag) })
        {
            if (value.HasValue)
            {
                Ignore(() => Age.Value.Record(value.Value.TotalSeconds, new KeyValuePair<string, object?>("kind", kind)));
            }
        }
    }

    private static void Ignore(Action action)
    {
        try
        {
            action();
        }
        catch (Exception)
        {
            // An exporter failure has no authority to change committed evidence.
        }
    }
}

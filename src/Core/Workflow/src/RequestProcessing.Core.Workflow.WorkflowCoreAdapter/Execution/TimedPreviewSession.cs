using System.Collections.Immutable;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.Simulation;
using WorkflowCore.Interface;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>Drives an isolated timed review through observed native waits and scripted producer replies.</summary>
internal sealed class TimedPreviewSession
{
    private readonly VerifiedTimedPlan _plan;
    private readonly TimedPreviewScript _script;
    private readonly TimedTaskFlow _flow;
    private readonly ScenarioClock _clock;
    private readonly ImmutableArray<ComparisonSample>.Builder _samples = ImmutableArray.CreateBuilder<ComparisonSample>();
    private readonly string _transfer;
    private TimedTaskSnapshot _snapshot = null!;
    private TimedTaskClock? _deadline;
    private int _intents;

    /// <summary>Checks the supported single deadline and the executable identity before opening a host.</summary>
    /// <param name="plan">Profile with independently validated dependencies.</param>
    /// <param name="script">Private replies and grants for the two compared candidates.</param>
    internal TimedPreviewSession(VerifiedTimedPlan plan, TimedPreviewScript script)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Task.Timers.Count != 1 || plan.Task.Timers.Values.Single() is not { Target: not null } timer)
        {
            throw new ArgumentException("A single transition deadline is required.", nameof(plan));
        }
        _plan = plan.WithDeployment(WorkflowCoreProvider.DeploymentFor(plan));
        _transfer = timer.Request;
        _flow = new TimedTaskFlow(plan.Task);
        _script = script;
        _clock = new ScenarioClock(script.RoundStartedAt);
    }

    /// <summary>Rejects incomplete scripts and backward clock changes before any native start.</summary>
    /// <param name="script">Candidate scenario.</param>
    internal static void Validate(TimedPreviewScript script)
    {
        ArgumentNullException.ThrowIfNull(script);
        var time = script.RoundStartedAt;
        if (time == default || time.Offset != TimeSpan.Zero || script.Steps.IsDefault || script.Grants.IsDefault
            || script.Grants.Any(g => g == null || g.Actions.IsDefault || string.IsNullOrWhiteSpace(g.Target)
                || string.IsNullOrWhiteSpace(g.Actor)))
        {
            throw new ArgumentException("A UTC start, steps and synthetic grants are required.", nameof(script));
        }
        foreach (var step in script.Steps)
        {
            if (step == null || step.AtUtc < time || step.AtUtc.Offset != TimeSpan.Zero ||
                (step.Assignment == null ? step.Slot != null || step.Fact != null
                    : string.IsNullOrWhiteSpace(step.Slot) || string.IsNullOrWhiteSpace(step.Fact)))
            {
                throw new ArgumentException("Provide chronological UTC samples or complete replies.", nameof(script));
            }
            time = step.AtUtc;
        }
    }

    /// <summary>Opens an exclusive in-memory host and retains only verified observations when it closes.</summary>
    /// <param name="timeout">Wall-clock checkpoint observation budget.</param>
    /// <param name="token">Cancels native observation.</param>
    /// <returns>The native result, samples and independent executable pin.</returns>
    internal async Task<ComparedExecution> RunAsync(TimeSpan timeout, CancellationToken token)
    {
        await using var host = await WorkflowCoreSession.OpenTimedAsync(_plan, _clock, timeout, token);
        ComparedExecution Stop(SimulationStatus? status = null, string? reason = null) =>
            new(status == null ? host.Current : host.Current with
            {
                Status = status.Value,
                Message = reason
            },
                _samples.ToImmutable(), _plan.Deployment);

        if (host.Current.Status != SimulationStatus.Waiting)
        {
            return Stop();
        }
        var first = host.Current.Observations[^1];
        var reference = Guid.NewGuid().ToString("N");
        _snapshot = _flow.Start(Guid.NewGuid(), reference,
            new(reference, first.State, Visit(first), WorkflowComparison.Digest(first)), "subject", "requester", 1, _clock.At);
        Sample(first, 0, null, null);
        try
        {
            for (int index = 0; index < _script.Steps.Length; index++)
            {
                var step = _script.Steps[index];
                token.ThrowIfCancellationRequested();
                if (!await host.VerifyTimedWaitAsync(token))
                {
                    return Stop(SimulationStatus.Inconclusive, "No verified pending native wait.");
                }
                var fired = false;
                if (_snapshot.Timers is [var timer] && timer.DueUtc <= step.AtUtc)
                {
                    _clock.Advance(timer.DueUtc);
                    var wake = new TimedTaskInput(Id(), timer.Name, _snapshot.VisitId, _snapshot.Activation);
                    if (!await ApplyAsync(host, wake, index + 1, token))
                    {
                        return Stop();
                    }
                    fired = true;
                    if (!await host.VerifyTimedWaitAsync(token))
                    {
                        return Stop(SimulationStatus.Inconclusive, "The post-deadline wait was not observed.");
                    }
                }
                var sample = !fired || _clock.At != step.AtUtc;
                _clock.Advance(step.AtUtc);
                if (step.Assignment == null)
                {
                    if (sample)
                    {
                        Sample(host.Current.Observations[^1], index + 1, null, null);
                    }
                    continue;
                }
                if (_snapshot.Pending is not { } request || request.Slot != step.Slot
                    || request.Slot != _plan.Task.Resolver && (request.Slot != _transfer || step.Fact != "transferApplied"))
                {
                    return Stop(SimulationStatus.Failed, "No matching pending scripted request.");
                }
                var input = new TimedTaskInput(Id(), step.Fact!, request.VisitId, request.Activation)
                {
                    Operation = request.Operation,
                    Producer = request.Producer,
                    Sequence = request.Slot == _transfer ? 1 : 0,
                    Assignment = step.Assignment
                };
                if (!await ApplyAsync(host, input, index + 1, token))
                {
                    return Stop();
                }
            }
        }
        catch (OperationCanceledException)
        {
            return token.IsCancellationRequested
                ? Stop(SimulationStatus.Cancelled, "Simulation cancelled.")
                : Stop(SimulationStatus.Inconclusive, "No verified checkpoint before the deadline.");
        }
        catch (ReleaseFailure)
        {
            return Stop(SimulationStatus.Failed, "The scripted input or native evidence failed verification.");
        }
        return Stop();
    }

    private async Task<bool> ApplyAsync(WorkflowCoreSession host, TimedTaskInput input, int step, CancellationToken token)
    {
        var source = _snapshot;
        var decision = _flow.Evaluate(source, input, _clock.At);
        if (decision.Signal == null)
        {
            throw new ReleaseFailure("invalid-task-input");
        }
        var request = new SignalRequest(source.RunId, source.Reference, _plan.Deployment!, source.Visit,
            source.VisitId, source.State, decision.Signal, input.Operation ?? input.Id, Id(), null, Guid.NewGuid(), decision.Digest);
        var result = await host.ApplyTimedAsync(request, token);
        if (result.Status is not (SimulationStatus.Waiting or SimulationStatus.Completed))
        {
            return false;
        }
        var next = result.Observations[^1];
        var proof = new SignalCheckpoint(source.Reference, source.Visit, source.VisitId, decision.Signal, Visit(next),
            next.State, result.Status == SimulationStatus.Completed, WorkflowComparison.Digest(new
            {
                request,
                next
            }), decision.Digest);
        _snapshot = _flow.Confirm(decision, request, proof);
        if (_snapshot.Pending?.Slot == _transfer && _snapshot.Pending.Operation != source.Pending?.Operation)
        {
            _intents++;
        }
        _deadline ??= _snapshot.Timers.SingleOrDefault();
        Sample(next, step, source.State, decision.Signal);
        return true;
    }

    private void Sample(SimulationObservation observed, int step, string? previous, string? signal)
    {
        var path = signal == null ? observed.SourcePath : _plan.Task.Sources[(previous!, signal)];
        var allowed = _snapshot.Assignment != null && _script.Grants.Any(CanApprove);
        _samples.Add(new(step, _clock.At, observed.State, _snapshot.Visit, observed.VisitId, previous, signal, path,
            observed.Checkpoint, signal == null && step != 0 ? "sample" : observed.Disposition,
            _deadline?.AnchorUtc, _deadline?.DueUtc, _intents, allowed ? observed.State : null,
            _snapshot.Pending?.Slot, _snapshot.Assignment?.Revision));
    }

    private bool CanApprove(TaskGrant grant)
    {
        // Probe an immutable copy. Never install a reservation or submit an owner command.
        var probe = new TimedTaskInput(Id(), "reserved", _snapshot.VisitId, _snapshot.Activation)
        {
            Producer = _plan.Task.Bindings.Links[_plan.Task.Authorization].Binding,
            Grant = grant,
            Attempt = new(Id(), grant.Actor, "approve", _snapshot.RunId, _snapshot.Visit, _snapshot.Activation,
                _snapshot.Assignment!.Revision, _snapshot.OwnerRevision, string.Empty)
        };
        return _flow.Evaluate(_snapshot, probe, _clock.At).Status == "reserved";
    }

    private static string Id() => Guid.NewGuid().ToString("N");

    private static string Visit(SimulationObservation observation) => WorkflowComparison.Digest(observation.VisitId);

    private sealed class ScenarioClock(DateTimeOffset start) : IDateTimeProvider
    {
        private long _ticks = start.UtcTicks;

        /// <summary>Reads one unambiguous instant for SDK evaluations and the native clock.</summary>
        internal DateTimeOffset At => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        /// <summary>Advances to a sample instant or a previously armed deadline.</summary>
        /// <param name="instant">UTC instant. Already overdue deadlines preserve the current clock.</param>
        internal void Advance(DateTimeOffset instant) => Interlocked.Exchange(ref _ticks, Math.Max(At.UtcTicks, instant.UtcTicks));

        /// <summary>Provides the private UTC clock to Workflow Core.</summary>
        public DateTime UtcNow => At.UtcDateTime;

        /// <summary>Projects the same instant into local clock time.</summary>
        public DateTime Now => At.LocalDateTime;
    }
}

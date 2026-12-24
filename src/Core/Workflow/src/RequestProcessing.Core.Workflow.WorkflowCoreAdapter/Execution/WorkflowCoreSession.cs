using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Translation;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using WorkflowCore.Services;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>Owns one native workflow instance and its private host for the lifetime of a rehearsal run.</summary>
internal sealed class WorkflowCoreSession : IWorkflowSession
{
    private readonly SemaphoreSlim _access = new(1, 1);
    private readonly WorkflowDefinition _definition;
    private CheckpointObserver? _observer;
    private ImmutableList<SimulationObservation> _history = ImmutableList<SimulationObservation>.Empty;
    private volatile SimulationResult _current;
    private ServiceProvider? _services;
    private IWorkflowHost? _host;
    private volatile bool _disposed;

    private readonly Action<IServiceCollection>? _register;
    private readonly string? _slot;
    private readonly IDateTimeProvider? _clock;
    private volatile string? _authorizedFrame;

    private WorkflowCoreSession((WorkflowDefinition Definition, SimulationEvidence Evidence) translation,
        TimeSpan timeout, Action<IServiceCollection>? register = null, string? slot = null, bool missingSubscription = false,
        IDateTimeProvider? clock = null)
    {
        var (definition, evidence) = translation;
        _register = register;
        _slot = slot;
        _clock = clock;
        _definition = definition;
        _observer = new CheckpointObserver(definition, timeout) { MissingSubscription = missingSubscription };
        _current = new SimulationResult(SimulationStatus.Unavailable, _history, evidence,
            "The selected definition could not be registered on an isolated host.");
    }

    /// <summary>Identifies the original engine instance, or is empty if startup did not create one.</summary>
    public string InstanceId { get; private set; } = string.Empty;

    /// <summary>Exposes an immutable snapshot of the last verified visits and the execution status.</summary>
    public SimulationResult Current => _current;

    /// <summary>Creates one host and observes the initial wait or completion before exposing the session.</summary>
    /// <param name="plan">Release selected at admission.</param>
    /// <param name="timeout">Maximum time to observe each checkpoint.</param>
    /// <param name="cancellationToken">Requests cancellation during startup.</param>
    /// <returns>The session with its first observation or a stopped session describing the failure.</returns>
    internal static async Task<IWorkflowSession> OpenAsync(WorkflowPlan plan, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var session = new WorkflowCoreSession(NativeDefinitionBuilder.Build(plan), timeout);
        await session.AdvanceAsync(null, null, cancellationToken);
        return session;
    }

    /// <summary>Opens an isolated instance of the exact timed signal graph under one scenario clock.</summary>
    /// <param name="plan">Verified timed installation.</param>
    /// <param name="clock">Private scenario time shared with the SDK driver.</param>
    /// <param name="timeout">Observation budget.</param>
    /// <param name="token">Cancels the startup.</param>
    /// <returns>Private session with the observed start or failure.</returns>
    internal static async Task<WorkflowCoreSession> OpenTimedAsync(VerifiedTimedPlan plan, IDateTimeProvider clock,
        TimeSpan timeout, CancellationToken token)
    {
        var session = new WorkflowCoreSession(NativeDefinitionBuilder.Build(plan), timeout, clock: clock);
        await session.AdvanceAsync(null, null, token);
        return session;
    }

    /// <summary>Rechecks the exact persisted subscription before advancing the scenario clock.</summary>
    /// <param name="token">Cancels observation.</param>
    /// <returns>True only for a live timed signal wait.</returns>
    internal async Task<bool> VerifyTimedWaitAsync(CancellationToken token) =>
        _clock != null && _current.Status == SimulationStatus.Waiting &&
        await _observer!.ReadWaitAsync(_host!.LockProvider, InstanceId, _history[^1], token) is WorkflowStep<SignalStep>;

    /// <summary>Publishes a single digest-bound event under the private timed driver's exclusive control.</summary>
    /// <param name="request">Evaluated input for the last observed native visit.</param>
    /// <param name="token">Cancels delivery or observation.</param>
    /// <returns>Verified successor or a stopped execution.</returns>
    internal async Task<SimulationResult> ApplyTimedAsync(SignalRequest request, CancellationToken token)
    {
        if (_clock == null || _current.Status != SimulationStatus.Waiting || request.State != _history[^1].State
            || request.VisitId != WorkflowComparison.Digest(_history[^1].VisitId))
        {
            return StopWith(SimulationStatus.Inconclusive, "No matching timed source visit.");
        }
        try
        {
            _authorizedFrame = $"signal-1/{WorkflowComparison.Digest(request)}/{request.Signal}";
            // The driver owns this one attempt. Preserve even a pre-delivery cancellation as its final result.
            _current = await AdvanceAsync(_history[^1], request.Signal, token);
            return _current;
        }
        finally
        {
            _authorizedFrame = null;
        }
    }

    /// <summary>Starts an isolated entry graph with only the adapter's synthetic registrations.</summary>
    /// <param name="translation">Translation verified against the expected executable pin.</param>
    /// <param name="timeout">Observation budget per native checkpoint.</param>
    /// <param name="slot">Authored operation slot to report at a verified request wait.</param>
    /// <param name="register">Adds the private registry and scoped script.</param>
    /// <param name="token">Requests cancellation during startup.</param>
    /// <returns>The private session with its initial checkpoint or failure status.</returns>
    internal static async Task<WorkflowCoreSession> OpenEntryAsync(
        (WorkflowDefinition Definition, SimulationEvidence Evidence) translation, TimeSpan timeout,
        string slot, Action<IServiceCollection> register, CancellationToken token)
    {
        var session = new WorkflowCoreSession(translation, timeout, register, slot);
        await session.AdvanceAsync(null, null, token);
        return session;
    }

    /// <summary>Starts one task graph with isolated script composition.</summary>
    /// <param name="translation">Pinned task graph.</param>
    /// <param name="timeout">Observation limit.</param>
    /// <param name="register">Private script registrations.</param>
    /// <param name="missing">Fixture subscription fault.</param>
    /// <param name="token">Startup cancellation.</param>
    /// <returns>The first verified checkpoint or a stopped session.</returns>
    internal static async Task<WorkflowCoreSession> OpenTaskAsync(
        (WorkflowDefinition Definition, SimulationEvidence Evidence) translation, TimeSpan timeout,
        Action<IServiceCollection> register, bool missing, CancellationToken token)
    {
        var session = new WorkflowCoreSession(translation, timeout, register, missingSubscription: missing);
        await session.AdvanceAsync(null, null, token);
        return session;
    }

    /// <summary>Publishes the admitted task input to the verified visit.</summary>
    /// <param name="wake">Typed task evidence.</param>
    /// <param name="token">Observation cancellation.</param>
    /// <returns>The observed native application or stopping status.</returns>
    internal Task<SimulationResult> ApplyTaskAsync(TaskWake wake, CancellationToken token) =>
        AdvanceAsync(_history[^1], wake.Input, token, task: wake);

    /// <summary>Rechecks the actual operation subscription before granting an invocation scope.</summary>
    /// <param name="visitId">Verified pointer for the pending request.</param>
    /// <param name="token">Cancels before invoking the script.</param>
    /// <param name="task">Selects the private human subscription.</param>
    /// <returns>A new scope, or null when a reliable wait cannot be observed.</returns>
    internal async Task<IServiceScope?> OpenInvocationAsync(string visitId, CancellationToken token, bool task = false)
    {
        try
        {
            if (_current.Status == SimulationStatus.Waiting && _history[^1].VisitId == visitId
                && await _observer!.ReadWaitAsync(_host!.LockProvider, InstanceId, _history[^1], token) is { } step
                && (task ? step is WorkflowStep<HumanTaskStep> : step is WorkflowStep<EntryOperationStep>))
            {
                return _services!.CreateScope();
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // A missed observation deadline cannot authorize a service call.
        }

        StopWith(SimulationStatus.Inconclusive, "The entry subscription could not be verified.");
        await StopAsync();
        return null;
    }

    /// <summary>Delivers a staged reply under the entry session's exclusive submission gate.</summary>
    /// <param name="reply">The original script answer verified by the operation root.</param>
    /// <param name="token">Cancels publication or observation.</param>
    /// <returns>The observation following native outcome matching.</returns>
    internal Task<SimulationResult> DeliverAsync(EntryReply reply, CancellationToken token) =>
        AdvanceAsync(_history[^1], reply.Result.Outcome, token, reply);

    /// <summary>Checks the current wait and serializes delivery, observation and disposal on this instance.</summary>
    /// <param name="expectedVisitId">Identity of the visit observed by the caller.</param>
    /// <param name="signal">Named editor input offered to that visit.</param>
    /// <param name="cancellationToken">Requests cancellation. A cancelled publication cannot be retried here.</param>
    /// <returns>The updated snapshot or a refusal that leaves the current visit unchanged.</returns>
    /// <exception cref="ObjectDisposedException">The session has already been disposed.</exception>
    /// <exception cref="ArgumentNullException">The expected visit or input is null.</exception>
    public async Task<SimulationResult> SignalAsync(string expectedVisitId, string signal,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(expectedVisitId);
        ArgumentNullException.ThrowIfNull(signal);
        try
        {
            await _access.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return Refusal(SimulationStatus.Cancelled, "Simulation cancelled before delivery.");
        }

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_current.Status is not (SimulationStatus.Waiting or SimulationStatus.Completed))
            {
                return _current;
            }

            var visit = _history[^1];
            if (expectedVisitId != visit.VisitId)
            {
                return Refusal(SimulationStatus.StaleVisit, "The input addresses a different visit.");
            }

            if (_current.Status == SimulationStatus.Completed)
            {
                return Refusal(SimulationStatus.Failed, "A scripted input followed a completed workflow.");
            }

            return await AdvanceAsync(visit, signal, cancellationToken);
        }
        finally
        {
            _access.Release();
        }
    }

    /// <summary>Closes the private host after any in-flight operation. Repeated calls are safe.</summary>
    /// <returns>Completes when the session has released the engine and its service provider.</returns>
    public async ValueTask DisposeAsync()
    {
        await _access.WaitAsync();
        try
        {
            _disposed = true;
            await StopAsync();
        }
        finally
        {
            _access.Release();
        }
    }

    private async Task<SimulationResult> AdvanceAsync(SimulationObservation? wait, string? signal,
        CancellationToken token, EntryReply? reply = null, TaskWake? task = null)
    {
        var publishing = false;
        object? wake = _authorizedFrame != null ? _authorizedFrame : reply is null ? task
            : new EntryWake(reply.VisitId, reply.OperationId, reply.Result.Digest, reply.Result.Outcome);
        try
        {
            token.ThrowIfCancellationRequested();
            if (wait is null)
            {
                if (!await StartAsync(token))
                {
                    return _current;
                }
            }
            else
            {
                var step = await _observer!.ReadWaitAsync(_host!.LockProvider, InstanceId, wait, token);
                if (step is null)
                {
                    return StopWith(SimulationStatus.Inconclusive, "The open wait could not be verified.");
                }

                if ((step is WorkflowStep<EntryOperationStep>) != (reply is not null)
                    || (step is WorkflowStep<HumanTaskStep>) != (task is not null)
                    || (task is not null && task.VisitId != wait.VisitId))
                {
                    return Refusal(SimulationStatus.Failed, "The input kind does not match this visit.");
                }

                var accepted = SignalStep.Accepts(step, signal!);
                token.ThrowIfCancellationRequested();
                if (!accepted)
                {
                    return Record(wait with
                    {
                        Disposition = "unhandled"
                    });
                }

                publishing = true;
                var name = task is not null ? HumanTaskStep.EventName : reply is null ? SignalStep.EventName : EntryOperationStep.EventName;
                await _host.PublishEvent(name, SignalStep.Key(InstanceId, wait.VisitId), wake ?? signal, _clock?.UtcNow);
            }

            var observed = await _observer!.ObserveAsync(_host!.LockProvider, InstanceId, wait?.VisitId, signal, token, wake);
            token.ThrowIfCancellationRequested();
            return observed is null
                ? StopWith(SimulationStatus.Inconclusive, "No verified checkpoint was observed.")
                : Record(observed);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Once publication begins the engine may already have consumed the input.
            // Keep the last verified snapshot but never let a retry advance a different wait.
            return wait is not null && !publishing
                ? Refusal(SimulationStatus.Cancelled, "Simulation cancelled before delivery.")
                : StopWith(SimulationStatus.Cancelled, "Simulation cancelled.");
        }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException)
        {
            return StopWith(SimulationStatus.Inconclusive, "No verified checkpoint was observed before the deadline.");
        }
        catch (Exception)
        {
            return StopWith(SimulationStatus.Failed, "The simulation host could not execute the selected definition.");
        }
        finally
        {
            if (_current.Status != SimulationStatus.Waiting)
            {
                await StopAsync();
            }
        }
    }

    private SimulationResult Record(SimulationObservation observation)
    {
        if (_slot is not null && _definition.Steps.OfType<WorkflowStep<EntryOperationStep>>()
            .Any(step => step.Name == observation.State))
        {
            observation = observation with
            {
                Issued = ImmutableArray.Create(_slot)
            };
        }

        _history = _history.Add(observation);
        var status = observation.Checkpoint == "completed" ? SimulationStatus.Completed : SimulationStatus.Waiting;
        _current = new SimulationResult(status, _history, _current.Evidence);
        return _current;
    }

    private SimulationResult Refusal(SimulationStatus status, string message) =>
        new(status, _current.Observations, _current.Evidence, message);

    private SimulationResult StopWith(SimulationStatus status, string message)
    {
        _current = Refusal(status, message);
        return _current;
    }

    private async Task<bool> StartAsync(CancellationToken token)
    {
        var observer = _observer!;
        var services = new ServiceCollection();
        services.AddLogging();
        _register?.Invoke(services);
        services.AddWorkflow(options =>
        {
            options.UsePersistence(_ => observer);
            options.UseIdleTime(TimeSpan.FromMilliseconds(5));
            options.UsePollInterval(TimeSpan.FromMilliseconds(50));
        });

        if (_clock != null)
        {
            services.AddSingleton(_clock);
            services.AddTransient(_ => new SignalStep(context => _authorizedFrame is { } frame
                && context.Workflow.Id == InstanceId && context.ExecutionPointer.Id == _history[^1].VisitId
                && context.Step.Name == _history[^1].State && Equals(context.ExecutionPointer.EventData, frame)));
        }

        _services = services.BuildServiceProvider();
        var host = _services.GetRequiredService<IWorkflowHost>();
        if (host.PersistenceStore != observer || host.LockProvider is not SingleNodeLockProvider
            || host.QueueProvider is not SingleNodeQueueProvider || host.Registry.GetAllDefinitions().Any())
        {
            return false;
        }

        var evidence = _current.Evidence;
        var version = NativeDefinitionVersion.Parse(evidence.DefinitionVersion);
        if (evidence.DefinitionId != _definition.Id || version != _definition.Version)
        {
            return false;
        }

        host.Registry.RegisterWorkflow(_definition);
        if (host.Registry.GetDefinition(evidence.DefinitionId, version) != _definition)
        {
            return false;
        }

        _host = host;
        await host.StartAsync(token);
        token.ThrowIfCancellationRequested();
        InstanceId = await host.StartWorkflow(evidence.DefinitionId, version, new object());
        return true;
    }

    private async Task StopAsync()
    {
        await using var services = _services;
        _services = null;
        _observer = null;
        if (_host is { } host)
        {
            _host = null;
            await host.StopAsync(CancellationToken.None);
        }
    }
}

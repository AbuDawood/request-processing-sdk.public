using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Translation;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>Previews and runs a single-request graph on a new in-memory Workflow Core host per scenario.</summary>
public sealed class WorkflowCoreEntrySimulator
{
    private readonly TimeSpan _timeout;

    /// <summary>Sets a wall-clock observation limit independent of workflow behavior.</summary>
    /// <param name="timeout">Maximum wait per checkpoint, defaulting to five seconds.</param>
    public WorkflowCoreEntrySimulator(TimeSpan? timeout = null)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(5);
        ArgumentOutOfRangeException.ThrowIfLessThan(_timeout, TimeSpan.Zero, nameof(timeout));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(_timeout, TimeSpan.FromMilliseconds(uint.MaxValue - 1), nameof(timeout));
    }

    /// <summary>Computes the private translation identity without registering a host or invoking a service.</summary>
    /// <param name="plan">Reviewed neutral graph and bindings.</param>
    /// <returns>Pins to compare independently before executing the reviewed scenario.</returns>
    public static EntryPins Preview(EntrySimulationPlan plan)
    {
        var definition = NativeDefinitionBuilder.Build(plan).Definition;
        return new EntryPins(plan.Digest, plan.Manifest.Reference, definition.Id, NativeDefinitionVersion.Format(definition.Version));
    }

    /// <summary>Verifies the exact scripts and pins before starting and observing an isolated native instance.</summary>
    /// <typeparam name="T">Local input type declared by the contract.</typeparam>
    /// <param name="plan">Validated graph for the intended simulation.</param>
    /// <param name="scenario">Trusted expected pins and synthetic data only.</param>
    /// <param name="cancellationToken">Requests cancellation during initial observation.</param>
    /// <returns>A disposable session at its first verified wait, completion or safe stopping status.</returns>
    public async Task<EntrySession<T>> OpenAsync<T>(EntrySimulationPlan plan, EntryScenario<T> scenario,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(scenario);
        var translation = NativeDefinitionBuilder.Build(plan);
        var definition = translation.Definition;
        if (scenario.Expected is not { } expected
            || NativeDefinitionVersion.Parse(expected.DefinitionVersion) != definition.Version
            || expected != new EntryPins(plan.Digest, plan.Manifest.Reference, definition.Id, translation.Evidence.DefinitionVersion))
        {
            throw new BindingFailure("simulation-pin-mismatch", "/pins");
        }

        if (scenario.Scripts.IsDefaultOrEmpty || scenario.Scripts.Any(s => s is null || s.Answers.IsDefault
            || s.Answers.Any(answer => answer is null)))
        {
            throw new BindingFailure("missing-script", "/scripts");
        }

        var registry = new ServiceRegistry(plan.Manifest.Reference.Scope, scenario.Scripts.Select(script =>
            ServiceBinding.For<ScriptedEntryService<T>>(script.Producer, script.Contract)));
        plan.Verify(registry);
        var script = scenario.Scripts.Single(s => s.Producer == plan.Producer);
        var input = EntryOperation<T>.VerifyInput(plan, scenario.Input);
        var recorder = new ScriptRecorder();
        var native = await WorkflowCoreSession.OpenEntryAsync(translation, _timeout, plan.Slot, services =>
        {
            services.AddSingleton(registry);
            services.AddScoped(_ => new ScriptedEntryService<T>(script, recorder));
        }, cancellationToken);
        try
        {
            return new EntrySession<T>(native, plan, input, registry, recorder, script.Answers.Length);
        }
        catch
        {
            await native.DisposeAsync();
            throw;
        }
    }
}

/// <summary>Serializes signals, invocation, reply delivery and replay during one private host lifetime.</summary>
/// <typeparam name="T">Type of the immutable operation input.</typeparam>
public sealed class EntrySession<T> : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly WorkflowCoreSession _native;
    private readonly EntrySimulationPlan _plan;
    private readonly Data.WorkflowPayload<T> _input;
    private readonly ServiceRegistry _registry;
    private readonly ScriptRecorder _recorder;
    private readonly int _answerCount;
    private readonly Dictionary<string, EntryOperation<T>> _operations = new(StringComparer.Ordinal);
    private volatile ImmutableDictionary<string, EntryReceipt> _receipts = ImmutableDictionary<string, EntryReceipt>.Empty;
    private volatile EntryOperationContext? _pending;
    private bool _disposed;

    /// <summary>Captures the initial verified request, if the start is an operation wait.</summary>
    /// <param name="native">Sole owner of native advancement and persistence.</param>
    /// <param name="plan">Frozen entry graph.</param>
    /// <param name="input">Input checked under the pinned reader.</param>
    /// <param name="registry">Private simulation service catalogue.</param>
    /// <param name="recorder">Scenario-local receiver evidence.</param>
    /// <param name="answerCount">Number of scripted answers available to this implementation.</param>
    internal EntrySession(WorkflowCoreSession native, EntrySimulationPlan plan, Data.WorkflowPayload<T> input,
        ServiceRegistry registry, ScriptRecorder recorder, int answerCount)
    {
        _native = native;
        _plan = plan;
        _input = input;
        _registry = registry;
        _recorder = recorder;
        _answerCount = answerCount;
        ObserveRequest();
    }

    /// <summary>Identifies the simulated run for the entire session.</summary>
    public Guid RunId { get; } = Guid.NewGuid();

    /// <summary>Identifies the actual private instance, or the empty string before registration succeeds.</summary>
    public string InstanceId => _native.InstanceId;

    /// <summary>Returns the native observation history and translation evidence.</summary>
    public SimulationResult Current => _native.Current;

    /// <summary>Returns the intent at the verified open request, or null outside a request wait.</summary>
    public EntryOperationContext? Pending => _pending;

    /// <summary>Indexes verified applications by operation identity, including earlier visits.</summary>
    public IReadOnlyDictionary<string, EntryReceipt> Receipts => _receipts;

    /// <summary>Counts calls that captured a synthetic effect, excluding delivery duplicates.</summary>
    public int InvocationCount => _recorder.Calls;

    /// <summary>Counts released scoped services, including after acknowledgement loss.</summary>
    public int DisposedServices => _recorder.Disposals;

    /// <summary>Offers an editor signal only to its addressed ordinary wait.</summary>
    /// <param name="visitId">Expected native occurrence.</param>
    /// <param name="signal">Exact authored signal name.</param>
    /// <param name="token">Cancels queuing or native observation.</param>
    /// <returns>Observed checkpoint or refusal. A signal cannot impersonate a result.</returns>
    public async Task<SimulationResult> SignalAsync(string visitId, string signal, CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var result = await _native.SignalAsync(visitId, signal, token);
            ObserveRequest();
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Invokes the pinned script once or retrieves the producer's original reply after acknowledgement loss.</summary>
    /// <param name="operationId">Intent observed at a native request wait.</param>
    /// <param name="token">Cancels before the service is called.</param>
    /// <returns>The recorded answer, or null if waiting for a fixture, acknowledgement or verified subscription.</returns>
    public async Task<EntryReply?> InvokeAsync(string operationId, CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var operation = Find(operationId);
            if (_recorder.Find(operationId) is { } original)
            {
                return original;
            }

            if (Pending != operation.Context || InvocationCount >= _answerCount)
            {
                return null;
            }

            using var scope = await _native.OpenInvocationAsync(operation.Context.VisitId, token);
            if (scope is null)
            {
                _pending = null;
                return null;
            }

            var service = _registry.Resolve<ScriptedEntryService<T>>(scope.ServiceProvider,
                _plan.Bindings, _plan.Manifest.Reference, _plan.Slot);
            token.ThrowIfCancellationRequested();
            if (!operation.TryReserve())
            {
                throw new BindingFailure("invocation-uncertain", "/operation");
            }

            return service.Invoke(operation.Input, operation.Context);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Applies one verified producer reply or returns its existing receipt without another wake.</summary>
    /// <param name="reply">Correlated final answer to verify against the script recorder.</param>
    /// <param name="token">Cancels queuing or checkpoint observation. An uncertain publication stops the session.</param>
    /// <returns>The original verified receipt, or null if no new checkpoint could be confirmed.</returns>
    public async Task<EntryReceipt?> DeliverAsync(EntryReply reply, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(reply);
        await _gate.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var operation = Find(reply.OperationId);
            var recorded = _recorder.Find(reply.OperationId)
                ?? throw new BindingFailure("unissued-operation", "/reply");
            operation.Stage(recorded);
            var answer = operation.Stage(reply);
            if (_receipts.TryGetValue(reply.OperationId, out var receipt))
            {
                return receipt;
            }

            if (Pending != operation.Context || Current.Status != SimulationStatus.Waiting)
            {
                throw new BindingFailure("stale-operation", "/reply");
            }

            var result = await _native.DeliverAsync(answer, token);
            if (result.Status is not (SimulationStatus.Completed or SimulationStatus.Waiting))
            {
                ObserveRequest();
                return null;
            }

            // The observer checked the completed source outcome and the unique predecessor link under the engine lock.
            var successor = result.Observations[^1];
            receipt = operation.Confirm(result.Observations[^2].VisitId, answer.Result.Outcome, successor.VisitId);
            _receipts = _receipts.Add(reply.OperationId, receipt);
            ObserveRequest();
            return receipt;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops the private host after any in-flight work and closes the session to further deliveries.</summary>
    /// <returns>Completes after private services and the Workflow Core host are released.</returns>
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (!_disposed)
            {
                _disposed = true;
                _pending = null;
                await _native.DisposeAsync();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private EntryOperation<T> Find(string operationId) =>
        _operations.TryGetValue(operationId, out var operation) ? operation
            : throw new BindingFailure("unknown-operation", "/operation");

    private void ObserveRequest()
    {
        if (Current.Status != SimulationStatus.Waiting || Current.Observations[^1].State != _plan.RequestState)
        {
            _pending = null;
            return;
        }

        var pointer = Current.Observations[^1].VisitId;
        if (_pending?.VisitId != pointer)
        {
            var operation = new EntryOperation<T>(_plan, RunId, pointer, _input);
            _operations.Add(operation.Context.OperationId, operation);
            _pending = operation.Context;
        }
    }
}

using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Translation;
using WorkflowCore.Interface;
using WorkflowCore.Services;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>Executes one installed entry or timed release on a private Workflow Core SQL Server deployment.</summary>
/// <remarks>
/// Use with the durable dispatch and delivery coordinators. The host owns trusted historical installation,
/// authorization and SQL registration. Each call checks the installation and owns a fresh native host.
/// </remarks>
public sealed class WorkflowCoreProvider : IStartProvider, ISignalProvider, IPlacementProvider
{
    private readonly VerifiedEntryPlan? _plan;
    private readonly VerifiedTimedPlan? _timed;
    private readonly string _database;
    private readonly Func<DbConnection> _createConnection;
    private readonly Action<IServiceCollection, string> _configurePersistence;

    private enum Mode
    {
        Prepare, Observe, Advance
    }

    /// <summary>Installs the trusted graph and factories without starting a host or opening a database.</summary>
    /// <param name="plan">Independently prepared graph of the pinned historical release.</param>
    /// <param name="database">Dedicated SQL Server database name for native execution.</param>
    /// <param name="createConnection">Creates a closed Microsoft.Data.SqlClient connection with the restricted runtime
    /// login, pooling and enlistment disabled, and ConnectRetryCount set to zero.</param>
    /// <param name="configurePersistence">Registers Workflow Core and its SQL Server persistence using the supplied
    /// connection string. Disable creation and migration. Retain the default single-node queue and lock provider.</param>
    public WorkflowCoreProvider(VerifiedEntryPlan plan, string database, Func<DbConnection> createConnection,
        Action<IServiceCollection, string> configurePersistence) : this(database, createConnection, configurePersistence)
    {
        ArgumentNullException.ThrowIfNull(plan);
        _plan = plan;
    }

    private WorkflowCoreProvider(string database, Func<DbConnection> createConnection,
        Action<IServiceCollection, string> configurePersistence)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        ArgumentNullException.ThrowIfNull(createConnection);
        ArgumentNullException.ThrowIfNull(configurePersistence);
        _database = database;
        _createConnection = createConnection;
        _configurePersistence = configurePersistence;
    }

    /// <summary>Binds native activity to one authenticated execution role and its historical installation.</summary>
    /// <param name="plan">Independently prepared release.</param>
    /// <param name="database">Expected native database.</param>
    /// <param name="createConnection">Factory for this installation's restricted native connection.</param>
    /// <param name="binding">Verified execution role from the host registry.</param>
    /// <param name="onAcquired">Optional synchronous observation after acquiring the database-wide lock.</param>
    public WorkflowCoreProvider(VerifiedEntryPlan plan, string database, Func<DbConnection> createConnection,
        PlacementBinding binding, Action? onAcquired = null)
        : this(plan, database, createConnection, Persistence(onAcquired))
    {
        Binding = CheckBinding(binding, database, DeploymentFor(plan));
    }

    /// <summary>Installs one timed graph under the independently authenticated execution worker.</summary>
    /// <param name="plan">Verified task and original deployment pin.</param>
    /// <param name="database">Dedicated SQL Server execution database.</param>
    /// <param name="createConnection">Creates restricted native connections with pooling, retry and enlistment disabled.</param>
    /// <param name="binding">Verified execution role for the exact historical installation.</param>
    /// <param name="onAcquired">Optional observation after the exclusive database lock is acquired.</param>
    public WorkflowCoreProvider(VerifiedTimedPlan plan, string database, Func<DbConnection> createConnection,
        PlacementBinding binding, Action? onAcquired = null) : this(database, createConnection, Persistence(onAcquired))
    {
        if (plan?.Deployment == null)
        {
            throw new ReleaseFailure("unsupported-reader");
        }
        _timed = plan;
        Binding = CheckBinding(binding, database, DeploymentFor(plan));
    }

    private static Action<IServiceCollection, string> Persistence(Action? onAcquired) =>
        (services, settings) =>
        {
            onAcquired?.Invoke();
            services.AddWorkflow(options =>
            {
                options.UseSqlServer(settings, canCreateDB: false, canMigrateDB: false);
                options.UseIdleTime(TimeSpan.FromMilliseconds(10));
                options.UsePollInterval(TimeSpan.FromMilliseconds(100));
            });
        };

    private static PlacementBinding CheckBinding(PlacementBinding binding, string database, DeploymentPin deployment)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (!binding.IsExecution || binding.Installation.Native.Database != database ||
            binding.Installation.Worker.Deployment != deployment)
        {
            throw new ReleaseFailure("placement-mismatch");
        }
        return binding;
    }

    /// <summary>Gets the role required on each preparation, observation and advance.</summary>
    public PlacementBinding? Binding
    {
        get;
    }

    /// <summary>Computes the installation pin before publication and checks it on historical restoration.</summary>
    /// <param name="plan">Verified source from the installed typed entry profile.</param>
    /// <returns>The exact deployment to bind to this profile and provision in the catalog.</returns>
    public static DeploymentPin DeploymentFor(VerifiedEntryPlan plan) => new EntryExecutable(plan).Deployment;

    /// <summary>Derives the release, service, authority and executable identity of an installed timed task.</summary>
    /// <param name="plan">Independently prepared timed policy and graph.</param>
    /// <returns>Exact deployment for publication and restoration.</returns>
    public static DeploymentPin DeploymentFor(VerifiedTimedPlan plan) => new TimedExecutable(plan).Deployment;

    /// <summary>Checks the historical registration, exclusive SQL session and native queue before authorization.</summary>
    /// <param name="request">Original admission and executable evidence.</param>
    /// <param name="cancellationToken">Cancels pending preparation.</param>
    /// <returns>Completion after validating the installation without advancing native work.</returns>
    public Task PrepareAsync(StartRequest request, CancellationToken cancellationToken) =>
        ExecuteAsync(request, null, Mode.Prepare, cancellationToken);

    /// <summary>Creates the single newly authorized native instance and waits for its first committed wait.</summary>
    /// <param name="request">Start with a newly committed authorization.</param>
    /// <param name="cancellationToken">Cancels setup before submission. A transmitted start is never retracted.</param>
    /// <returns>Completion after the native host is stopped.</returns>
    public Task StartAsync(StartRequest request, CancellationToken cancellationToken) =>
        ExecuteAsync(request, null, Mode.Advance, cancellationToken);

    /// <summary>Reads a unique original wait without starting the poller.</summary>
    /// <param name="request">Original authorized reference and deployment.</param>
    /// <param name="cancellationToken">Cancels pending inspection.</param>
    /// <returns>The first confirmed visit or null when it is not yet committed.</returns>
    public async Task<StartConfirmation?> ObserveAsync(StartRequest request, CancellationToken cancellationToken) =>
        (await ExecuteAsync(request, null, Mode.Observe, cancellationToken)).Start;

    /// <summary>Verifies a reserved visit and its exact event without publishing or running a workflow.</summary>
    /// <param name="request">Original reserved input, operation and visit.</param>
    /// <param name="cancellationToken">Cancels pending inspection.</param>
    /// <returns>The committed successor or null for a verified recoverable wait.</returns>
    public async Task<SignalCheckpoint?> ObserveAsync(SignalRequest request, CancellationToken cancellationToken) =>
        (await ExecuteAsync(null, request, Mode.Observe, cancellationToken)).Checkpoint;

    /// <summary>Stages only a missing event and pumps only the selected input until its successor commits.</summary>
    /// <param name="request">Exact reservation from the durable signal store.</param>
    /// <param name="cancellationToken">Cancels pending work without retracting an event already persisted.</param>
    /// <returns>Completion after the native host is stopped. The caller must still observe the result.</returns>
    public Task WakeAsync(SignalRequest request, CancellationToken cancellationToken) =>
        ExecuteAsync(null, request, Mode.Advance, cancellationToken);

    private async Task<(StartConfirmation? Start, SignalCheckpoint? Checkpoint)> ExecuteAsync(
        StartRequest? initial, SignalRequest? delivery, Mode mode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var entry = _plan == null ? null : new EntryExecutable(_plan);
        var timed = _timed == null ? null : new TimedExecutable(_timed);
        var deployment = entry?.Deployment ?? timed!.Deployment;
        Validate(initial, delivery, deployment);
        Binding?.Demand(initial?.Origin ?? delivery?.Origin, deployment, true);
        if (Binding != null && (initial != null && (initial.Context.Tenant != Binding.Installation.Tenant ||
                initial.Context.Workload != Binding.Installation.Workload ||
                initial.Reference != initial.Origin!.ProviderReference(initial.RunId, initial.Context.Occurrence)) ||
            delivery != null && (delivery.StartOccurrence == Guid.Empty ||
                delivery.Reference != delivery.Origin!.ProviderReference(delivery.RunId, delivery.StartOccurrence))))
        {
            throw new ReleaseFailure("placement-mismatch");
        }
        try
        {
            await using var connection = _createConnection();
            var store = new SqlWorkflowStore(connection, _database, Binding?.Installation.Native);
            var settings = await store.AcquireAsync(token);
            WorkflowCoreSignal? signal = null;
            bool Permitted(IStepExecutionContext context) => signal?.Permits(context) == true;
            var services = new ServiceCollection();
            services.AddLogging();
            _configurePersistence(services, settings);
            services.AddTransient(_ => new SignalStep(Permitted));
            services.AddTransient(_ => new EntryOperationStep.Durable(Permitted));
            await using var provider = services.BuildServiceProvider();
            var host = provider.GetRequiredService<IWorkflowHost>();
            if (host.LockProvider is not SingleNodeLockProvider || host.QueueProvider is not SingleNodeQueueProvider ||
                host.PersistenceStore.GetType().FullName != "WorkflowCore.Persistence.EntityFramework.Services.EntityFrameworkPersistenceProvider" ||
                host.Registry.GetAllDefinitions().Any())
            {
                throw new ReleaseFailure("deployment-mismatch");
            }
            var start = entry?.Register(host, store) ?? timed!.Register(host, store);
            token.ThrowIfCancellationRequested();
            if (delivery is not null)
            {
                var selection = new ReservedSignal(delivery.Ordinal, delivery.VisitId, delivery.State, delivery.Signal,
                    delivery.InputDigest, entry == null ? null : new ReservedEntry(delivery.RunId, delivery.Operation));
                signal = new WorkflowCoreSignal(host, start, entry?.Definition ?? timed!.Definition,
                    delivery.Reference, selection, _plan);
                if (mode == Mode.Observe)
                {
                    var checkpoint = await signal.ObserveAsync();
                    checkpoint?.Verify(delivery);
                    await store.VerifyAsync();
                    return (null, checkpoint);
                }
                if (!await signal.StageAsync(CheckOwnerAsync))
                {
                    await store.VerifyAsync();
                    return default;
                }
            }
            else
            {
                if (mode == Mode.Observe)
                {
                    var confirmation = await start.ObserveAsync(initial!.Reference);
                    confirmation?.Verify(initial.Reference);
                    await store.VerifyAsync();
                    return (confirmation, null);
                }
                await WorkflowCoreSignal.DemandQueueAsync(host.PersistenceStore);
                if (mode == Mode.Prepare)
                {
                    await CheckOwnerAsync();
                    return default;
                }
            }

            // Never abandon a running poller on cancellation and release its session to another host.
            await CheckOwnerAsync();
            await host.StartAsync(default);
            try
            {
                await store.VerifyAsync();
                if (signal is null)
                {
                    await start.StartAsync(initial!.Reference);
                }
                else if (await signal.ObserveAsync() is null)
                {
                    throw new ReleaseFailure("signal-unconfirmed");
                }
            }
            finally
            {
                await host.StopAsync(default);
            }
            await store.VerifyAsync();
            return default;

            async Task CheckOwnerAsync()
            {
                await store.VerifyAsync();
                token.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is not ReleaseFailure)
        {
            // Native diagnostics can include connection details, event data or internal execution identifiers.
            throw new ReleaseFailure("provider-unavailable");
        }
    }

    private void Validate(StartRequest? start, SignalRequest? signal, DeploymentPin deployment)
    {
        if ((start?.Deployment ?? signal?.Deployment) != deployment)
        {
            throw new ReleaseFailure("executable-mismatch");
        }
        if (start is not null)
        {
            var graph = _plan?.Graph ?? _timed!.Graph;
            if (start.RunId == Guid.Empty || start.DeliveryId == Guid.Empty ||
                start.Context is null || start.Context.Occurrence == Guid.Empty ||
                string.IsNullOrWhiteSpace(start.Context.Correlation) || !Hex(start.Reference, 32) ||
                !Hex(start.InputDigest, 64) || start.Plan?.Digest != graph.Digest ||
                start.Plan.MachineDigest != graph.MachineDigest || start.Plan.Start != (_plan?.RequestState ?? graph.Start) ||
                start.Plan.ReleaseId != graph.ReleaseId || start.Plan.ReleaseVersion != graph.ReleaseVersion)
            {
                throw new ReleaseFailure("invalid-reference");
            }
        }
        else if (signal is null || signal.RunId == Guid.Empty || signal.DeliveryId == Guid.Empty ||
            !Hex(signal.Reference, 32) || !Hex(signal.VisitId, 64) || !Hex(signal.InputDigest, 64) ||
            string.IsNullOrWhiteSpace(signal.Correlation) || !Accepts(signal))
        {
            throw new ReleaseFailure("invalid-checkpoint");
        }
    }

    private bool Accepts(SignalRequest signal)
    {
        if (_timed != null)
        {
            return signal.Ordinal > 0 && !string.IsNullOrWhiteSpace(signal.Operation) &&
                signal.State != null && signal.Signal != null && _timed.Graph.States.TryGetValue(signal.State, out var state) &&
                state.Transitions.ContainsKey(signal.Signal);
        }
        return signal.Ordinal == 1 && signal.State == _plan!.RequestState && signal.Signal == _plan.Outcome &&
            signal.Operation == LocalEntryIntent.OperationId(_plan.Manifest.Reference.Scope, signal.RunId,
                signal.VisitId, _plan.RequestState, _plan.Descriptor);
    }

    private static bool Hex(string value, int length) => value?.Length == length && value.All(char.IsAsciiHexDigitLower);
}

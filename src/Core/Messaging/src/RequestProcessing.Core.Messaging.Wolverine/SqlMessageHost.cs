using System.Data;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using JasperFx;
using JasperFx.Resources;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.SqlServer;
using Wolverine.SqlServer.Transport;

namespace RequestProcessing.Core.Messaging.Wolverine;

/// <summary>Runs one isolated sender or one durable listener for a verified SQL deployment.</summary>
public sealed class SqlMessageHost : IAsyncDisposable
{
    private readonly SqlConnectionStringBuilder _settings;
    private readonly SqlConnection _lease;
    private readonly bool _producer;
    private readonly ConditionalWeakTable<SqlConnection, object> _issued = new();
    private readonly SemaphoreSlim _check = new(1);
    private IHost? _host;
    private int _closing;
    private int _relaying;

    private SqlMessageHost(SqlMessageRoute route, SqlConnectionStringBuilder settings, bool producer)
    {
        Route = route;
        _settings = settings;
        _producer = producer;
        _lease = new SqlConnection(new SqlConnectionStringBuilder(settings.ConnectionString) { Pooling = false }.ConnectionString);
    }

    /// <summary>Identifies the sole route installed in this host.</summary>
    internal SqlMessageRoute Route
    {
        get;
    }

    private string Storage => _producer ? Route.ProducerSchema : Route.ConsumerSchema;

    /// <summary>Provisions SQL envelope stores and any SQL queue. Provision external RabbitMQ queues separately.</summary>
    /// <param name="route">Approved deployment with fresh schemas.</param>
    /// <param name="setupConnection">Installation-only connection for Wolverine resources.</param>
    /// <param name="cancellationToken">Cancels resource provisioning.</param>
    /// <returns>Completion after Wolverine has provisioned both configurations.</returns>
    public static async Task SetupAsync(SqlMessageRoute route, string setupConnection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(route);
        var settings = SqlMessageRoute.Settings(setupConnection);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var producer in new[] { true, false })
        {
            await using var setup = new SqlMessageHost(route, settings, producer);
            using var application = setup.Build(true, null);
            await application.SetupResources(cancellationToken);
        }
    }

    /// <summary>Opens an exclusive sender without polling, background dispatch or runtime schema changes.</summary>
    /// <param name="route">Approved sender unit and SQL destination.</param>
    /// <param name="connection">Restricted sender credentials.</param>
    /// <param name="cancellationToken">Cancels startup.</param>
    /// <returns>The started host. Dispose it when staging or relay work ends.</returns>
    public static Task<SqlMessageHost> StartProducerAsync(SqlMessageRoute route, string connection,
        CancellationToken cancellationToken) => StartAsync(route, connection, null, cancellationToken);

    /// <summary>Starts exactly one consumer for the dedicated durable inbox.</summary>
    /// <param name="route">Approved intake deployment.</param>
    /// <param name="connection">Restricted listener credentials.</param>
    /// <param name="receive">Trusted receiver that returns only after verified business acceptance.</param>
    /// <param name="cancellationToken">Cancels startup.</param>
    /// <returns>The started listener. Dispose it to drain and release its session lock.</returns>
    public static Task<SqlMessageHost> StartConsumerAsync(SqlMessageRoute route, string connection,
        Func<DurableMessage, CancellationToken, Task> receive, CancellationToken cancellationToken) =>
        StartAsync(route, connection, receive ?? throw new ArgumentNullException(nameof(receive)), cancellationToken);

    private static async Task<SqlMessageHost> StartAsync(SqlMessageRoute route, string connection,
        Func<DurableMessage, CancellationToken, Task>? receive, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(route);
        var settings = SqlMessageRoute.Settings(connection);
        token.ThrowIfCancellationRequested();
        var worker = new SqlMessageHost(route, settings, receive == null);
        try
        {
            await worker._lease.OpenAsync(token);
            await route.VerifyAsync(worker._lease, settings, worker._producer, null, token);
            await worker.CheckOwnershipAsync(true, token);
            worker._host = worker.Build(false, receive);
            await worker._host.StartAsync(token);
            worker.Validate(worker.Runtime());
            return worker;
        }
        catch
        {
            await worker.DisposeAsync();
            throw;
        }
    }

    private IHost Build(bool setup, Func<DurableMessage, CancellationToken, Task>? receive) =>
        new HostBuilder().UseWolverine(options =>
        {
            options.ServiceName = Storage;
            options.CodeGeneration.TypeLoadMode = JasperFx.CodeGeneration.TypeLoadMode.Static;
            options.Discovery.DisableConventionalDiscovery();
            options.Policies.DisableConventionalLocalRouting();
            options.EnableAutomaticFailureAcks = false;
            options.Tracking.EnableMessageCausationTracking = true;
            options.UseSystemTextJsonForSerialization(json =>
            {
                json.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
                json.AllowDuplicateProperties = false;
            });
            options.RegisterMessageType(typeof(DurableMessage));
            options.Durability.Mode = _producer ? DurabilityMode.ServerlessWithOutbox : DurabilityMode.Solo;
            options.DisableAllExternalListeners = _producer;
            var creation = setup ? AutoCreate.CreateOnly : AutoCreate.None;
            options.AutoBuildMessageStorageOnStartup = creation;
            if (_producer)
            {
                // There is no inline flush to race. The host schedules the sole relay and controls its cadence.
                options.Durability.OutboxStaleTime = TimeSpan.Zero;
            }
            else
            {
                options.AddMessageHandler(new SqlMessageHandler(Route, async (message, token) =>
                {
                    await CheckOwnershipAsync(false, token);
                    Validate(Runtime());
                    await receive!(message, token);
                }));
            }
            if (Route.IsRabbit)
            {
                options.PersistMessagesWithSqlServer(_settings.ConnectionString, Storage);
                if (!setup)
                {
                    RabbitTransport.Configure(options, Route, _producer);
                }
                return;
            }

            options.UseSqlServerPersistenceAndTransport(_settings.ConnectionString, Storage, Route.QueueSchema);
            var transport = options.Transports.OfType<SqlServerTransport>().Single();
            transport.AutoProvision = setup;
            transport.AutoPurgeAllQueues = false;
            if (_producer)
            {
                options.PublishMessage<DurableMessage>().ToSqlServerQueue(Route.QueueName).UseDurableOutbox();
            }
            else
            {
                options.ListenToSqlServerQueue(Route.QueueName).UseDurableInbox();
            }
        }, ExtensionDiscovery.ManualOnly).Build();

    private void Validate(IWolverineRuntime runtime)
    {
        if (runtime.Options.AutoBuildMessageStorageOnStartup != AutoCreate.None ||
            runtime.Stores.HasAnyAncillaryStores() || runtime.Storage is not IMessageDatabase database ||
            database.SchemaName != Storage)
        {
            throw new InvalidOperationException("Unexpected SQL messaging deployment.");
        }
        if (Route.IsRabbit)
        {
            RabbitTransport.Verify(runtime.Options, Route, _producer);
        }
        else
        {
            var transport = runtime.Options.Transports.OfType<SqlServerTransport>().Single();
            if (transport.AutoProvision || transport.AutoPurgeAllQueues || transport.TransportSchemaName != Route.QueueSchema ||
                transport.MessageStorageSchemaName != Storage)
            {
                throw new InvalidOperationException("Unexpected SQL queue deployment.");
            }
        }
        if (_producer)
        {
            SqlMessageOutbox.CheckRoute(runtime, Route);
        }
        else if (!Route.IsRabbit && (runtime.Endpoints.EndpointFor(Route.Destination) is not SqlServerQueue
        { IsListener: true, Mode: EndpointMode.Durable } queue || queue.Name != Route.QueueName))
        {
            throw new InvalidOperationException("Expected one durable SQL listener.");
        }
    }

    private IWolverineRuntime Runtime()
    {
        ObjectDisposedException.ThrowIf(_closing != 0, this);
        return _host!.Services.GetRequiredService<IWolverineRuntime>();
    }

    private async Task CheckOwnershipAsync(bool acquire, CancellationToken token)
    {
        await _check.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(_closing != 0, this);
            using var command = _lease.CreateCommand();
            command.CommandText = acquire
                ? """
                  DECLARE @result int;
                  EXEC @result = sys.sp_getapplock @Resource=@resource, @LockMode='Exclusive',
                      @LockOwner='Session', @LockTimeout=0;
                  SELECT @result;
                  """
                : "SELECT CASE APPLOCK_MODE('public', @resource, 'Session') WHEN 'Exclusive' THEN 0 ELSE -1 END";
            command.Parameters.Add("@resource", SqlDbType.NVarChar, 255).Value = "rp.messaging." + Storage;
            if (await command.ExecuteScalarAsync(token) is not int result || result < 0)
            {
                throw new InvalidOperationException("SQL messaging role unavailable.");
            }
        }
        finally
        {
            _check.Release();
        }
    }

    private void RequireProducer()
    {
        ObjectDisposedException.ThrowIf(_closing != 0, this);
        if (!_producer || System.Transactions.Transaction.Current != null)
        {
            throw new InvalidOperationException("An independent SQL producer is required.");
        }
    }

    /// <summary>Issues a connection for business work and the outbox in a caller-controlled transaction.</summary>
    /// <param name="cancellationToken">Cancels opening the connection.</param>
    /// <returns>An open connection owned and disposed by the caller. Closing it invalidates its binding.</returns>
    public async Task<SqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        RequireProducer();
        await CheckOwnershipAsync(false, cancellationToken);
        var connection = new SqlConnection(_settings.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            _issued.Add(connection, new object());
            connection.StateChange += (_, change) =>
            {
                if (change.CurrentState != ConnectionState.Open)
                {
                    _issued.Remove(connection);
                }
            };
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Requires the producer's open connection with a live caller-owned SQL transaction.</summary>
    /// <param name="transaction">The transaction also used for the local business change.</param>
    /// <returns>An outbox valid only for this transaction. Roll back the transaction on staging failure.</returns>
    public IEnlistedOutbox Bind(SqlTransaction transaction)
    {
        CheckBinding(transaction);
        return new SqlMessageOutbox(this, transaction);
    }

    private SqlConnection CheckBinding(SqlTransaction transaction)
    {
        RequireProducer();
        ArgumentNullException.ThrowIfNull(transaction);
        if (transaction.Connection is not { State: ConnectionState.Open } connection || !_issued.TryGetValue(connection, out _))
        {
            throw new InvalidOperationException("Expected this producer's open transaction.");
        }
        return connection;
    }

    /// <summary>Confirms the lease, transaction identity and live deployment before staging.</summary>
    /// <param name="transaction">Current caller-owned transaction.</param>
    /// <param name="token">Staging cancellation.</param>
    /// <returns>The restricted sender runtime for this deployment.</returns>
    internal async Task<IWolverineRuntime> AuthorizeAsync(SqlTransaction transaction, CancellationToken token)
    {
        var connection = CheckBinding(transaction);
        await CheckOwnershipAsync(false, token);
        await Route.VerifyAsync(connection, _settings, true, transaction, token);
        return Runtime();
    }

    /// <summary>Runs one bounded pass across the dedicated producer's committed outbox.</summary>
    /// <param name="cancellationToken">Cancels the relay.</param>
    /// <returns>Number of sent envelopes, including zero for an idle pass.</returns>
    public async Task<int> RelayAsync(CancellationToken cancellationToken)
    {
        RequireProducer();
        if (Interlocked.CompareExchange(ref _relaying, 1, 0) != 0)
        {
            throw new InvalidOperationException("SQL relay is already running.");
        }
        try
        {
            return await RunPassAsync(cancellationToken);
        }
        finally
        {
            Volatile.Write(ref _relaying, 0);
        }
    }

    private async Task<int> RunPassAsync(CancellationToken cancellationToken)
    {
        await CheckOwnershipAsync(false, cancellationToken);
        Validate(Runtime());
        var report = await _host!.RunDurabilityPassAsync(TimeSpan.FromSeconds(30), cancellationToken);
        if (Route.IsRabbit && report.OutgoingFailed > 0)
        {
            throw new InvalidOperationException("RabbitMQ publish failed.");
        }
        if (report.TimedOut || report.FailedSteps != 0 || report.OutgoingFailed != 0 || report.OutgoingDeadLettered != 0 ||
            report.HasMoreWork || report.SkippedStores.Count != 0 || report.Stores is not [
            {
                Exception: null,
                Lock: DurabilityPassLockStatus.Acquired
            }] || report.ScheduledReleased != 0 || report.IncomingRecovered != 0)
        {
            throw new InvalidOperationException("SQL relay could not confirm an isolated pass.");
        }
        return report.OutgoingSent;
    }

    /// <summary>Stops processing before closing the dedicated non-pooled SQL lock session.</summary>
    /// <returns>Completion after disposing the host and releasing ownership.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0)
        {
            return;
        }
        try
        {
            using var host = _host;
            if (host != null)
            {
                await host.StopAsync(TimeSpan.FromSeconds(20));
            }
        }
        finally
        {
            await _lease.DisposeAsync();
        }
    }
}

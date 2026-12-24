using System.Data;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.SqlServer.Entries;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.SqlServer.Dispatch;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.SqlServer.Admissions;
using RequestProcessing.Core.Workflow.SqlServer.Placement;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.SqlServer.Signals;
using RequestProcessing.Core.Workflow.Events;
using RequestProcessing.Core.Workflow.SqlServer.Events;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Releases;

namespace RequestProcessing.Core.Workflow.SqlServer;

/// <summary>Composes an explicitly allocated SQL catalog, with no discovery or startup DDL.</summary>
public sealed class ReleaseCatalogRegistration
{
    private readonly string server;
    private readonly string database;
    private readonly string login;
    private readonly DbContextOptions<ReleaseCatalogDbContext> options;

    /// <summary>Checks the expected database against the allocated namespace and explicit credentials before access.</summary>
    /// <param name="prefix">Trusted deployment prefix ending in an underscore.</param>
    /// <param name="catalogNamespace">Reserved application namespace ending in an underscore.</param>
    /// <param name="runId">Exact 32-character lowercase allocation token.</param>
    /// <param name="expectedDatabase">Independently reserved database name.</param>
    /// <param name="connectionString">One scoped SQL principal from private configuration.</param>
    /// <param name="interceptors">Optional host instrumentation, including transaction fault probes.</param>
    public ReleaseCatalogRegistration(string prefix, string catalogNamespace, string runId, string expectedDatabase,
        string connectionString, params IInterceptor[] interceptors)
    {
        const string segment = @"\A[a-z][a-z0-9_]*_\z";
        if (!Regex.IsMatch(prefix, segment) || !Regex.IsMatch(catalogNamespace, segment) ||
            !Regex.IsMatch(runId, @"\A[0-9a-f]{32}\z") || expectedDatabase != prefix + catalogNamespace + runId ||
            expectedDatabase.Length > 128)
        {
            throw new ArgumentException("Invalid or conflicting catalog allocation.");
        }

        var settings = new SqlConnectionStringBuilder(connectionString);
        if (settings.InitialCatalog != expectedDatabase || string.IsNullOrWhiteSpace(settings.DataSource) ||
            string.IsNullOrWhiteSpace(settings.UserID) || settings.IntegratedSecurity || settings.AttachDBFilename.Length != 0 ||
            settings.FailoverPartner.Length != 0 || settings.PersistSecurityInfo ||
            (settings.Encrypt == SqlConnectionEncryptOption.Optional &&
                !settings.DataSource.StartsWith(@"np:\\.\pipe\LOCALDB#", StringComparison.OrdinalIgnoreCase) &&
                !Regex.IsMatch(settings.DataSource, @"\A\(localdb\)\\[a-zA-Z0-9_.-]+\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
        {
            throw new ArgumentException("Expected an explicit, scoped deployment connection.");
        }
        server = settings.DataSource;
        database = expectedDatabase;
        login = settings.UserID;
        settings.Enlist = false;
        settings.MultipleActiveResultSets = false;
        options = new DbContextOptionsBuilder<ReleaseCatalogDbContext>()
            .UseSqlServer(settings.ConnectionString, sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", ReleaseCatalogDbContext.Schema))
            .AddInterceptors(interceptors).Options;
    }

    private ReleaseCatalogRegistration(ReleaseCatalogRegistration original, LocalEntryProfile? profile, SqlWorkflowEvents? events,
        PlacementBinding? binding = null, VerifiedTimedPlan? timed = null)
    {
        server = original.server;
        Binding = binding ?? original.Binding;
        database = original.database;
        login = original.login;
        options = original.options;
        Timed = timed ?? original.Timed;
        if (Timed != null && (profile != null || Binding != null && Binding.Installation.Worker.Deployment != Timed.Deployment))
        {
            throw new ReleaseFailure("deployment-mismatch");
        }
        LocalEntry = profile;
        Events = events;
    }

    /// <summary>Gets the approved physical placement for this host composition.</summary>
    internal PlacementBinding? Binding
    {
        get;
    }

    /// <summary>Constrains dispatch, continuation and command operations to a checked installation.</summary>
    /// <param name="binding">Authenticated execution or delivery assignment for this catalog login.</param>
    /// <returns>An immutable registration retaining its local entry and event settings.</returns>
    public ReleaseCatalogRegistration WithPlacement(PlacementBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        SqlPlacementBinding.Check(binding, Binding, server, database, login);
        return new(this, LocalEntry, Events, binding);
    }

    /// <summary>Identifies the optional producer for this deployment.</summary>
    internal SqlWorkflowEvents? Events
    {
        get;
    }

    /// <summary>Installs event publication for the selected admission, start and terminal transitions.</summary>
    /// <param name="origin">Trusted catalog, tenant and placement behind the public producer.</param>
    /// <param name="authority">Checks permissions at publication.</param>
    /// <param name="subscriptions">Approved policies including every active generation.</param>
    /// <returns>A new registration retaining this allocation and its local entry profile.</returns>
    public ReleaseCatalogRegistration WithEvents(WorkflowEventSource origin, ISubscriptionAuthority authority,
        params WorkflowSubscription[] subscriptions) => new(this, LocalEntry, new(origin, authority, subscriptions));

    /// <summary>Gets the optional pinned timed task installation for this catalog.</summary>
    public VerifiedTimedPlan? Timed
    {
        get;
    }

    /// <summary>Installs one timed release without resolving a current route or changing other registrations.</summary>
    /// <param name="plan">Verified task with its independently pinned executable.</param>
    /// <returns>A registration for this historical installation and the existing physical allocation.</returns>
    public ReleaseCatalogRegistration WithTimed(VerifiedTimedPlan plan) =>
        plan?.Deployment == null ? throw new ReleaseFailure("unsupported-reader") : new(this, LocalEntry, Events, timed: plan);

    /// <summary>Identifies the installed local operation, absent on ordinary registrations.</summary>
    public LocalEntryProfile? LocalEntry
    {
        get;
    }

    /// <summary>Creates a separate registration that can verify the installed local deployment.</summary>
    /// <param name="profile">The independently pinned descriptor, manifest and executable.</param>
    /// <returns>A registration on the same allocation with explicit local entry authority.</returns>
    public ReleaseCatalogRegistration WithLocalEntry(LocalEntryProfile profile) =>
        profile?.Deployment == null ? throw new ReleaseFailure("unsupported-reader") : new(this, profile, Events);

    /// <summary>Creates the guarded operation store for the installed deployment.</summary>
    /// <returns>Local intent, authorization and recovery operations.</returns>
    public IEntryAttemptStore EntryStore() =>
        LocalEntry == null ? throw new ReleaseFailure("unsupported-reader") : new SqlEntryStore(this);

    /// <summary>Composes a publisher and exact reader with the offline compiler.</summary>
    /// <param name="clock">Trusted publication clock.</param>
    /// <returns>Neutral operations on this allocation.</returns>
    public DurableReleaseCatalog Catalog(TimeProvider clock) => new(new SqlReleaseStore(this), new WorkflowCompiler(), clock);

    /// <summary>Creates an authoring coordinator with host authority and guarded catalog transactions.</summary>
    /// <param name="authority">Trusted authorizer and verifier of external archive coverage.</param>
    /// <param name="clock">Clock used for publication provenance.</param>
    /// <returns>A coordinator for draft history, reviewed publication and lifecycle changes.</returns>
    public ReleaseAuthoring Authoring(IAuthoringAuthority authority, TimeProvider clock) =>
        new(new SqlReleaseAuthoring(this, authority), authority, clock);

    /// <summary>Uses this allocation for both target verification and selection.</summary>
    /// <param name="key">Trusted route address.</param>
    /// <param name="clock">Trusted selection clock.</param>
    /// <returns>Neutral route operations.</returns>
    public DurableReleaseRoute Route(ReleaseRouteKey key, TimeProvider clock) =>
        new(key, Catalog(clock), new SqlRouteSelectionStore(this), clock, LocalEntry, Timed);

    /// <summary>Composes a trusted admission boundary on this catalog without contacting a provider.</summary>
    /// <param name="authority">Host authentication, live permission and route selection policy.</param>
    /// <param name="clock">Trusted UTC clock for acceptance.</param>
    /// <param name="resolver">Optional trusted resolver subject to independent local verification.</param>
    /// <returns>A directory client bound to this exact allocation.</returns>
    public DurableCaseAdmission Admissions(IAdmissionAuthority authority, TimeProvider clock, IPlacementResolver? resolver = null)
    {
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(clock);
        var store = new SqlCaseAdmissionStore(this, clock);
        return new(authority, store, store, key => Route(key, clock), new SqlPlacementReader(this), resolver);
    }

    /// <summary>Creates a fenced store for trusted workers on the same catalog as admission.</summary>
    /// <returns>Scoped lease and evidence operations without a provider connection.</returns>
    public IStartDispatchStore DispatchStore() => new SqlStartDispatchStore(this);

    /// <summary>Composes an installed worker with the catalog's original admission and release readers.</summary>
    /// <typeparam name="T">Type declared by the admitted Start schema.</typeparam>
    /// <param name="worker">Trusted scope, placement, deployment and lease settings.</param>
    /// <param name="input">Historical Start reader.</param>
    /// <param name="provider">Installed provider for the exact deployment.</param>
    /// <param name="observe">Optional best-effort diagnostic sink.</param>
    /// <returns>A coordinator that can issue one start or reconcile an existing authorization.</returns>
    public DurableStartDispatch<T> Dispatch<T>(StartWorker worker, WorkflowDataContract<T> input,
        IStartProvider provider, Action<StartObservation>? observe = null) =>
        new(worker, DispatchStore(), Catalog(TimeProvider.System), input, provider, observe, LocalEntry, Timed);

    /// <summary>Composes an ordered signal inbox and fenced delivery store on the admission catalog.</summary>
    /// <returns>Scoped operations without a provider connection.</returns>
    public ISignalStore SignalStore() => Timed == null ? new SqlSignalStore(this) : throw new ReleaseFailure("unsupported-reader");

    /// <summary>Registers a protected operation for an admitted run using deployment-only privileges.</summary>
    /// <param name="wait">Trusted historical association for this operation.</param>
    /// <param name="parkingLifetime">Positive lifetime of early results up to one day.</param>
    /// <param name="cancellationToken">Cancels before commit.</param>
    /// <returns>Completion after verifying an existing association or committing a new one.</returns>
    public Task RegisterSignalWaitAsync(SignalWaitSpec wait, TimeSpan parkingLifetime, CancellationToken cancellationToken = default) =>
        new SqlSignalStore(this).RegisterAsync(wait, parkingLifetime, cancellationToken);

    /// <summary>Opens and checks one connection before deployment or a runtime transaction.</summary>
    /// <param name="cancellationToken">Cancels connection and identity checks.</param>
    /// <returns>An open context owned by the caller. Only the deployment host runs migrations.</returns>
    public Task<ReleaseCatalogDbContext> OpenAsync(CancellationToken cancellationToken = default) =>
        OpenAsync(null, cancellationToken);

    private async Task<ReleaseCatalogDbContext> OpenAsync(SqlConnection? sender, CancellationToken cancellationToken)
    {
        var context = new ReleaseCatalogDbContext(options);
        try
        {
            if (sender != null)
            {
                var expected = context.Database.GetDbConnection();
                if (sender.State != ConnectionState.Open || sender.Database != database ||
                    !string.Equals(sender.DataSource, expected.DataSource, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ReleaseFailure("allocation-mismatch");
                }
                context.Database.SetDbConnection(sender, contextOwnsConnection: false);
            }
            await context.Database.OpenConnectionAsync(cancellationToken);
            await using var command = context.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT DB_NAME(), ORIGINAL_LOGIN(), IS_SRVROLEMEMBER('sysadmin'), IS_MEMBER('db_owner')";
            await using var row = await command.ExecuteReaderAsync(cancellationToken);
            if (!await row.ReadAsync(cancellationToken) || row.GetString(0) != database || row.GetString(1) != login ||
                row.GetInt32(2) != 0 || row.GetInt32(3) != 0)
            {
                throw new ReleaseFailure("allocation-mismatch");
            }
            Binding?.Installation.Catalog.Demand(context.Database.GetDbConnection().DataSource, row.GetString(0), row.GetString(1));
            return context;
        }
        catch
        {
            await context.DisposeAsync();
            throw;
        }
    }

    /// <summary>Runs a guarded operation with shared head protection through the transaction boundary.</summary>
    /// <typeparam name="T">Result verified by the operation.</typeparam>
    /// <param name="operation">Local catalog work with no external effects.</param>
    /// <param name="cancellationToken">Cancels before commit.</param>
    /// <returns>Result after the guarded transaction commits.</returns>
    internal Task<T> ExecuteGuardedAsync<T>(Func<ReleaseCatalogDbContext, Task<T>> operation, CancellationToken cancellationToken) =>
        ExecuteAsync(operation, cancellationToken, inspection: true);

    /// <summary>Retries only known rollbacks on a fresh connection. Lost commit acknowledgements require caller reconciliation.</summary>
    /// <typeparam name="T">Neutral operation result.</typeparam>
    /// <param name="operation">Database work inside one transaction.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <param name="inspection">Use a stable read for a multi-query snapshot.</param>
    /// <param name="sender">An already open sender-owned connection for a single serializable dispatch attempt.</param>
    /// <returns>The committed result.</returns>
    internal async Task<T> ExecuteAsync<T>(Func<ReleaseCatalogDbContext, Task<T>> operation,
        CancellationToken cancellationToken, bool inspection = false, SqlConnection? sender = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            var committing = false;
            try
            {
                await using var db = await OpenAsync(sender, cancellationToken);
                await using var tx = await db.Database.BeginTransactionAsync(
                    inspection || sender != null ? IsolationLevel.Serializable : IsolationLevel.ReadCommitted, cancellationToken);
                var result = await operation(db);
                cancellationToken.ThrowIfCancellationRequested();
                committing = true;
                await tx.CommitAsync(CancellationToken.None);
                return result;
            }
            catch (Exception error) when (sender == null && !committing && attempt < 3 &&
                (error is DbUpdateConcurrencyException || error.GetBaseException() is SqlException { Number: 2601 or 2627 or 1205 }))
            {
                // A concurrent winner may own either key. Re-read both before deciding the outcome.
                await Task.Delay(10 * (attempt + 1), cancellationToken);
            }
            catch (Exception error) when (error is SqlException or DbUpdateException or InvalidOperationException or IOException or TimeoutException)
            {
                throw new ReleaseFailure(committing ? "commit-uncertain" : "storage-unavailable");
            }
        }
    }
}

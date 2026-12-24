using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Placement;

/// <summary>Names the resources a host expressly permits different placement groups to share.</summary>
[Flags]
public enum PlacementSharing
{
    /// <summary>Reserve the installation for one group generation.</summary>
    None = 0,
    /// <summary>Allow a common neutral SQL store.</summary>
    Catalog = 1,
    /// <summary>Allow a common engine database and its single lock domain.</summary>
    Native = 2,
    /// <summary>Share execution worker capacity.</summary>
    Execution = 4,
    /// <summary>Share delivery worker capacity.</summary>
    Delivery = 8,
    /// <summary>Share command and result routes in one catalog trust boundary.</summary>
    Queues = 16,
    /// <summary>Authorize sharing of all five resource classes.</summary>
    All = Catalog | Native | Execution | Delivery | Queues
}

/// <summary>Identifies the original admission without exposing storage or routing settings.</summary>
/// <param name="Scope">Authorized environment and catalog.</param>
/// <param name="Placement">Checked group and generation.</param>
/// <param name="ConfigurationDigest">Historical activation identity.</param>
/// <param name="Tenant">Original tenant partition.</param>
/// <param name="Workload">Original workload qualifier.</param>
public sealed record PlacementOrigin(ReleaseScope Scope, PlacementRef Placement, string ConfigurationDigest,
    string? Tenant, string? Workload)
{
    /// <summary>Recomputes the stable historical start reference independently of the physical installation.</summary>
    /// <param name="runId">Original admitted workflow run.</param>
    /// <param name="occurrence">Occurrence from the original start claim.</param>
    /// <returns>The first 128 bits of the versioned start digest.</returns>
    public string ProviderReference(Guid runId, Guid occurrence) =>
        WorkflowDataCodec.DescriptorDigest(new Dictionary<string, object?>
        {
            ["format"] = "workflow-start/1",
            ["environment"] = Scope.Environment,
            ["catalog"] = Scope.Catalog,
            ["group"] = Placement.GroupId,
            ["generation"] = Placement.Generation,
            ["configuration"] = ConfigurationDigest,
            ["run"] = runId.ToString("N"),
            ["occurrence"] = occurrence.ToString("N")
        })[..32];

    /// <summary>Copies only verified admission and original dispatch coordinates.</summary>
    /// <param name="start">Checked admission with retained start context.</param>
    /// <returns>The logical origin for execution and recovery.</returns>
    public static PlacementOrigin From(StartClaim start) =>
        new(start.Admission.Identity.Scope, start.Admission.Binding.Placement, start.Admission.Selection.Metadata.Digest,
            start.Context.Tenant, start.Context.Workload);
}

/// <summary>Identifies an installed database role in private host configuration. Never serialize it into a workflow.</summary>
/// <param name="Server">Exact host-approved server address.</param>
/// <param name="Database">Expected physical database.</param>
/// <param name="Principal">Expected restricted login.</param>
public sealed record PlacementStore(string Server, string Database, string Principal)
{
    /// <summary>Suppresses physical coordinates in ordinary diagnostic output.</summary>
    public override string ToString() => "Private placement store";

    /// <summary>Rejects substitutions even when the other deployment is operational.</summary>
    /// <param name="server">Selected server from the installed connection.</param>
    /// <param name="database">Database selected for this role.</param>
    /// <param name="principal">Restricted identity from the installed connection.</param>
    public void Demand(string server, string database, string principal)
    {
        if (Server != server || Database != database || Principal != principal)
        {
            throw new ReleaseFailure("placement-mismatch");
        }
    }
}

/// <summary>Describes a trusted historical host installation without any connection secret.</summary>
/// <param name="Worker">Exact workflow deployment, selection and logical placement.</param>
/// <param name="Tenant">Permitted tenant, including absence.</param>
/// <param name="Workload">Permitted workload, including absence.</param>
/// <param name="ExecutionWorker">Authenticated execution pool.</param>
/// <param name="DeliveryWorker">Authenticated delivery pool.</param>
/// <param name="Catalog">Neutral dispatch and staging role.</param>
/// <param name="Native">Engine role in the same or a separate store.</param>
/// <param name="CommandScope">Installed command transport namespace.</param>
/// <param name="ResultScope">Installed return transport namespace.</param>
/// <param name="Sharing">Resource classes permitted to overlap other groups.</param>
public sealed record PlacementInstallation(StartWorker Worker, string? Tenant, string? Workload, string ExecutionWorker,
    string DeliveryWorker, PlacementStore Catalog, PlacementStore Native, string CommandScope, string ResultScope,
    PlacementSharing Sharing = PlacementSharing.None)
{
    /// <summary>Suppresses private settings in ordinary diagnostics.</summary>
    public override string ToString() => "Private placement installation";

    /// <summary>Gets the logical key used to recover this installation.</summary>
    internal PlacementOrigin Origin => new(Worker.Scope, Worker.Placement, Worker.ConfigurationDigest, Tenant, Workload);
}

/// <summary>Identifies the execution binding installed in a physical workflow provider.</summary>
public interface IPlacementProvider
{
    /// <summary>Gets the current role binding, absent in an unpartitioned direct composition.</summary>
    PlacementBinding? Binding
    {
        get;
    }
}

/// <summary>Represents one role selected by the trusted installation registry for a supervised worker.</summary>
public sealed class PlacementBinding
{
    /// <summary>Issued only after exact resolution by the installation registry.</summary>
    internal PlacementBinding(PlacementInstallation installation, bool execution)
    {
        Installation = installation;
        IsExecution = execution;
    }

    /// <summary>Rejects an unbound or differently bound participant before any lease or scheduled repair.</summary>
    internal static void CheckPair(object store, object provider, StartWorker worker)
    {
        var source = (store as IPlacementProvider)?.Binding;
        var native = (provider as IPlacementProvider)?.Binding;
        if (source?.Installation != native?.Installation)
        {
            throw new ReleaseFailure("placement-mismatch");
        }
        source?.Demand(worker, true);
        native?.Demand(worker, true);
    }

    /// <summary>Gets the original private installation.</summary>
    public PlacementInstallation Installation
    {
        get;
    }

    /// <summary>Identifies an execution worker as distinct from a message delivery worker.</summary>
    public bool IsExecution
    {
        get;
    }

    /// <summary>Gets the authenticated worker identity selected by the host.</summary>
    public string WorkerId => IsExecution ? Installation.ExecutionWorker : Installation.DeliveryWorker;

    /// <summary>Requires the original immutable workload and deployment under the specified worker role.</summary>
    /// <param name="origin">Checked logical evidence from the admitted operation.</param>
    /// <param name="deployment">Installed version of the workflow.</param>
    /// <param name="execution">True for native activity, false for delivery.</param>
    public void Demand(PlacementOrigin? origin, DeploymentPin deployment, bool execution)
    {
        if (execution != IsExecution || Installation.Origin != origin || Installation.Worker.Deployment != deployment)
        {
            throw new ReleaseFailure("placement-mismatch");
        }
    }

    /// <summary>Checks the selected worker without replacing the original admission evidence.</summary>
    /// <param name="worker">Trusted processor assignment.</param>
    /// <param name="execution">Required role.</param>
    public void Demand(StartWorker worker, bool execution)
    {
        ArgumentNullException.ThrowIfNull(worker);
        Demand(new PlacementOrigin(worker.Scope, worker.Placement, worker.ConfigurationDigest,
            Installation.Tenant, Installation.Workload), worker.Deployment, execution);
    }
}

/// <summary>Freezes an explicit set of historical installations before any connection or worker is opened.</summary>
public sealed class PlacementRegistry
{
    private readonly Dictionary<PlacementOrigin, PlacementInstallation> installations = [];

    /// <summary>Rejects duplicate assignments, role collisions and unapproved resource sharing.</summary>
    /// <param name="installations">All placements including generations still draining in this host.</param>
    public PlacementRegistry(params PlacementInstallation[] installations)
    {
        if (installations is not { Length: > 0 })
        {
            throw Invalid();
        }
        foreach (var item in installations)
        {
            Validate(item);
            foreach (var previous in this.installations.Values)
            {
                Compare(previous, item);
            }
            if (!this.installations.TryAdd(item.Origin, item))
            {
                throw Invalid();
            }
        }
    }

    /// <summary>Finds the installed execution role with no fallback to a different workload or generation.</summary>
    /// <param name="worker">Original worker pin.</param>
    /// <param name="workerId">Host-authenticated pool.</param>
    /// <param name="tenant">Exact tenant partition.</param>
    /// <param name="workload">Exact workload qualifier.</param>
    /// <returns>The permitted execution binding.</returns>
    public PlacementBinding Execution(StartWorker worker, string workerId, string? tenant, string? workload) =>
        Resolve(worker, workerId, tenant, workload, true);

    /// <summary>Finds the independently installed delivery role.</summary>
    /// <param name="worker">Original worker pin.</param>
    /// <param name="workerId">Host-authenticated pool.</param>
    /// <param name="tenant">Exact tenant partition.</param>
    /// <param name="workload">Exact workload qualifier.</param>
    /// <returns>The permitted delivery binding.</returns>
    public PlacementBinding Delivery(StartWorker worker, string workerId, string? tenant, string? workload) =>
        Resolve(worker, workerId, tenant, workload, false);

    private PlacementBinding Resolve(StartWorker worker, string id, string? tenant, string? workload, bool execution)
    {
        ArgumentNullException.ThrowIfNull(worker);
        var key = new PlacementOrigin(worker.Scope, worker.Placement, worker.ConfigurationDigest, tenant, workload);
        if (!installations.TryGetValue(key, out var match) || match.Worker.Deployment != worker.Deployment ||
            id != (execution ? match.ExecutionWorker : match.DeliveryWorker))
        {
            throw new ReleaseFailure("placement-mismatch");
        }
        return new PlacementBinding(match, execution);
    }

    private static void Validate(PlacementInstallation item)
    {
        if (item is not { Worker: { Scope: not null, Placement: not null, Deployment: not null } } ||
            item.Worker.ConfigurationDigest is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigitLower) ||
            item.Worker.Lease <= TimeSpan.Zero || item.Worker.Lease > TimeSpan.FromHours(1) ||
            (item.Sharing & ~PlacementSharing.All) != 0 || Same(item.ExecutionWorker, item.DeliveryWorker) ||
            Same(item.CommandScope, item.ResultScope))
        {
            throw Invalid();
        }
        try
        {
            item.Worker.Deployment.Validate();
            var manifest = item.Worker.Deployment.Manifest;
            _ = new CapabilityRef(manifest.Id, manifest.Version, manifest.Digest);
        }
        catch (BindingFailure)
        {
            throw Invalid();
        }
        if (item.Worker.Deployment.Manifest.Scope != item.Worker.Scope)
        {
            throw Invalid();
        }
        foreach (var id in new[] { item.ExecutionWorker, item.DeliveryWorker, item.CommandScope, item.ResultScope })
        {
            ReleaseScope.Coordinate(id);
        }
        if (item.Tenant != null)
        {
            ReleaseScope.Coordinate(item.Tenant);
        }
        if (item.Workload != null)
        {
            ReleaseScope.Coordinate(item.Workload);
        }
        foreach (var store in new[] { item.Catalog, item.Native })
        {
            if (store == null || new[] { store.Server, store.Database, store.Principal }.Any(s =>
                string.IsNullOrWhiteSpace(s) || s.Length > 256 || s != s.Trim() ||
                s.Any(ch => char.IsControl(ch) || ch is ';' or '=')))
            {
                throw Invalid();
            }
        }
        if (SameLogin(item.Catalog, item.Native))
        {
            throw Invalid();
        }
    }

    private static void Compare(PlacementInstallation a, PlacementInstallation b)
    {
        bool sameGroup = a.Worker.Scope == b.Worker.Scope && a.Worker.Placement == b.Worker.Placement;
        if (sameGroup)
        {
            if (a.Catalog != b.Catalog || a.Native != b.Native || a.CommandScope != b.CommandScope ||
                a.ResultScope != b.ResultScope || a.ExecutionWorker != b.ExecutionWorker ||
                a.DeliveryWorker != b.DeliveryWorker || a.Sharing != b.Sharing)
            {
                throw Invalid();
            }
            return;
        }
        var allowed = a.Worker.Scope.Environment == b.Worker.Scope.Environment ? a.Sharing & b.Sharing : PlacementSharing.None;
        bool catalog = Overlap(a.Catalog, b.Catalog);
        bool native = Overlap(a.Native, b.Native);
        bool command = Same(a.CommandScope, b.CommandScope);
        bool result = Same(a.ResultScope, b.ResultScope);
        if (catalog && !allowed.HasFlag(PlacementSharing.Catalog) ||
            native && !allowed.HasFlag(PlacementSharing.Native) ||
            SameLogin(a.Catalog, b.Native) || SameLogin(a.Native, b.Catalog) ||
            !catalog && SameLogin(a.Catalog, b.Catalog) || !native && SameLogin(a.Native, b.Native) ||
            !catalog && !native && (Overlap(a.Catalog, b.Native) || Overlap(b.Catalog, a.Native)) ||
            Same(a.ExecutionWorker, b.ExecutionWorker) && !allowed.HasFlag(PlacementSharing.Execution) ||
            Same(a.DeliveryWorker, b.DeliveryWorker) && !allowed.HasFlag(PlacementSharing.Delivery) ||
            Same(a.ExecutionWorker, b.DeliveryWorker) || Same(a.DeliveryWorker, b.ExecutionWorker) ||
            Same(a.CommandScope, b.ResultScope) || Same(a.ResultScope, b.CommandScope) ||
            (command || result) && (!catalog || !allowed.HasFlag(PlacementSharing.Queues)))
        {
            throw Invalid();
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool SameLogin(PlacementStore a, PlacementStore b) => Same(a.Server, b.Server) && Same(a.Principal, b.Principal);
    private static bool Overlap(PlacementStore a, PlacementStore b) => Same(a.Server, b.Server) && Same(a.Database, b.Database);
    private static ArgumentException Invalid() => new("Conflicting or invalid workflow installation.");
}

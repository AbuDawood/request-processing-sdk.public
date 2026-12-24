using System.Text.Json;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Capabilities;

/// <summary>Identifies an exact host manifest independently of the release and executable artifact.</summary>
/// <param name="Scope">Owning environment and catalog.</param>
/// <param name="Id">Host-assigned manifest name.</param>
/// <param name="Version">Exact manifest revision.</param>
/// <param name="Digest">Lowercase SHA-256 of the canonical manifest bytes.</param>
public sealed record HostManifestRef(ReleaseScope Scope, string Id, int Version, string Digest);

/// <summary>Contains only portable identities and immutable links that passed the complete binding check.</summary>
public sealed class HostManifest
{
    private readonly byte[] _bytes;

    /// <summary>Names the canonical format retained with the original host metadata.</summary>
    public const string Format = "workflow-host-manifest/1";

    /// <summary>Detaches the verified metadata from all local typed readers and services.</summary>
    /// <param name="plan">Complete, validated slot selection.</param>
    /// <param name="publicationOnly">Whether the installed binding is restricted to historical publication.</param>
    internal HostManifest(BindingPlan plan, bool publicationOnly)
    {
        Route = plan.Selection.Route;
        Target = plan.Selection.Target;
        Profile = plan.Profile.Reference;
        Selection = plan.Selection.Reference;
        Slots = plan.Links;
        _bytes = ManifestEncoding.Encode(plan, publicationOnly);
        Reference = new(Route.Scope, plan.Id, plan.Version, WorkflowDataCodec.Hash(_bytes));
    }

    /// <summary>Provides the pin needed for historical verification.</summary>
    public HostManifestRef Reference
    {
        get;
    }

    /// <summary>Identifies the single authorized route.</summary>
    public ReleaseRouteKey Route
    {
        get;
    }

    /// <summary>Identifies the release named in the selection rule.</summary>
    public ReleaseKey Target
    {
        get;
    }

    /// <summary>Identifies the exact permission set.</summary>
    public CapabilityRef Profile
    {
        get;
    }

    /// <summary>Identifies the exact routing rule.</summary>
    public CapabilityRef Selection
    {
        get;
    }

    /// <summary>Indexes the selected implementations and their approved parameters.</summary>
    public IReadOnlyDictionary<string, SlotLink> Slots
    {
        get;
    }

    /// <summary>Exports the portable canonical descriptor including contract and schema references.</summary>
    /// <returns>A detached UTF-8 document without a byte order mark.</returns>
    public byte[] Encode() => _bytes.ToArray();

    /// <summary>Checks the full historical pin before a service or release can be selected.</summary>
    /// <param name="expected">Expected scoped revision and digest.</param>
    internal void Verify(HostManifestRef expected)
    {
        if (Reference != expected)
        {
            throw new BindingFailure("manifest-mismatch", "/manifest");
        }
    }
}

/// <summary>Encodes only explicit, validated ASCII metadata and exact positive integers.</summary>
internal static class ManifestEncoding
{
    // Fixed fields below are in ordinal order. Dynamic maps use the same ordering at every depth.
    private static object Map<T>(IReadOnlyDictionary<string, T> entries, Func<string, T, object> encode)
    {
        var result = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (var (name, item) in entries)
        {
            result.Add(name, encode(name, item));
        }
        return result;
    }

    private static object Pin(CapabilityRef key) => new { digest = key.Digest, id = key.Id, version = key.Version };

    private static object Schema(WorkflowDataContract schema) => new
    {
        digest = schema.Digest,
        id = schema.Id,
        role = schema.Role.ToString(),
        version = schema.Version
    };

    private static object Scope(ReleaseRouteKey key) =>
        new
        {
            catalog = key.Scope.Catalog,
            environment = key.Scope.Environment
        };

    private static object Route(ReleaseRouteKey key) =>
        new
        {
            coordinate = key.Coordinate,
            purpose = key.Purpose,
            variant = key.Variant
        };

    private static object Outcomes(ServiceContract contract) =>
        Map(contract.Outcomes, (_, value) => Schema(value));

    private static object Parameters(SlotLink link) => Map(link.Parameters, (_, value) => Pin(value));

    private static string Digest(object descriptor) => WorkflowDataCodec.Hash(JsonSerializer.SerializeToUtf8Bytes(descriptor));

    /// <summary>Hashes the operation and all portable input and result identities.</summary>
    /// <param name="id">Contract name.</param>
    /// <param name="version">Contract revision.</param>
    /// <param name="contract">Validated schema and mode declarations.</param>
    /// <returns>The exact operation contract reference.</returns>
    internal static CapabilityRef Contract(string id, int version, ServiceContract contract) =>
        new(id, version, Digest(new
        {
            id,
            input = Schema(contract.Input),
            mode = contract.Mode,
            outcomes = Outcomes(contract),
            version
        }));

    /// <summary>Hashes every trusted approval together with its owning route.</summary>
    /// <param name="id">Profile name.</param>
    /// <param name="version">Profile revision.</param>
    /// <param name="profile">Complete host permission set.</param>
    /// <returns>The exact trusted profile reference.</returns>
    internal static CapabilityRef Profile(string id, int version, BindingProfile profile) =>
        new(id, version, Digest(new
        {
            approvals = Map(profile.Approvals, (_, approval) => new
            {
                binding = Pin(approval.Allowed.Binding),
                contract = Pin(approval.Contract.Reference),
                parameters = Parameters(approval.Allowed)
            }),
            id,
            route = Route(profile.Route),
            scope = Scope(profile.Route),
            version
        }));

    /// <summary>Hashes one independently versioned route rule and its release key.</summary>
    /// <param name="id">Rule name.</param>
    /// <param name="version">Rule revision.</param>
    /// <param name="rule">Trusted target and required profile.</param>
    /// <returns>The exact selection rule reference.</returns>
    internal static CapabilityRef Selection(string id, int version, SelectionRule rule) =>
        new(id, version, Digest(new
        {
            id,
            profile = Pin(rule.Profile),
            route = Route(rule.Route),
            scope = Scope(rule.Route),
            target = new
            {
                id = rule.Target.Id,
                version = rule.Target.Version
            },
            version
        }));

    /// <summary>Encodes validated links without including the manifest digest itself.</summary>
    /// <param name="plan">Trusted rules and verified implementation selections.</param>
    /// <param name="publicationOnly">Separates non-executable entry evidence from ordinary scoped registrations.</param>
    /// <returns>Canonical UTF-8 bytes in version-one order.</returns>
    internal static byte[] Encode(BindingPlan plan, bool publicationOnly) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        format = publicationOnly ? "workflow-entry-manifest/1" : HostManifest.Format,
        id = plan.Id,
        profile = Pin(plan.Profile.Reference),
        route = Route(plan.Selection.Route),
        scope = Scope(plan.Selection.Route),
        selection = Pin(plan.Selection.Reference),
        slots = Map(plan.Links, (slot, link) =>
        {
            var contract = plan.Required[slot];
            return new
            {
                binding = Pin(link.Binding),
                contract = Pin(contract.Reference),
                input = Schema(contract.Input),
                mode = contract.Mode,
                outcomes = Outcomes(contract),
                parameters = Parameters(link)
            };
        }),
        version = plan.Version
    });
}

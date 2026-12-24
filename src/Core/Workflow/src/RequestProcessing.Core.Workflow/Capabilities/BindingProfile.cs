using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Capabilities;

/// <summary>Names one exact service and the policy references proposed for a slot.</summary>
public sealed class SlotLink
{
    /// <summary>Copies the supplied parameters without granting permission to use the service.</summary>
    /// <param name="slot">Machine-local slot name.</param>
    /// <param name="binding">Exact implementation identity.</param>
    /// <param name="parameters">Named immutable policy references, empty for a parameterless slot.</param>
    public SlotLink(string slot, CapabilityRef binding, IEnumerable<KeyValuePair<string, CapabilityRef>> parameters)
    {
        Slot = CapabilityRef.Name(slot);
        Binding = binding ?? throw new BindingFailure("missing-binding", "/slots");
        Parameters = CapabilityRef.Index(parameters, "/parameters");
    }

    /// <summary>Identifies the required operation within a machine.</summary>
    public string Slot
    {
        get;
    }

    /// <summary>Specifies the versioned implementation.</summary>
    public CapabilityRef Binding
    {
        get;
    }

    /// <summary>Identifies exact proposed policies by parameter name.</summary>
    public IReadOnlyDictionary<string, CapabilityRef> Parameters
    {
        get;
    }
}

/// <summary>Associates a trusted contract with the permitted implementation and parameters for its slot.</summary>
/// <param name="Contract">Authorized operation.</param>
/// <param name="Allowed">Only binding and policy set approved for this slot.</param>
public sealed record SlotApproval(ServiceContract Contract, SlotLink Allowed);

/// <summary>Freezes host permissions independently of the publisher's links.</summary>
public sealed class BindingProfile
{
    /// <summary>Validates and fingerprints a trusted complete set of permissions.</summary>
    /// <param name="id">Profile name.</param>
    /// <param name="version">Exact profile revision.</param>
    /// <param name="route">Only route authorized by the profile.</param>
    /// <param name="approvals">One exact approval per enabled slot.</param>
    public BindingProfile(string id, int version, ReleaseRouteKey route, IEnumerable<SlotApproval> approvals)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(approvals);
        Route = route;
        Approvals = CapabilityRef.Index(approvals.Select(a =>
            a is { Contract: not null, Allowed: not null } ? KeyValuePair.Create(a.Allowed.Slot, a)
                : throw new BindingFailure("invalid-entry", "/approvals")), "/approvals");
        Reference = ManifestEncoding.Profile(CapabilityRef.Name(id), CapabilityRef.Revision(version), this);
    }

    /// <summary>Identifies the exact permission set.</summary>
    public CapabilityRef Reference
    {
        get;
    }

    /// <summary>Names the trusted route and scope.</summary>
    public ReleaseRouteKey Route
    {
        get;
    }

    /// <summary>Indexes approved links by slot without exposing a mutable collection.</summary>
    public IReadOnlyDictionary<string, SlotApproval> Approvals
    {
        get;
    }
}

/// <summary>Captures one exact route-to-release rule owned by the host.</summary>
public sealed class SelectionRule
{
    /// <summary>Freezes the route, target and authorized profile independently of the current route generation.</summary>
    /// <param name="id">Selection rule name.</param>
    /// <param name="version">Exact rule revision.</param>
    /// <param name="route">Approved host route.</param>
    /// <param name="target">Exact release key, separate from its compiler digest.</param>
    /// <param name="profile">Only profile permitted by the rule.</param>
    public SelectionRule(string id, int version, ReleaseRouteKey route, ReleaseKey target, CapabilityRef profile)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(profile);
        Route = route;
        Target = new ReleaseKey(CapabilityRef.Name(target.Id), CapabilityRef.Revision(target.Version));
        Profile = profile;
        Reference = ManifestEncoding.Selection(CapabilityRef.Name(id), CapabilityRef.Revision(version), this);
    }

    /// <summary>Identifies the exact rule content.</summary>
    public CapabilityRef Reference
    {
        get;
    }

    /// <summary>Names the route selected by this rule.</summary>
    public ReleaseRouteKey Route
    {
        get;
    }

    /// <summary>Identifies the intended release.</summary>
    public ReleaseKey Target
    {
        get;
    }

    /// <summary>Identifies the required trusted profile.</summary>
    public CapabilityRef Profile
    {
        get;
    }
}

/// <summary>Combines separately obtained host policy, required contracts and proposed links for validation.</summary>
public sealed class BindingPlan
{
    /// <summary>Snapshots candidate metadata, preserving the distinction between requirements and supplied links.</summary>
    /// <param name="id">Host-assigned manifest name.</param>
    /// <param name="version">Exact manifest revision.</param>
    /// <param name="profile">Trusted permissions for the host route.</param>
    /// <param name="selection">Independent host rule selecting the intended release and profile.</param>
    /// <param name="required">All enabled slot contracts from the trusted requirements.</param>
    /// <param name="links">Proposed service assignments without any authority of their own.</param>
    /// <param name="format">Retained manifest reader identity, defaulting to version one.</param>
    public BindingPlan(string id, int version, BindingProfile profile, SelectionRule selection,
        IEnumerable<KeyValuePair<string, ServiceContract>> required, IEnumerable<SlotLink> links,
        string format = HostManifest.Format)
    {
        if (format != HostManifest.Format)
        {
            throw new BindingFailure("unsupported-reader", "/format");
        }
        ArgumentNullException.ThrowIfNull(links);
        Id = CapabilityRef.Name(id);
        Version = CapabilityRef.Revision(version);
        Profile = profile ?? throw new BindingFailure("policy-violation", "/profile");
        Selection = selection ?? throw new BindingFailure("policy-violation", "/selection");
        Required = CapabilityRef.Index(required, "/required");
        Links = CapabilityRef.Index(links.Select(link => link is null
            ? throw new BindingFailure("missing-binding", "/slots") : KeyValuePair.Create(link.Slot, link)), "/slots");
    }

    /// <summary>Names the proposed manifest family.</summary>
    public string Id
    {
        get;
    }

    /// <summary>Specifies its immutable revision.</summary>
    public int Version
    {
        get;
    }

    /// <summary>Supplies host permissions separately from the links.</summary>
    public BindingProfile Profile
    {
        get;
    }

    /// <summary>Specifies the trusted selection to validate.</summary>
    public SelectionRule Selection
    {
        get;
    }

    /// <summary>Defines each required slot and its typed contract.</summary>
    public IReadOnlyDictionary<string, ServiceContract> Required
    {
        get;
    }

    /// <summary>Indexes proposed links, which remain untrusted until checked.</summary>
    public IReadOnlyDictionary<string, SlotLink> Links
    {
        get;
    }
}

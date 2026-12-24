using System.Collections.Frozen;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Capabilities;

/// <summary>Indexes a trusted host's exact service versions without owning service instances or scopes.</summary>
public sealed class ServiceRegistry
{
    private readonly FrozenDictionary<(string, int), ServiceBinding> _bindings;

    /// <summary>Freezes the host index and refuses duplicate versions and inconsistent contract definitions.</summary>
    /// <param name="scope">Only catalog authorized to use this registry.</param>
    /// <param name="bindings">Explicit service descriptors supplied by the host.</param>
    public ServiceRegistry(ReleaseScope scope, IEnumerable<ServiceBinding> bindings)
    {
        ArgumentNullException.ThrowIfNull(scope);
        Scope = scope;
        var versions = new Dictionary<(string, int), ServiceBinding>();
        var contracts = new Dictionary<(string, int), ServiceContract>();
        foreach (var binding in bindings ?? throw new BindingFailure("missing-binding", "/bindings"))
        {
            if (binding is null || !versions.TryAdd((binding.Reference.Id, binding.Reference.Version), binding))
            {
                throw new BindingFailure("duplicate-binding", "/bindings");
            }
            var contract = binding.Contract;
            var key = (contract.Reference.Id, contract.Reference.Version);
            if (!contracts.TryAdd(key, contract) && !contracts[key].Matches(contract))
            {
                throw new BindingFailure("contract-conflict", "/contracts");
            }
        }
        _bindings = versions.ToFrozenDictionary();
    }

    /// <summary>Names the trusted environment and catalog for this host.</summary>
    public ReleaseScope Scope
    {
        get;
    }

    /// <summary>Revalidates historical metadata against its pin and locates one authorized slot in a fresh scope.</summary>
    /// <typeparam name="TService">Interface or adapter expected by trusted host code.</typeparam>
    /// <param name="services">Current scope from the same DI root as this registry.</param>
    /// <param name="plan">Retained host metadata for the original binding.</param>
    /// <param name="expected">Original manifest pin, supplied independently of the plan.</param>
    /// <param name="slot">Exact approved slot to resolve.</param>
    /// <returns>The current scoped instance. Missing or incompatible historical versions block resolution.</returns>
    public TService Resolve<TService>(IServiceProvider services, BindingPlan plan, HostManifestRef expected,
        string slot) where TService : class
    {
        var manifest = new BindingValidator(this).Check(plan);
        manifest.Verify(expected);
        if (slot is null || !manifest.Slots.TryGetValue(slot, out var link))
        {
            throw new BindingFailure("missing-binding", "/slots");
        }
        VerifyHost(services);
        return Find(link).Locate(services) as TService ?? throw new BindingFailure("service-type", "/services");
    }

    /// <summary>Refuses scopes from another root even when both use the same catalog coordinates.</summary>
    /// <param name="services">Current caller-owned scope.</param>
    internal void VerifyHost(IServiceProvider services)
    {
        if (!ReferenceEquals(ServiceBinding.Unique<ServiceRegistry>(services), this))
        {
            throw new BindingFailure("wrong-host", "/services");
        }
    }

    /// <summary>Reads an exact registered version and checks its semantic digest.</summary>
    /// <param name="link">Proposed binding for a known slot.</param>
    /// <returns>The original registration without a fallback version.</returns>
    internal ServiceBinding Find(SlotLink link)
    {
        if (!_bindings.TryGetValue((link.Binding.Id, link.Binding.Version), out var binding))
        {
            throw new BindingFailure("missing-binding", "/slots/" + link.Slot);
        }
        return binding.Reference == link.Binding ? binding
            : throw new BindingFailure("binding-mismatch", "/slots/" + link.Slot);
    }
}

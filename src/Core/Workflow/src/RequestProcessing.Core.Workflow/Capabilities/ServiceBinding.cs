namespace RequestProcessing.Core.Workflow.Capabilities;

/// <summary>Registers either a trusted local service type or a publication-only entry under an exact semantic identity.</summary>
public sealed class ServiceBinding
{
    private readonly Func<IServiceProvider, object> _lookup;

    private ServiceBinding(CapabilityRef reference, ServiceContract contract, Func<IServiceProvider, object> lookup)
    {
        Reference = reference ?? throw new BindingFailure("missing-binding", "/bindings");
        Contract = contract ?? throw new BindingFailure("missing-contract", "/bindings");
        _lookup = lookup;
    }

    private ServiceBinding(EntryBindingDescriptor descriptor)
        : this(descriptor.Reference, descriptor.Contract,
            static _ => throw new BindingFailure("unsupported-execution", "/services"))
    {
        Entry = descriptor;
    }

    /// <summary>Identifies the exact implementation semantics declared by the host.</summary>
    public CapabilityRef Reference
    {
        get;
    }

    /// <summary>Specifies the only operation exposed through this binding.</summary>
    public ServiceContract Contract
    {
        get;
    }

    /// <summary>Retains the checked declaration only for inert entry registrations.</summary>
    internal EntryBindingDescriptor? Entry
    {
        get;
    }

    /// <summary>Registers an entry for publication and historic reads. A scoped lookup cannot invoke this metadata.</summary>
    /// <param name="descriptor">Checked declaration supplying both the binding identity and the required typed contract.</param>
    /// <returns>An inert binding that rejects execution before any handler or connector lookup.</returns>
    public static ServiceBinding ForEntry(EntryBindingDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return new ServiceBinding(descriptor);
    }

    /// <summary>Describes one separately registered service or adapter in the host's DI collection.</summary>
    /// <typeparam name="TService">Unique service registration type for this version.</typeparam>
    /// <param name="reference">Trusted exact semantic identity.</param>
    /// <param name="contract">Operation the service implements.</param>
    /// <returns>Immutable registration metadata for the host registry.</returns>
    public static ServiceBinding For<TService>(CapabilityRef reference, ServiceContract contract)
        where TService : class => new(reference, contract, static scope => Unique<TService>(scope));

    /// <summary>Obtains the only registered instance without using last-registration-wins resolution.</summary>
    /// <typeparam name="T">Service requested by trusted composition code.</typeparam>
    /// <param name="scope">Caller-owned request or validation scope.</param>
    /// <returns>The unique scoped instance, or a safe refusal if DI cannot supply it.</returns>
    internal static T Unique<T>(IServiceProvider scope) where T : class
    {
        try
        {
            if (scope.GetService(typeof(IEnumerable<T>)) is IEnumerable<T> services)
            {
                using var iterator = services.GetEnumerator();
                if (iterator.MoveNext() && iterator.Current is { } instance && !iterator.MoveNext())
                {
                    return instance;
                }
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new BindingFailure("service-unavailable", "/services");
        }
        throw new BindingFailure("service-count", "/services");
    }

    /// <summary>Checks service availability in a live scope, without invoking a business operation.</summary>
    /// <param name="scope">Caller-owned service scope.</param>
    /// <returns>The registered service instance, retained only by its scope.</returns>
    internal object Locate(IServiceProvider scope) => _lookup(scope);
}

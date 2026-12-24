namespace RequestProcessing.Core.Workflow.Capabilities;

/// <summary>Selects an installed entry by exact revision without granting permission to execute it.</summary>
public sealed class EntryRegistration
{
    private EntryRegistration(EntryBindingDescriptor descriptor)
    {
        Descriptor = descriptor;
        Binding = ServiceBinding.ForEntry(descriptor);
    }

    /// <summary>Provides the approved typed readers, delivery terms and evidence identities.</summary>
    public EntryBindingDescriptor Descriptor
    {
        get;
    }

    /// <summary>Supplies one inert registration for the host's service registry.</summary>
    public ServiceBinding Binding
    {
        get;
    }

    /// <summary>Checks a code declaration against the complete installed binding and independent lookup terms.</summary>
    /// <param name="declaration">Proposed entry including the explicit sender transaction.</param>
    /// <param name="lookupTransaction">Independent receipt query participation, always noEnlistment.</param>
    /// <param name="approved">Exact binding revisions installed by trusted host composition.</param>
    /// <returns>The original installed binding, retaining its trusted reader implementations.</returns>
    public static EntryRegistration FromCode(EntryBindingDescriptor declaration, EntryTransaction lookupTransaction,
        IEnumerable<EntryBindingDescriptor> approved)
    {
        if (declaration == null)
        {
            throw new BindingFailure("missing-binding", "/binding");
        }
        var installed = Select(Alias(declaration.Reference), approved);
        if (lookupTransaction is not { Mode: "noEnlistment", Unit: null })
        {
            throw new BindingFailure("invalid-transaction", $"/slots/{installed.Slot}/lookupTransaction");
        }
        if (!installed.Contract.Matches(declaration.Contract) || installed.HasSenderUnit != declaration.HasSenderUnit ||
            !installed.Encode().AsSpan().SequenceEqual(declaration.Encode()))
        {
            throw new BindingFailure("binding-mismatch", "/binding");
        }
        return new(installed);
    }

    /// <summary>Checks one closed JSON declaration using only aliases supplied by the trusted host.</summary>
    /// <param name="source">A single binding with explicit sender and independent lookup transactions.</param>
    /// <param name="approved">Exact binding revisions installed by trusted host composition.</param>
    /// <returns>The approved service metadata, including the original canonical publication bytes.</returns>
    public static EntryRegistration FromJson(string source, IEnumerable<EntryBindingDescriptor> approved)
    {
        var configuration = EntryConfiguration.Read(source);
        var installed = Select(configuration.Binding, approved);
        configuration.Verify(installed);
        return new(installed);
    }

    /// <summary>Formats the sole case-sensitive spelling accepted for an installed revision.</summary>
    /// <param name="reference">Validated semantic identity.</param>
    /// <returns>Canonical name and positive decimal revision.</returns>
    internal static string Alias(CapabilityRef reference) =>
        FormattableString.Invariant($"{reference.Id}@{reference.Version}");

    private static EntryBindingDescriptor Select(string alias, IEnumerable<EntryBindingDescriptor> approved)
    {
        var revisions = new Dictionary<string, EntryBindingDescriptor>(StringComparer.Ordinal);
        var contracts = new Dictionary<string, ServiceContract>(StringComparer.Ordinal);
        var pins = new Dictionary<(string Role, string Alias), CapabilityRef>();
        foreach (var item in approved ?? throw new BindingFailure("missing-binding", "/bindings"))
        {
            if (item == null || !revisions.TryAdd(Alias(item.Reference), item))
            {
                throw new BindingFailure("duplicate-binding", "/bindings");
            }
            var contract = Alias(item.Contract.Reference);
            if (!contracts.TryAdd(contract, item.Contract) && !contracts[contract].Matches(item.Contract))
            {
                throw new BindingFailure("contract-conflict", "/contracts");
            }
            Check("handler", item.Delivery.Handler);
            Check("connector", item.Delivery.Connector);
            Check("correlation", item.Delivery.Correlation);
            Check("authority", item.Evidence.Authority);
            Check("producer", item.Evidence.Producer);
            Check("receiptQuery", item.Evidence.ReceiptQuery);
            Check("result", item.Evidence.ResultEvent);
            Check("policy", item.Policy);
            Check("unit", item.Delivery.Transactions[0].Unit);
        }
        if (!revisions.TryGetValue(alias, out var selected))
        {
            throw new BindingFailure("missing-binding", "/binding");
        }
        if (selected.HasSenderUnit != (selected.Delivery.Kind == "command"))
        {
            throw new BindingFailure("invalid-transaction", $"/slots/{selected.Slot}/transaction");
        }
        if (selected.Evidence.ReceiptQuery is not { } query || Alias(query) == Alias(selected.Delivery.Connector))
        {
            throw new BindingFailure("invalid-recovery", $"/slots/{selected.Slot}/receiptQuery");
        }
        return selected;

        void Check(string role, CapabilityRef? pin)
        {
            if (pin == null)
            {
                return;
            }
            var key = (role, Alias(pin));
            if (!pins.TryAdd(key, pin) && pins[key] != pin)
            {
                throw new BindingFailure("binding-mismatch", "/bindings/" + role);
            }
        }
    }
}

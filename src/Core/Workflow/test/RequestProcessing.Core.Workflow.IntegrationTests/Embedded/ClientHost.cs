using Microsoft.Extensions.DependencyInjection;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Embedded;

/// <summary>Standalone startup example. Only the SDK's public surface and a standard host container are required.</summary>
/// <param name="Registration">One trusted declaration.</param>
/// <param name="Registry">Installed host registry.</param>
/// <param name="Profile">Synthetic installation for local validation only.</param>
/// <param name="Plan">Verified single-entry graph.</param>
internal sealed record ClientHost(EntryRegistration Registration, ServiceRegistry Registry, LocalEntryProfile Profile,
    VerifiedEntryPlan Plan)
{
    private const string Configuration = """
        {
          "binding": "finance.reserve-local@1", "contract": "finance.reserve@1",
          "handler": "handler@1", "connector": "connector@1", "correlation": "correlation@1",
          "authority": "authority@1", "producer": "ledger@1", "key": "operationId",
          "receiptQuery": "lookup@1", "policy": "reserve-policy@1",
          "transaction": { "mode": "noEnlistment" },
          "lookupTransaction": { "mode": "noEnlistment" }
        }
        """;

    private const string Definition = """
        language: workflow/1
        machine:
          id: transfer
          version: 1
          start: waiting
          slots: { reserve: finance.reserve@1 }
          states:
            waiting:
              request: reserve
              when: { reserved: done }
            done: { end: true }
        releases:
          - id: finance.transfer
            version: 1
            use: transfer@1
            bind: { reserve: finance.reserve-local@1 }
        """;

    private static CapabilityRef Pin(string id) => new(id, 1, new string('a', 64));

    /// <summary>Checks an explicit code or configuration binding against the same approved installation.</summary>
    /// <param name="json">Selects trusted configuration instead of the typed declaration.</param>
    /// <returns>An offline application composition.</returns>
    internal static ClientHost Create(bool json)
    {
        static WorkflowDataContract<string> Text(WorkflowDataRole role) => new("text", 1, role,
            [new("value", WorkflowFieldType.String, Minimum: 1, Maximum: 64)],
            value => new Dictionary<string, object?> { ["value"] = value }, fields => (string)fields["value"]!);
        var contract = new ServiceContract("finance.reserve", 1, "entry", Text(WorkflowDataRole.OperationInput),
            [new("reserved", Text(WorkflowDataRole.OperationResult))]);
        var delivery = new EntryDelivery(Pin("handler"), Pin("connector"), "direct", "finance.reserve",
            Pin("correlation"), true, true, 1, [new EntryTransaction("noEnlistment")]);
        var approved = new EntryBindingDescriptor("reserve", "finance.reserve-local", 1, contract, delivery,
            new EntryEvidence(Pin("authority"), Pin("ledger"), contract, Pin("lookup"), null),
            new EntryPolicy("reserve-policy", 1, 1, 30, 300, 3, 600, 1200, false), new EntryInstallation(Pin("ledger"), null));
        var registration = json
            ? EntryRegistration.FromJson(Configuration, [approved])
            : EntryRegistration.FromCode(approved, new("noEnlistment"), [approved]);
        var scope = new ReleaseScope("example", "entries");
        var registry = new ServiceRegistry(scope, [registration.Binding]);
        var link = new SlotLink("reserve", approved.Reference, []);
        var route = new ReleaseRouteKey(scope, "finance", "reserve", "standard");
        var binding = new BindingProfile("finance", 1, route, [new(contract, link)]);
        var rule = new SelectionRule("select", 1, route, new("finance.transfer", 1), binding.Reference);
        var plan = new BindingPlan("host", 1, binding, rule, [new("reserve", contract)], [link]);
        var manifest = new BindingValidator(registry).ValidateEntry(plan);
        var local = new LocalEntryProfile(registry, plan, manifest.Reference, Pin("handler"), Pin("connector"),
            Pin("correlation"), Pin("lookup"), Pin("authority"), Pin("ledger"));
        var graph = local.Prepare(Definition, "yaml");
        var profile = local.WithDeployment(new DeploymentPin(manifest.Target, graph.Graph.Digest,
            manifest.Reference, "sample", 1, new ExecutableRef("graph", "rev-A", new string('a', 64))));
        return new(registration, registry, profile, graph);
    }

    /// <summary>Resolves the two independent roles from the application's own scopes.</summary>
    /// <param name="open">Returns a fresh scope and transfers its lifetime.</param>
    /// <returns>The installation to pass to the durable coordinator while the host is alive.</returns>
    internal Task<LocalEntryWrapper<string, string>> BindAsync(Func<(IServiceProvider Services, IAsyncDisposable Lifetime)> open) =>
        LocalEntryRegistration<string, string>.CreateAsync<ILocalEntryHandler<string, string>, ILocalReceiptQuery<string>>(
            Registry, Registration, Profile, Plan, open);

    /// <summary>Validates startup with inert services. This must never touch a business system.</summary>
    /// <returns>Completion after closing the validation scope and host.</returns>
    internal async Task VerifyAsync()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Registry);
        services.AddScoped<ILocalEntryHandler<string, string>>(_ => new HandlerAdapter());
        services.AddScoped<ILocalReceiptQuery<string>>(_ => new ReceiptAdapter());
        await using var root = services.BuildServiceProvider(validateScopes: true);
        await BindAsync(() =>
        {
            var scope = root.CreateAsyncScope();
            return (scope.ServiceProvider, scope);
        });
    }

    private sealed class HandlerAdapter : ILocalEntryHandler<string, string>
    {
        /// <summary>Identifies the installed handler.</summary>
        public CapabilityRef Handler => Pin("handler");

        /// <summary>Identifies the installed direct connector.</summary>
        public CapabilityRef Connector => Pin("connector");

        /// <summary>Fails if startup attempts a business mutation.</summary>
        /// <param name="context">Execution evidence.</param>
        /// <param name="input">Operation input.</param>
        /// <param name="cancellationToken">Call deadline.</param>
        /// <returns>No runtime receipt in this offline sample.</returns>
        public Task<LocalEntryReceipt<string>?> InvokeAsync(LocalEntryInvocation context, string input,
            CancellationToken cancellationToken) => throw new InvalidOperationException();
    }

    private sealed class ReceiptAdapter : ILocalReceiptQuery<string>
    {
        /// <summary>Identifies the installed read-only connector.</summary>
        public CapabilityRef Reader => Pin("lookup");

        /// <summary>Fails if startup attempts to retrieve a receipt.</summary>
        /// <param name="context">Execution evidence.</param>
        /// <param name="cancellationToken">Lookup deadline.</param>
        /// <returns>No runtime receipt in this offline sample.</returns>
        public Task<LocalEntryReceipt<string>?> LookupAsync(LocalEntryInvocation context,
            CancellationToken cancellationToken) => throw new InvalidOperationException();
    }
}

using System.Text.Json;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.UnitTests.Definitions;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Capabilities;

/// <summary>Supplies the same typed routing example used by the service-free refusal tests.</summary>
internal static class EntryFixture
{
    /// <summary>Distinguishes each synthetic implementation with a stable content pin.</summary>
    /// <param name="id">Semantic identifier.</param>
    /// <param name="digit">Hexadecimal digit used for this fixture.</param>
    /// <param name="version">Version of the installed capability.</param>
    /// <returns>Complete immutable reference.</returns>
    internal static CapabilityRef Pin(string id, char digit, int version = 1) => new(id, version, new string(digit, 64));

    /// <summary>Provides a direct declaration that does not participate in a caller transaction.</summary>
    internal static EntryDelivery Direct
    {
        get;
    } = new(Pin("handler", 'a'), Pin("direct", 'b'), "direct",
        "case.route", Pin("headers", 'c'), true, true, 1, [new("noEnlistment")]);

    /// <summary>Provides a trusted reply producer and a separate receipt query.</summary>
    internal static EntryEvidence Evidence
    {
        get;
    } = new(Pin("authority", 'd'), Pin("producer", 'e'),
        EntryExample.Contract(), Pin("query", 'f'), null);

    /// <summary>Declares one attempt with bounded observation and no replay after ambiguity.</summary>
    internal static EntryPolicy Policy { get; } = new("policy", 1, 1, 30, 300, 3, 600, 1200, false);

    /// <summary>Creates an exact single entry with optional independent changes.</summary>
    /// <param name="delivery">Delivery and transaction terms.</param>
    /// <param name="evidence">Original reply evidence.</param>
    /// <param name="policy">Effective immutable policy.</param>
    /// <param name="installed">Observed local availability.</param>
    /// <param name="contract">Typed argument and result schemas.</param>
    /// <returns>Checked declaration with no executable service.</returns>
    internal static EntryBindingDescriptor Create(EntryDelivery? delivery = null, EntryEvidence? evidence = null,
        EntryPolicy? policy = null, EntryInstallation? installed = null, ServiceContract? contract = null) =>
        new("route", "example.assign", 1, contract ?? EntryExample.Contract(), delivery ?? Direct,
            evidence ?? Evidence, policy ?? Policy, installed ?? new(Evidence.Producer, null));

    /// <summary>Declares the single terminal outcome qualified for the direct path.</summary>
    /// <param name="delivery">Optional alternative delivery.</param>
    /// <param name="installed">Optional alternative installation.</param>
    /// <param name="outcome">The only installed terminal outcome.</param>
    /// <returns>A separate descriptor retaining the approved input and result types.</returns>
    internal static EntryBindingDescriptor Local(EntryDelivery? delivery = null, EntryInstallation? installed = null,
        string outcome = "reserved")
    {
        var reader = outcome == "reserved" ? Evidence.Decoder.Outcomes["chosen"] :
            new WorkflowDataContract<string>("delivery-receipt", 2, WorkflowDataRole.OperationResult,
                [], _ => new Dictionary<string, object?>(), _ => "");
        var contract = EntryExample.Contract(outcomes: [new(outcome, reader)]);
        return Create(delivery, Evidence with
        {
            Decoder = contract
        }, installed: installed, contract: contract);
    }

    /// <summary>Installs a command with explicit, independently supplied sender and event pins.</summary>
    /// <param name="descriptor">Selected declaration.</param>
    /// <param name="dispatch">Observed workflow sender.</param>
    /// <param name="replies">Observed effect owner sender.</param>
    /// <param name="result">Observed result event.</param>
    /// <returns>The independently checked command installation.</returns>
    internal static LocalEntryProfile InstallCommand(EntryBindingDescriptor descriptor, CapabilityRef dispatch,
        CapabilityRef replies, CapabilityRef result)
    {
        var registry = new ServiceRegistry(EntryExample.Route.Scope, [ServiceBinding.ForEntry(descriptor)]);
        var plan = Plan(descriptor);
        var manifest = new BindingValidator(registry).ValidateEntry(plan);
        var delivery = descriptor.Delivery;
        var evidence = descriptor.Evidence;
        return LocalEntryProfile.ForCommand(registry, plan, manifest.Reference, delivery.Handler, delivery.Connector,
            delivery.Correlation, evidence.ReceiptQuery!, evidence.Authority, evidence.Producer, result, dispatch, replies);
    }

    /// <summary>Checks the observed local implementation against an independent binding approval.</summary>
    /// <param name="descriptor">Portable declaration.</param>
    /// <param name="delivery">Observed invocation mapping.</param>
    /// <param name="evidence">Observed owner and lookup pins.</param>
    /// <returns>An installation with no executable bound yet.</returns>
    internal static LocalEntryProfile Install(EntryBindingDescriptor descriptor,
        EntryDelivery? delivery = null, EntryEvidence? evidence = null)
    {
        var registry = new ServiceRegistry(EntryExample.Route.Scope, [ServiceBinding.ForEntry(descriptor)]);
        var plan = Plan(descriptor);
        var manifest = new BindingValidator(registry).ValidateEntry(plan);
        delivery ??= Direct;
        evidence ??= Evidence;
        return new LocalEntryProfile(registry, plan, manifest.Reference, delivery.Handler, delivery.Connector,
            delivery.Correlation, evidence.ReceiptQuery!, evidence.Authority, evidence.Producer);
    }

    /// <summary>Builds an independent approval for the supplied binding.</summary>
    /// <param name="descriptor">Descriptor selected by the fixture host.</param>
    /// <returns>Plan requiring the exact contract, implementation and route.</returns>
    internal static BindingPlan Plan(EntryBindingDescriptor descriptor)
    {
        var link = new SlotLink("route", descriptor.Reference, []);
        var profile = new BindingProfile("policy", 1, EntryExample.Route, [new(descriptor.Contract, link)]);
        return EntryExample.Plan(profile: profile, required: [new("route", descriptor.Contract)], links: [link]);
    }
}

/// <summary>Challenges the durable declaration independently of the catalog and SQL provider.</summary>
public sealed class EntryBindingDescriptorTests
{
    private static readonly CapabilityRef Unit = EntryFixture.Pin("workflow.dispatch", '1');
    private static readonly EntryDelivery Direct = EntryFixture.Direct;
    private static readonly EntryDelivery Command = Direct with
    {
        Kind = "command",
        Connector = EntryFixture.Pin("queue", '2'),
        Transactions = [new("outbox", Unit)]
    };
    private static readonly EntryEvidence Evidence = EntryFixture.Evidence;
    private static readonly EntryPolicy Policy = EntryFixture.Policy;
    private static readonly EntryInstallation Sender = new(Evidence.Producer, Unit);

    /// <summary>Refuses ambiguous senders, missing events and both directions of mode substitution.</summary>
    [Fact]
    public void CommandActivationRequiresIndependentSendersAndRecovery()
    {
        var result = EntryFixture.Pin("dispatched", '4');
        var replies = EntryFixture.Pin("receipts", '5');
        var direct = EntryFixture.Local(outcome: "delivered");
        var command = EntryFixture.Create(Command, direct.Evidence with
        {
            ResultEvent = result
        },
            installed: Sender, contract: direct.Contract);
        var selected = EntryFixture.InstallCommand(command, Unit, replies, result);
        Assert.Equal("delivered", selected.Outcome);
        Assert.True(selected.IsCommand);
        Assert.Throws<BindingFailure>(() => EntryFixture.InstallCommand(direct, Unit, replies, result));
        Assert.Throws<BindingFailure>(() => EntryFixture.Install(command, Command, command.Evidence));
        Assert.Throws<BindingFailure>(() => EntryFixture.InstallCommand(command, Unit, Unit, result));
        Assert.Throws<BindingFailure>(() => EntryFixture.InstallCommand(command, Unit, replies, Command.Connector));
        Assert.Throws<BindingFailure>(() => EntryFixture.InstallCommand(command, EntryFixture.Pin(Unit.Id, '2'), replies, result));
        Assert.Throws<BindingFailure>(() => EntryFixture.InstallCommand(EntryFixture.Local(Command, Sender), Unit, replies, result));
    }

    /// <summary>Allows only the exact direct installation and checks each independently supplied identity.</summary>
    [Fact]
    public void ExecutionRequiresAnInstalledDirectPath()
    {
        var descriptor = EntryFixture.Local();
        var profile = EntryFixture.Install(descriptor);
        Assert.Null(profile.Deployment);
        Assert.Same(descriptor, profile.Descriptor);
        Assert.Equal(Direct, descriptor.Delivery);
        Assert.Equal(Policy, descriptor.Limits);
        Assert.Equal(Evidence.ReceiptQuery, descriptor.Evidence.ReceiptQuery);

        foreach (var other in new[] { EntryFixture.Create(), EntryFixture.Local(installed: Sender),
            EntryFixture.Local(Command, Sender) })
        {
            var error = Assert.Throws<BindingFailure>(() => EntryFixture.Install(other, other.Delivery));
            Assert.Equal("unsupported-execution", error.Code);
        }
        var changed = EntryFixture.Pin("changed", '0');
        foreach (var mapping in new[] { Direct with { Handler = changed }, Direct with { Connector = changed },
            Direct with { Correlation = changed } })
        {
            Assert.Throws<BindingFailure>(() => EntryFixture.Install(descriptor, mapping));
        }
        foreach (var proof in new[] { Evidence with { ReceiptQuery = changed }, Evidence with { Authority = changed },
            Evidence with { Producer = changed } })
        {
            Assert.Throws<BindingFailure>(() => EntryFixture.Install(descriptor, evidence: proof));
        }
    }

    /// <summary>Compares normalized configuration and code against independent sorted JSON SHA-256 vectors.</summary>
    [Fact]
    public void NormalizedDeclarationPreservesAllCanonicalBytes()
    {
        var code = EntryFixture.Create();
        var configured = JsonSerializer.Deserialize<EntryDelivery>("""
            {
              "Transactions": [{"Mode":"noEnlistment"}], "Kind":"direct", "KeyNamespace":"case.route",
              "Deduplicate":true, "ConnectorAttempts":1, "RejectConflicts":true,
              "Correlation":{"Id":"headers","Version":1,"Digest":"cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"},
              "Connector":{"Id":"direct","Version":1,"Digest":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"},
              "Handler":{"Id":"handler","Version":1,"Digest":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}
            }
            """)!;
        var contract = EntryExample.Contract(outcomes: EntryExample.Contract().Outcomes.OrderByDescending(p => p.Key, StringComparer.Ordinal));
        var alternate = EntryFixture.Create(configured, contract: contract);
        Assert.Equal("f69dff01edcf7368011e3d0ec8ecaf0b90e77fadfce902e3077ef3f0c4040e6f", code.Policy.Digest);
        Assert.Equal("f00966a652bf6f9ad312a84dc291bf9968ddd5178be70618398a48449dd8f2ba", code.Reference.Digest);
        Assert.Equal(code.Encode(), alternate.Encode());
        Assert.Equal(code.Reference, alternate.Reference);
        Assert.Equal(code.Policy, alternate.Policy);
        var original = new ServiceRegistry(EntryExample.Route.Scope, [ServiceBinding.ForEntry(code)]);
        var extra = new ServiceRegistry(EntryExample.Route.Scope, [ServiceBinding.ForEntry(alternate),
            ServiceBinding.For<object>(EntryFixture.Pin("extra", '9'), contract)]);
        var plan = EntryFixture.Plan(code);
        Assert.Equal(new BindingValidator(original).ValidateEntry(plan).Encode(),
            new BindingValidator(extra).ValidateEntry(plan).Encode());
        var external = alternate.Encode();
        external[0] ^= 1;
        Assert.Equal(code.Encode(), alternate.Encode());
    }

    private static void Refuse(string field, EntryDelivery? delivery = null, EntryEvidence? evidence = null,
        EntryPolicy? policy = null, EntryInstallation? installed = null)
    {
        var error = Assert.Throws<BindingFailure>(() => EntryFixture.Create(delivery, evidence, policy, installed));
        Assert.Equal("/slots/route/" + field, error.Path);
    }

    /// <summary>Forbids implicit selection, double enlistment, fallback and foreign sender units.</summary>
    [Fact]
    public void ParticipationMustBeUnambiguousAndInstalled()
    {
        Refuse("transaction", Direct with
        {
            Transactions = default
        });
        Refuse("transaction", Direct with
        {
            Transactions = []
        });
        Refuse("transaction", Direct with
        {
            Transactions = [new("auto")]
        });
        Refuse("transaction", Direct with
        {
            Transactions = [new("noEnlistment"), new("noEnlistment")]
        });
        Refuse("transaction", Direct with
        {
            Transactions = [new("noEnlistment"), new("outbox", Unit)]
        });
        Refuse("transaction", Direct with
        {
            Transactions = [new("noEnlistment", Unit)]
        });
        Refuse("transaction", Direct with
        {
            Transactions = Command.Transactions
        }, installed: Sender);
        Refuse("transaction", Command with
        {
            Transactions = Direct.Transactions
        }, installed: Sender);
        Refuse("transaction", Command with
        {
            Transactions = [new("outbox")]
        }, installed: Sender);
        Refuse("transaction", Command);
        Refuse("transaction", Command, installed: new(Evidence.Producer, EntryFixture.Pin("workflow.dispatch", '1', 2)));
        Refuse("transaction", Command, installed: new(Evidence.Producer, EntryFixture.Pin("workflow.dispatch", '5')));
        var foreign = EntryFixture.Pin("other.dispatch", '1');
        Refuse("transaction", Command with
        {
            Transactions = [new("outbox", foreign)]
        }, installed: new(Evidence.Producer, foreign));
        Refuse("delivery", Direct with
        {
            Kind = "other"
        });
        Assert.NotEqual(EntryFixture.Create().Reference, EntryFixture.Create(Command, installed: Sender).Reference);
    }

    /// <summary>Rejects competing send budgets, unverified results and insufficient recovery evidence.</summary>
    [Fact]
    public void UnknownResultNeverGrantsAnotherSend()
    {
        Refuse("producer", evidence: Evidence with
        {
            Producer = Evidence.Authority
        });
        Refuse("decoder", evidence: Evidence with
        {
            Decoder = EntryExample.Contract("background")
        });
        Refuse("recovery", evidence: Evidence with
        {
            ReceiptQuery = null
        });
        Refuse("recovery", evidence: Evidence with
        {
            ReceiptQuery = EntryExample.Service
        });
        Refuse("key", Direct with
        {
            RejectConflicts = false
        });
        Refuse("key", Command with
        {
            Deduplicate = false
        }, installed: Sender);
        Refuse("policy", Direct with
        {
            ConnectorAttempts = 2
        });
        Refuse("policy", policy: Policy with
        {
            SendLimit = 2
        });
        Refuse("policy", policy: Policy with
        {
            ReplayUnknown = true
        });
        Refuse("policy", policy: Policy with
        {
            InvocationSeconds = int.MaxValue
        });
        Refuse("policy", policy: Policy with
        {
            ProbeLimit = 0
        });
        Refuse("retention", policy: Policy with
        {
            RetentionSeconds = Policy.ExpirySeconds - 1
        });
        var verifiedEvent = Evidence with
        {
            ReceiptQuery = null,
            ResultEvent = EntryFixture.Pin("notice", '3')
        };
        Refuse("policy", evidence: verifiedEvent);
        Assert.NotEqual(EntryFixture.Create().Reference, EntryFixture.Create(evidence: verifiedEvent,
            policy: Policy with
            {
                ProbeLimit = 0
            }).Reference);
    }

    /// <summary>Requires fresh host permission when any immutable selection fact changes.</summary>
    [Fact]
    public void ChangingSemanticsCannotRetainTheOriginalManifest()
    {
        var original = EntryFixture.Create();
        var command = EntryFixture.Create(Command, installed: Sender);
        var nextUnit = EntryFixture.Pin("workflow.dispatch", '1', 2);
        var producer = EntryFixture.Pin("producer", '5', 2);
        var changedInput = EntryExample.Contract(input: new WorkflowDataContract<string>("args", 2,
            WorkflowDataRole.OperationInput, [], _ => new Dictionary<string, object?>(), _ => ""));
        RejectChange(original, EntryFixture.Create(Direct with
        {
            Handler = EntryFixture.Pin("handler", '6')
        }));
        RejectChange(original, EntryFixture.Create(Direct with
        {
            Connector = EntryFixture.Pin("direct", '7')
        }));
        RejectChange(original, EntryFixture.Create(Direct with
        {
            KeyNamespace = "other"
        }));
        RejectChange(original, EntryFixture.Create(evidence: Evidence with
        {
            Producer = producer
        }, installed: new(producer, null)));
        RejectChange(original, EntryFixture.Create(policy: Policy with
        {
            ReplySeconds = 299
        }));
        RejectChange(original, EntryFixture.Create(evidence: Evidence with
        {
            Decoder = changedInput
        }, contract: changedInput));
        RejectChange(original, command);
        RejectChange(command, EntryFixture.Create(Command with
        {
            Transactions = [new("outbox", nextUnit)]
        },
            installed: new(Evidence.Producer, nextUnit)));

        static void RejectChange(EntryBindingDescriptor previous, EntryBindingDescriptor next)
        {
            Assert.NotEqual(previous.Reference, next.Reference);
            var registry = new ServiceRegistry(EntryExample.Route.Scope, [ServiceBinding.ForEntry(next)]);
            var error = Assert.Throws<BindingFailure>(() => new BindingValidator(registry).ValidateEntry(EntryFixture.Plan(previous)));
            Assert.Equal("binding-mismatch", error.Code);
        }
    }
}

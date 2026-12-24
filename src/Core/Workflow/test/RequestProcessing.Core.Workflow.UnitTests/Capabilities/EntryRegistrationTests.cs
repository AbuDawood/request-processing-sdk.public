using System.Text.Json.Nodes;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.UnitTests.Definitions;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Capabilities.EntryFixture;

namespace RequestProcessing.Core.Workflow.UnitTests.Capabilities;

/// <summary>Exercises the public declaration paths against independently installed, versioned bindings.</summary>
public sealed class EntryRegistrationTests
{
    private const string Source = """
        {
          "binding":"example.assign@1", "contract":"review.route@1", "policy":"policy@1",
          "authority":"authority@1", "producer":"producer@1", "key":"operationId",
          "handler":"handler@1", "connector":"direct@1", "correlation":"headers@1",
          "transaction":{"mode":"noEnlistment"},
          "receiptQuery":"query@1", "lookupTransaction":{"mode":"noEnlistment"}
        }
        """;

    private static readonly EntryTransaction Lookup = new("noEnlistment");
    private static readonly CapabilityRef Unit = Pin("workflow.dispatch", '1');

    private static EntryBindingDescriptor Next(CapabilityRef handler) =>
        new("route", "example.assign", 2, Evidence.Decoder, Direct with
        {
            Handler = handler
        }, Evidence,
            Policy, new(Evidence.Producer, null));

    /// <summary>Proves both declarations retain the previously published bytes and exact historical reader.</summary>
    [Fact]
    public void OneInstalledVersionHasOnePortableIdentity()
    {
        var installed = Create();
        var next = Next(Pin("handler", '9', 2));
        var code = EntryRegistration.FromCode(Create(), Lookup, [installed, next]);
        var json = EntryRegistration.FromJson(Source, [next, installed]);
        Assert.Same(installed, code.Descriptor);
        Assert.Same(installed, json.Descriptor);
        var binding = code.Binding;
        Assert.Same(binding, code.Binding);
        Assert.Equal("f00966a652bf6f9ad312a84dc291bf9968ddd5178be70618398a48449dd8f2ba", code.Binding.Reference.Digest);
        Assert.Equal(code.Descriptor.Encode(), json.Descriptor.Encode());
        var original = new ServiceRegistry(EntryExample.Route.Scope, [ServiceBinding.ForEntry(installed)]);
        var expected = new BindingValidator(original).ValidateEntry(Plan(installed));
        var newer = EntryRegistration.FromCode(next, Lookup, [installed, next]);
        foreach (var entry in new[] { code, json })
        {
            var host = new ServiceRegistry(EntryExample.Route.Scope, [entry.Binding, newer.Binding]);
            var validator = new BindingValidator(host);
            Assert.Equal(expected.Encode(), validator.ValidateEntry(Plan(installed)).Encode());
            Assert.NotEqual(expected.Reference, validator.ValidateEntry(Plan(next)).Reference);
        }
        Assert.Equal("duplicate-binding", Assert.Throws<BindingFailure>(() =>
            new ServiceRegistry(EntryExample.Route.Scope, [code.Binding, json.Binding])).Code);
        Assert.Throws<BindingFailure>(() => EntryRegistration.FromJson(Source, [next]));
        Assert.Throws<BindingFailure>(() => EntryRegistration.FromJson(Source, [installed, installed]));
        Assert.Throws<BindingFailure>(() => EntryRegistration.FromJson(Source, [installed, Next(Pin("handler", '7'))]));
    }

    /// <summary>Refuses a changed semantic pin, host installation or CLR reader under the same public name.</summary>
    [Fact]
    public void CodeCannotReplaceAnApprovedBinding()
    {
        var original = Create();
        var input = new WorkflowDataContract<int>("args", 1, WorkflowDataRole.OperationInput, [],
            _ => new Dictionary<string, object?>(), _ => 0);
        var contract = EntryExample.Contract(input: input);
        var changedType = Create(evidence: Evidence with
        {
            Decoder = contract
        }, contract: contract);
        Assert.Equal(original.Encode(), changedType.Encode());
        var incompatible = new EntryBindingDescriptor(original.Slot, original.Reference.Id, 2, contract,
            Direct, changedType.Evidence, Policy, new(Evidence.Producer, null));
        Assert.Equal("contract-conflict", Assert.Throws<BindingFailure>(() =>
            EntryRegistration.FromJson(Source, [original, incompatible])).Code);
        foreach (var proposal in new[]
        {
            changedType, Create(Direct with { Handler = Pin("handler", '8') }),
            Create(Direct with { KeyNamespace = "other" }), Create(policy: Policy with { ProbeLimit = 2 }),
            Create(installed: new(Evidence.Producer, Unit))
        })
        {
            Assert.Equal("binding-mismatch", Assert.Throws<BindingFailure>(() =>
                EntryRegistration.FromCode(proposal, Lookup, [original])).Code);
        }
        foreach (var invalid in new EntryTransaction[] { null!, new("outbox", Unit), new("noEnlistment", Unit) })
        {
            Assert.Equal("/slots/route/lookupTransaction", Assert.Throws<BindingFailure>(() =>
                EntryRegistration.FromCode(Create(), invalid, [original])).Path);
        }
    }

    /// <summary>Accepts only the installed dispatch unit for command metadata and keeps execution unavailable.</summary>
    [Fact]
    public void SenderAndLookupRequireIndependentChoices()
    {
        var shared = Create(evidence: Evidence with
        {
            ReceiptQuery = Direct.Connector
        });
        Assert.Equal("invalid-recovery", Assert.Throws<BindingFailure>(() =>
            EntryRegistration.FromCode(shared, Lookup, [shared])).Code);
        var command = Direct with
        {
            Kind = "command",
            Connector = Pin("queue", '2'),
            Transactions = [new("outbox", Unit)]
        };
        var installed = Local(command, new(Evidence.Producer, Unit));
        var code = EntryRegistration.FromCode(Local(command, new(Evidence.Producer, Unit)), Lookup, [installed]);
        var json = JsonNode.Parse(Source)!;
        json["connector"] = "queue@1";
        json["transaction"] = new JsonObject { ["unit"] = "workflow.dispatch@1", ["mode"] = "outbox" };
        var configured = EntryRegistration.FromJson(json.ToJsonString(), [installed]);
        Assert.Equal(code.Descriptor.Encode(), configured.Descriptor.Encode());
        Assert.Equal("unsupported-execution", Assert.Throws<BindingFailure>(() =>
            Install(configured.Descriptor, command)).Code);
        foreach (var unit in new[] { null, "finance.dispatch@1", "workflow.dispatch@2", "workflow.dispatch@01" })
        {
            json["transaction"]!["unit"] = unit;
            Assert.Equal("/slots/route/transaction", Assert.Throws<BindingFailure>(() =>
                EntryRegistration.FromJson(json.ToJsonString(), [installed])).Path);
        }
        json["transaction"] = json["lookupTransaction"]!.DeepClone();
        Assert.Throws<BindingFailure>(() => EntryRegistration.FromJson(json.ToJsonString(), [installed]));
    }

    /// <summary>Challenges every field independently so aliases or transaction decisions cannot be inferred.</summary>
    [Fact]
    public void EveryInstalledAliasAndTransactionMustMatch()
    {
        var installed = Local();
        var fields = JsonNode.Parse(Source)!.AsObject();
        foreach (var name in fields.Select(field => field.Key))
        {
            var copy = fields.DeepClone().AsObject();
            copy.Remove(name);
            Assert.Throws<BindingFailure>(() => EntryRegistration.FromJson(copy.ToJsonString(), [installed]));
            copy[name] = "unknown@9";
            Assert.Throws<BindingFailure>(() => EntryRegistration.FromJson(copy.ToJsonString(), [installed]));
        }
        foreach (var name in new[] { "transaction", "lookupTransaction" })
        {
            foreach (var decision in new[] { new JsonObject { ["mode"] = "noEnlistment", ["unit"] = null },
                new JsonObject { ["mode"] = "outbox", ["unit"] = "workflow.dispatch@1" } })
            {
                fields[name] = decision;
                Assert.Equal("/slots/route/" + name, Assert.Throws<BindingFailure>(() =>
                    EntryRegistration.FromJson(fields.ToJsonString(), [installed])).Path);
            }
            fields[name] = new JsonObject { ["mode"] = "noEnlistment" };
        }
    }

    /// <summary>Rejects duplicate decoded names and unapproved source content without echoing host secrets.</summary>
    [Fact]
    public void ClosedConfigurationRejectsSmugglingAndRedactsFailures()
    {
        var installed = Local();
        foreach (var source in new[]
        {
            Source.Insert(1, "\"\\u0062inding\":\"example.assign@1\","),
            Source.Replace("\"mode\":", "\"mode\":\"noEnlistment\",\"mode\":", StringComparison.Ordinal),
            Source.Insert(1, "\"private-password\":\"private-secret\","),
            Source.Insert(1, "\"type\":\"private-type,Assembly\","),
            Source.Replace("direct@1", "https://private-endpoint", StringComparison.Ordinal),
            Source.Replace("query@1", "query@01", StringComparison.Ordinal),
            Source.Replace("handler@1", "\\uD800", StringComparison.Ordinal),
            Source.Insert(1, "\ud800"), Source + "{}", "[]", "null", "", new string(' ', 16385)
        })
        {
            var failure = Assert.Throws<BindingFailure>(() => EntryRegistration.FromJson(source, [installed]));
            Assert.DoesNotContain("private-", failure.ToString());
            Assert.Null(failure.InnerException);
        }
    }
}

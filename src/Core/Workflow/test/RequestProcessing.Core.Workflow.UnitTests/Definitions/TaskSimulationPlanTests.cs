using System.Security.Cryptography;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.UnitTests.Capabilities;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Definitions;

/// <summary>Checks simulation-only preparation without an engine or service calls.</summary>
public sealed class TaskSimulationPlanTests
{
    private const string Source = """
        {"language":"workflow/1","machine":{"id":"work","version":1,"start":"ask",
        "slots":{"route":"route@1","access":"access@1","send":"send@1"},
        "tasks":{"edit":{"assignments":{"person":{"type":"User"}},"actions":["accept"],"resolve":"route","authorize":"access","request":"send"}},
        "states":{"ask":{"task":{"use":"edit"},"request":"route","when":{"found":"review"}},
        "review":{"task":{"use":"edit","assignment":"person"}},"done":{"end":true}},
        "interrupts":[{"from":["review"],"when":{"ok":"done"}}]},
        "releases":[{"id":"demo","version":1,"use":"work@1","bind":{"route":"route@1","access":"access@1","send":"send@1"}}]}
        """;

    private static readonly ReleaseRouteKey Route = new(new("test", "draft"), "editor", "task", "local");

    private static (BindingPlan Bindings, TaskPolicy Policy, ServiceRegistry Registry) Fixture(string mode = "entry")
    {
        var roles = new[] { ("route", mode, "found"), ("access", "authorize", "allowed"), ("send", "interactive", "ok") };
        var approvals = roles.Select(r => new SlotApproval(
            new ServiceContract(r.Item1, 1, r.Item2, new WorkflowDataContract<string>("input", 1, WorkflowDataRole.OperationInput,
                [], _ => new Dictionary<string, object?>(), _ => ""), r.Item1 == "access" ? [new("allowed", BindingExamples.Result()), new("denied", BindingExamples.Result())] : [new(r.Item3, BindingExamples.Result())]),
            new SlotLink(r.Item1, new(r.Item1, 1, new string('a', 64)), []))).ToArray();
        var profile = new BindingProfile("allowed", 1, Route, approvals);
        var plan = new BindingPlan("host", 1, profile, new("rule", 1, Route, new("demo", 1), profile.Reference),
            approvals.Select(x => KeyValuePair.Create(x.Allowed.Slot, x.Contract)), approvals.Select(x => x.Allowed));
        var links = approvals.Select(x => ServiceBinding.For<object>(x.Allowed.Binding, x.Contract)).ToArray();
        var manifest = BindingExamples.Validate(plan, links);
        return (plan, new TaskPolicy(manifest.Reference, [new("found", "User")], [new("accept", "ok")], ["accept"], [], null),
            new ServiceRegistry(Route.Scope, links));
    }

    private static object Canonical(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Array => value.EnumerateArray().Select((item, i) => (i, item)).ToDictionary(x => x.i.ToString(System.Globalization.CultureInfo.InvariantCulture), x => Canonical(x.item)),
        JsonValueKind.Object => value.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal).ToDictionary(x => x.Name, x => Canonical(x.Value)),
        _ => value
    };

    /// <summary>Compares sorted UTF-8 bytes independently and preserves source pointers after expansion.</summary>
    [Fact]
    public void FormatsAgreeAndLegacyProfilesStayClosed()
    {
        var (bindings, policy, registry) = Fixture();
        Assert.Empty(TaskSimulationPlan.Prepare(Source, "json", bindings, policy, registry, out var json));
        var yaml = Source.Replace("\"language\":\"workflow/1\",", "").TrimEnd('}') + ",\"language\":\"workflow/1\"}";
        Assert.Empty(TaskSimulationPlan.Prepare(yaml, "yaml", bindings, policy, registry, out var other));
        var dependencies = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, contract) in bindings.Required)
        {
            dependencies["binding/" + name + "@1"] = new string('a', 64);
            dependencies["contract/" + name + "@1"] = contract.Reference.Digest;
        }
        using var doc = JsonDocument.Parse(Source);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            dependencies,
            format = "task/1",
            source = Canonical(doc.RootElement)
        });
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), json!.Digest);
        Assert.Equal(json.Digest, other!.Digest);
        Assert.Equal("/machine/interrupts/0/when/ok", json.Sources[("review", "ok")]);
        Assert.Equal("done", other.States["review"].Transitions["ok"]);
        Assert.Equal(json.Policy.Digest, other.Policy.Digest);
        Assert.Null(new WorkflowCompiler().Compile(Source, "json").Plan);
        Assert.Null(new ReleaseCatalog(new WorkflowCompiler()).Publish(Source, "json").Release);
        Assert.NotEmpty(new EntryOperationValidator(registry).Validate(Source, "json", bindings));
    }

    /// <summary>Rejects invalid graph and authority declarations before execution.</summary>
    /// <param name="original">Exact source fragment.</param>
    /// <param name="replacement">Invalid substitute.</param>
    [Theory]
    [InlineData("person", "unassigned\\n")]
    [InlineData("route@1", "route@2")]
    [InlineData("work@1", "work@2")]
    [InlineData("User", "CandidatePool")]
    [InlineData("accept", "skip")]
    [InlineData("\"found\":\"review\"", "\"found\":\"ask\"")]
    [InlineData("\"found\":\"review\"", "\"found\":\"absent\"")]
    [InlineData("\"from\":[\"review\"]", "\"from\":[\"done\"]")]
    [InlineData("\"from\":[\"review\"]", "\"from\":[\"unknown\"]")]
    [InlineData("\"from\":[\"review\"]", "\"from\":[\"review\\n\"]")]
    [InlineData("\"assignment\":\"person\"", "\"assignment\":\"unknown\"")]
    [InlineData("\"assignment\":\"person\"}", "\"assignment\":\"person\"},\"when\":{\"ok\":\"done\"}")]
    [InlineData("\"done\":{\"end\"", "\"extra\":{\"end\":true},\"done\":{\"end\"")]
    [InlineData("\"request\":\"route\"", "\"timers\":{\"tick\":{\"request\":\"route\"}}")]
    public void ErrorsAreLocated(string original, string replacement)
    {
        var (bindings, policy, registry) = Fixture();
        var errors = TaskSimulationPlan.Prepare(Source.Replace(original, replacement), "json", bindings, policy, registry, out var plan);
        Assert.Null(plan);
        Assert.NotEmpty(errors);
        Assert.All(errors, x => Assert.True(x.Line > 0 && x.Column > 0 && x.Suggestion.Length > 0));
    }

    /// <summary>Rejects mismatched slot mode, deployment and independent policy revisions.</summary>
    [Fact]
    public void MetadataMustAgree()
    {
        var (bindings, policy, registry) = Fixture("background");
        Assert.NotEmpty(TaskSimulationPlan.Prepare(Source, "json", bindings, policy, registry, out _));
        (bindings, policy, registry) = Fixture();
        Assert.NotEmpty(TaskSimulationPlan.Prepare(Source, "json", bindings, policy with
        {
            Enabled = ["skip"]
        }, registry, out _));
        Assert.NotEmpty(TaskSimulationPlan.Prepare(Source, "json", bindings, policy with
        {
            Manifest = policy.Manifest with
            {
                Version = 2
            }
        }, registry, out _));
        Assert.NotEmpty(TaskSimulationPlan.Prepare(Source, "json", bindings, policy, new ServiceRegistry(new("foreign", "test"), []), out _));
    }
}

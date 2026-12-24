using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.UnitTests.HumanTasks;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Definitions;

/// <summary>Applies the versioned v1 definitions to SDK validators with independent, fixed installations.</summary>
public sealed class WorkflowConformanceTests
{
    private static string Fixture(string path) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", path.Replace('/', Path.DirectorySeparatorChar)));

    private static JsonElement Read(string path) => JsonSerializer.Deserialize<JsonElement>(Fixture(path));

    /// <summary>Pins the case inventories, synthetic formats and release coordinates without inferring runtime support.</summary>
    [Fact]
    public void VersionOneCasesUseTheReviewedIdentities()
    {
        static void CheckIds(JsonElement rows, string prefix, int count) =>
            Assert.Equal(Enumerable.Range(1, count).Select(i => FormattableString.Invariant($"{prefix}{i:D2}")),
                rows.EnumerateArray().Select(row => row.GetProperty("id").GetString()));

        static JsonElement Examples(string file, string kind, string release)
        {
            var examples = Read($"cases/{file}.json");
            Assert.Equal($"workflow-{kind}-examples/1", examples.GetProperty("format").GetString());
            Assert.True(examples.GetProperty("synthetic").GetBoolean());
            Assert.Equal(release, examples.GetProperty("release").GetString());
            return examples;
        }

        CheckIds(Read("cases/invalid.json"), "N", 40);
        var paths = Read("cases/paths.json");
        CheckIds(paths, "P", 21);
        CheckIds(Examples("event-waits", "event-wait", "example.timed-review@3").GetProperty("cases"), "E", 8);
        Examples("inspection", "inspection", "attendance.presence@2");
        var retries = Examples("retries", "retry", "attendance.presence@2");
        Assert.Equal(["Q-19", "D-17", "Q-20"], retries.GetProperty("operations").EnumerateArray()
            .Select(op => op.GetProperty("operationId").GetString()));

        var releases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in new[] { "publication", "follow-up", "review" })
        {
            var document = Read($"examples/{name}.json");
            Assert.Equal("workflow/1", document.GetProperty("language").GetString());
            foreach (var release in document.GetProperty("releases").EnumerateArray())
            {
                Assert.True(releases.Add($"{release.GetProperty("id")}@{release.GetProperty("version")}"));
            }
        }
        Assert.Equal(["attendance.permission@2", "attendance.presence@2", "editorial.article@1",
            "example.timed-review@3", "example.timed-review@4", "profile.device-registration@2", "support.ticket@1"],
            releases.Order(StringComparer.Ordinal));
        Assert.Equal(releases.Order(StringComparer.Ordinal),
            paths.EnumerateArray().Select(row => row.GetProperty("release").GetString()).Distinct().Order(StringComparer.Ordinal));
    }

    /// <summary>Runs one mutation against a clean definition after accepting its original release.</summary>
    /// <param name="id">Stable negative case in the version-one contract.</param>
    [Theory]
    [MemberData(nameof(Cases))]
    public void InvalidDefinitionNeverProducesAPlan(string id)
    {
        var mutation = Read("cases/invalid.json").EnumerateArray().Single(row => row.GetProperty("id").GetString() == id);
        var path = mutation.GetProperty("path").GetString()!;
        var expected = mutation.GetProperty("expected").GetString()!;
        Assert.Equal(expected == "invalid-shape" ? "schema" : "link", mutation.GetProperty("check").GetString());
        var example = mutation.GetProperty("example").GetString();
        var source = Fixture($"examples/{example}.json");
        var changed = Mutate(source, mutation, path);
        IReadOnlyList<WorkflowDiagnostic> diagnostics;
        if (example == "publication")
        {
            var compiler = new WorkflowCompiler();
            var baseline = compiler.Compile(source, "json");
            Assert.Empty(baseline.Diagnostics);
            Assert.Equal(("editorial.article", 1), (baseline.Plan!.ReleaseId, baseline.Plan.ReleaseVersion));
            var result = compiler.Compile(changed, "json");
            Assert.Null(result.Plan);
            diagnostics = result.Diagnostics;
        }
        else
        {
            Assert.Equal("review", example);
            var device = path.StartsWith("/releases/1/", StringComparison.Ordinal);
            var version = device || path.StartsWith("/releases/0/", StringComparison.Ordinal) ? 2 : 3;
            var (bindings, policy, registry) = TimedTaskFlowTests.Installation(version, device);
            Assert.Empty(TaskSimulationPlan.Prepare(source, "json", bindings, policy, registry, out var baseline));
            var graph = Assert.IsType<TaskSimulationPlan>(baseline).Graph;
            Assert.Equal((bindings.Selection.Target.Id, version), (graph.ReleaseId, graph.ReleaseVersion));
            diagnostics = TaskSimulationPlan.Prepare(changed, "json", bindings, policy, registry, out var rejected);
            Assert.Null(rejected);
            if (expected != "invalid-shape" && path.StartsWith("/releases/", StringComparison.Ordinal))
            {
                // A semantic error in one release must not change a valid sibling's installation.
                var other = TimedTaskFlowTests.Installation(version == 2 ? 3 : 2);
                string SelectedDigest(string document)
                {
                    Assert.Empty(TaskSimulationPlan.Prepare(document, "json", other.Bindings, other.Policy, other.Registry, out var task));
                    return Assert.IsType<TaskSimulationPlan>(task).Digest;
                }
                Assert.Equal(SelectedDigest(source), SelectedDigest(changed));
            }
        }
        // The linker checks the installed binding literally. BindingValidatorTests separately verifies
        // N21 against the service catalogue. Separate interactions are outside the supported task profile.
        var diagnostic = (id, expected) switch
        {
            ("N13", "ambiguous-transition") => (expected, "/machine/interrupts/0/when/ownerRejected"),
            ("N21", "policy-violation") => ("contract-mismatch", path),
            ("N31", "invalid-shape") => (expected, "/machine/tasks/review"),
            ("N39", "duplicate-interaction") => ("unsupported-feature", path),
            _ => (expected, path)
        };
        Assert.Contains(diagnostic, diagnostics.Select(issue => (issue.Code, issue.Path)));
        Assert.All(diagnostics, issue => Assert.True(issue.Line > 0 && issue.Column > 0));
    }

    /// <summary>Lists the expected cases independently of the contents of the fixture.</summary>
    /// <returns>One discoverable test per v1 negative identity.</returns>
    public static IEnumerable<object[]> Cases() =>
        Enumerable.Range(1, 40).Select(n => new object[] { FormattableString.Invariant($"N{n:D2}") });

    private static string Mutate(string source, JsonElement mutation, string path)
    {
        var root = JsonNode.Parse(source)!;
        var keys = path.Split('/')[1..];
        var parent = keys[..^1].Aggregate(root, (node, key) =>
            (node is JsonArray list ? list[int.Parse(key, CultureInfo.InvariantCulture)] : node[key])!);
        var last = keys[^1];
        if (mutation.GetProperty("op").GetString() == "remove")
        {
            Assert.True(parent.AsObject().Remove(last));
        }
        else
        {
            Assert.Equal("set", mutation.GetProperty("op").GetString());
            var value = JsonNode.Parse(mutation.GetProperty("value").GetRawText());
            if (parent is JsonArray array)
            {
                array[int.Parse(last, CultureInfo.InvariantCulture)] = value;
            }
            else
            {
                parent[last] = value;
            }
        }
        return root.ToJsonString();
    }
}

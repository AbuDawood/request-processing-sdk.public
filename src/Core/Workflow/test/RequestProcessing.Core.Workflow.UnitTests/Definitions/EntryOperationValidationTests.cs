using System.Text.Json.Nodes;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Definitions;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Definitions.EntryExample;

namespace RequestProcessing.Core.Workflow.UnitTests.Definitions;

/// <summary>Verifies syntax parity, source locations and semantic failures for offline entry requests.</summary>
public sealed class EntryOperationValidationTests
{
    private readonly EntryOperationValidator _validator = new(new ServiceRegistry(Route.Scope, [Binding()]));

    /// <summary>Exercises both formats with reordered fields and a request reached after a signal.</summary>
    [Fact]
    public void AuthoredNamesOrderAndStartAreIndependent()
    {
        Assert.Empty(_validator.Validate(JsonSource, "json", Plan()));
        Assert.Empty(_validator.Validate(YamlSource, "yaml", Plan()));

        const string json = """
            {"releases":[{"bind":{"assign":"example.assign@1"},"version":1,"use":"pick@3","id":"sample.route"}],
             "machine":{"states":{"done":{"end":true},"choose":{"when":{"missing":"idle","chosen":"done"},"request":"assign"},
                        "idle":{"when":{"submit":"choose","again":"idle"}}},
                        "slots":{"assign":"review.route@1"},"start":"idle","version":3,"id":"pick"},"language":"workflow/1"}
            """;
        const string yaml = """
            language: workflow/1
            machine:
              id: pick
              start: idle
              version: 3
              slots: { assign: review.route@1 }
              states:
                idle: { when: { again: idle, submit: choose } }
                choose: { request: assign, when: { chosen: done, missing: idle } }
                done: { end: true }
            releases: [{ id: sample.route, version: 1, use: pick@3, bind: { assign: example.assign@1 } }]
            """;
        Assert.Empty(_validator.Validate(json, "json", Plan("assign")));
        Assert.Empty(_validator.Validate(yaml, "yaml", Plan("assign")));
    }

    /// <summary>Checks reader, schema, identity, graph and outcome refusals in both formats.</summary>
    /// <param name="before">Text to locate in both fixtures.</param>
    /// <param name="after">Replacement mutation.</param>
    /// <param name="code">Expected error category.</param>
    /// <param name="path">Location of the error in the authored source.</param>
    [Theory]
    [InlineData("workflow/1", "workflow/2", "invalid-shape", "/language")]
    [InlineData("routing@1", "routing@01", "invalid-shape", "/releases/0/use")]
    [InlineData("routing@1", "routing@2", "unknown-machine", "/releases/0/use")]
    [InlineData("review.route@1", "review.route@0", "invalid-shape", "/machine/slots/route")]
    [InlineData("review.route@1", "review.route@2", "contract-mismatch", "/machine/slots/route")]
    [InlineData("review.route@1", "Review.route@1", "contract-mismatch", "/machine/slots/route")]
    [InlineData("example.assign@1", "example.assign@1000000000", "invalid-shape", "/releases/0/bind/route")]
    [InlineData("example.assign@1", "another.service@1", "policy-violation", "/releases/0/bind/route")]
    [InlineData("example.assign@1", "example.assign@2", "policy-violation", "/releases/0/bind/route")]
    [InlineData("sample.route", "sample.other", "selection-mismatch", "/releases/0/id")]
    [InlineData("chosen", "Chosen", "unknown-outcome", "/machine/states/ask/when/Chosen")]
    [InlineData("chosen", "chsoen", "missing-outcome", "/machine/states/ask/when/chosen")]
    public void EquivalentFailuresHaveStablePaths(string before, string after, string code, string path)
    {
        var errors = Pair(JsonSource.Replace(before, after), YamlSource.Replace(before, after));
        Assert.Contains(errors, error => error.Code == code && error.Path == path);
    }

    /// <summary>Checks exact syntax-specific coordinates and missing fields' nearest enclosing keys.</summary>
    [Fact]
    public void MisspelledOutcomeProducesBothOrderedErrorsAtTheirOwnCoordinates()
    {
        var json = JsonSource.Replace("chosen", "chsoen");
        var yaml = YamlSource.Replace("chosen", "chsoen");
        var errors = Pair(json, yaml);
        Assert.Collection(errors,
            issue => Assert.Equal(("missing-outcome", "/machine/states/ask/when/chosen"), (issue.Code, issue.Path)),
            issue => Assert.Equal(("unknown-outcome", "/machine/states/ask/when/chsoen"), (issue.Code, issue.Path)));
        AssertPosition(errors[0], json, "\"when\"");
        AssertPosition(errors[1], json, "\"chsoen\"");
        var other = _validator.Validate(yaml, "yaml", Plan());
        AssertPosition(other[0], yaml, "when:");
        AssertPosition(other[1], yaml, "chsoen:");
        Assert.Throws<NotSupportedException>(() => Assert.IsAssignableFrom<IList<WorkflowDiagnostic>>(errors).Clear());
    }

    /// <summary>Rejects ambiguous input before any binding or graph diagnostics can replace the source error.</summary>
    [Fact]
    public void StrictReaderAndSharedSchemaPreserveEscapedLocations()
    {
        var duplicate = Assert.Single(Pair("""{"bad/~":1,"bad/\u007e":2}""", "bad/~: 1\n\"bad/\\u007e\": 2"));
        Assert.Equal(("duplicate-key", "/bad~1~0"), (duplicate.Code, duplicate.Path));
        Assert.Equal((1, 12), (duplicate.Line, duplicate.Column));
        var field = Assert.Single(Pair(JsonSource.Replace("\"request\"", "\"bad/~\""),
            YamlSource.Replace("request:", "bad/~:")));
        Assert.Equal(("invalid-shape", "/machine/states/ask/bad~1~0"), (field.Code, field.Path));
        Assert.Equal("invalid-source", Assert.Single(_validator.Validate("{", "json", Plan())).Code);
        Assert.Equal("invalid-source", Assert.Single(_validator.Validate(YamlSource + "\n---\n{}", "yaml", Plan())).Code);
        Assert.Equal("invalid-source", Assert.Single(_validator.Validate(YamlSource.Replace("ask:", "&a ask:"), "yaml", Plan())).Code);
        var newline = Pair(JsonSource.Replace("routing@1", "routing@1\\n"), YamlSource.Replace("routing@1", "\"routing@1\\n\""));
        Assert.Equal("invalid-shape", Assert.Single(newline).Code);
    }

    /// <summary>Checks independent mistakes in the graph, release and binding together without exposing rejected values.</summary>
    [Fact]
    public void IndependentDiagnosticsUseOriginalFieldsAndOrdinalOrder()
    {
        var json = JsonSource.Replace("\"chosen\": \"ready\"", "\"chosen\": \"Absent\"");
        var yaml = YamlSource.Replace("chosen: ready", "chosen: Absent");
        static string Change(string source) => source.Replace("routing@1", "routing@2")
            .Replace("sample.route", "other").Replace("example.assign@1", "secret.name@1");
        var errors = Pair(Change(json), Change(yaml));
        Assert.Equal(new[] { "/machine/states/ask/when/chosen", "/releases/0/bind/route", "/releases/0/id", "/releases/0/use" },
            errors.Select(error => error.Path));
        Assert.Equal(new[] { "unknown-state", "policy-violation", "selection-mismatch", "unknown-machine" },
            errors.Select(error => error.Code));
        AssertPosition(errors[1], Change(json), "\"route\": \"secret");
        Assert.All(errors, error => Assert.DoesNotContain("secret", error.Message + error.Suggestion));
    }

    /// <summary>Locates an omitted binding at its intended slot with coordinates from the release object.</summary>
    [Fact]
    public void AbsentBindingUsesTheNearestOriginalObject()
    {
        var json = JsonSource.Replace(",\n      \"bind\": { \"route\": \"example.assign@1\" }", "");
        var yaml = YamlSource[..YamlSource.LastIndexOf("    bind:", StringComparison.Ordinal)];
        var error = Assert.Single(Pair(json, yaml));
        Assert.Equal(("missing-binding", "/releases/0/bind/route"), (error.Code, error.Path));
        AssertPosition(error, json, "{ \"id\": \"sample.route\"");
        AssertPosition(Assert.Single(_validator.Validate(yaml, "yaml", Plan())), yaml, "id: sample.route");
    }

    /// <summary>Checks incomplete, excessive and unsupported authoring constructs against the narrow profile.</summary>
    /// <param name="mutation">Individual change to a fresh routing document.</param>
    /// <param name="code">Expected failure category.</param>
    /// <param name="path">Field responsible for the failure.</param>
    [Theory]
    [InlineData("no-request", "request-count", "/machine/states")]
    [InlineData("another-request", "request-count", "/machine/states")]
    [InlineData("no-slot", "slot-count", "/machine/slots")]
    [InlineData("another-slot", "slot-count", "/machine/slots")]
    [InlineData("wrong-slot", "unknown-slot", "/machine/states/ask/request")]
    [InlineData("no-binding", "missing-binding", "/releases/0/bind/route")]
    [InlineData("dangling", "unknown-slot", "/releases/0/bind/other")]
    [InlineData("extra-release", "unsupported-feature", "/releases")]
    [InlineData("parameters", "unsupported-feature", "/releases/0/with")]
    [InlineData("timer", "unsupported-feature", "/machine/states/ask/timers")]
    [InlineData("task", "unsupported-feature", "/machine/states/ask/task")]
    [InlineData("interaction", "unsupported-feature", "/machine/interactions")]
    [InlineData("interrupt", "unsupported-feature", "/machine/interrupts")]
    [InlineData("bad-start", "unknown-state", "/machine/start")]
    [InlineData("bad-target", "unknown-state", "/machine/states/ask/when/chosen")]
    [InlineData("unreachable", "unreachable-state", "/machine/states/lost")]
    [InlineData("no-end", "no-reachable-terminal", "/machine/states")]
    [InlineData("loop", "automatic-loop", "/machine/states/ask/when/chosen")]
    [InlineData("no-routes", "missing-outcome", "/machine/states/ask/when")]
    [InlineData("empty-routes", "invalid-shape", "/machine/states/ask/when")]
    [InlineData("extra-outcome", "unknown-outcome", "/machine/states/ask/when/extra")]
    [InlineData("missing-outcome", "missing-outcome", "/machine/states/ask/when/chosen")]
    public void RejectsUnsupportedOrBrokenMachine(string mutation, string code, string path)
    {
        var document = JsonNode.Parse(JsonSource)!;
        var machine = document["machine"]!;
        var states = machine["states"]!;
        var ask = states["ask"]!;
        var routes = ask["when"]!;
        var release = document["releases"]![0]!;
        switch (mutation)
        {
            case "no-request":
                ask.AsObject().Remove("request");
                break;
            case "another-request":
                states["hold"] = ask.DeepClone();
                break;
            case "no-slot":
                machine.AsObject().Remove("slots");
                break;
            case "another-slot":
                machine["slots"]!["other"] = "example.other@2";
                break;
            case "wrong-slot":
                ask["request"] = "Route";
                break;
            case "no-binding":
                release.AsObject().Remove("bind");
                break;
            case "dangling":
                release["bind"]!["other"] = "example.other@2";
                break;
            case "extra-release":
                document["releases"]!.AsArray().Add(release.DeepClone());
                break;
            case "parameters":
                release["with"] = JsonNode.Parse("""{"route":{}}""");
                break;
            case "timer":
                ask["timers"] = JsonNode.Parse("""{"alarm":{"request":"route"}}""");
                break;
            case "task":
                ask["task"] = JsonNode.Parse("""{"use":"review"}""");
                break;
            case "interaction":
                machine["interactions"] = JsonNode.Parse("""
                    {"approve":{"states":["ask"],"authorize":"route","request":"route"}}
                    """);
                break;
            case "interrupt":
                machine["interrupts"] = JsonNode.Parse("""[{"from":["ask"],"when":{"stop":"hold"}}]""");
                break;
            case "bad-start":
                machine["start"] = "absent";
                break;
            case "bad-target":
                routes["chosen"] = "absent";
                break;
            case "unreachable":
                states["lost"] = JsonNode.Parse("""{"end":true}""");
                break;
            case "no-end":
                states["hold"] = JsonNode.Parse("""{"when":{"again":"ask"}}""");
                states["ready"] = states["hold"]!.DeepClone();
                break;
            case "loop":
                routes["chosen"] = "ask";
                break;
            case "no-routes":
                ask.AsObject().Remove("when");
                break;
            case "empty-routes":
                ask["when"] = new JsonObject();
                break;
            case "extra-outcome":
                routes["extra"] = "ready";
                break;
            case "missing-outcome":
                routes.AsObject().Remove("chosen");
                break;
            default:
                throw new ArgumentException(nameof(mutation));
        }

        var errors = _validator.Validate(document.ToJsonString(), "json", Plan());
        Assert.Contains(errors, issue => (issue.Code, issue.Path) == (code, path));
    }

    private IReadOnlyList<WorkflowDiagnostic> Pair(string json, string yaml)
    {
        var first = _validator.Validate(json, "json", Plan());
        var second = _validator.Validate(yaml, "yaml", Plan());
        Assert.NotEmpty(first);
        Assert.Equal(first.Select(issue => (issue.Code, issue.Path)), second.Select(issue => (issue.Code, issue.Path)));
        foreach (var issue in first.Concat(second))
        {
            Assert.True(issue.Line >= 1 && issue.Column >= 1);
            Assert.False(string.IsNullOrWhiteSpace(issue.Message));
            Assert.False(string.IsNullOrWhiteSpace(issue.Suggestion));
        }

        return first;
    }

    private static void AssertPosition(WorkflowDiagnostic issue, string source, string field)
    {
        var index = source.IndexOf(field, StringComparison.Ordinal);
        Assert.True(index >= 0);
        Assert.Equal((source[..index].Count(c => c == '\n') + 1, index - source.LastIndexOf('\n', index)),
            (issue.Line, issue.Column));
    }
}

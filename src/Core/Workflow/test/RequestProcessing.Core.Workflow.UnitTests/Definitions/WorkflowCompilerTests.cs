using System.Text.Json.Nodes;
using RequestProcessing.Core.Workflow.Definitions;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Definitions;

/// <summary>Checks the authored document boundary independently of any runtime.</summary>
public sealed class WorkflowCompilerTests
{
    private const string ArticleDigest = "e61850e5d100a1001e137f3c96c0540d52dd134e08f5914eede43d21188c4f68";
    private readonly WorkflowCompiler compiler = new();

    /// <summary>Checks the exact graph and independently calculated release identity in either syntax.</summary>
    /// <param name="format">Source format and example extension.</param>
    [Theory]
    [InlineData("json")]
    [InlineData("yaml")]
    public void PublicationCompilesToTheReferencePlan(string format)
    {
        var plan = Compile(Example("publication", format), format);
        Assert.Equal(("editorial.article", 1), (plan.ReleaseId, plan.ReleaseVersion));
        Assert.Equal(("publication", 1), (plan.MachineId, plan.MachineVersion));
        Assert.Equal(ArticleDigest, plan.Digest);
        Assert.Equal("10fbcd6b9efd11ffac79be910a14904bbe81d0c19f98a703fbbc53a4fc14c751", plan.MachineDigest);
        Assert.Equal("draft", plan.Start);
        Assert.Equal(3, plan.States.Count);
        Assert.Equal("review", plan.States["draft"].Transitions["submit"]);
        Assert.Equal("draft", plan.States["review"].Transitions["revise"]);
        Assert.Equal("published", plan.States["review"].Transitions["accept"]);
        Assert.False(plan.States["review"].IsTerminal);
        Assert.True(plan.States["published"].IsTerminal);
        Assert.Empty(plan.States["published"].Transitions);
        AssertReadOnly(plan.States);
        AssertReadOnly(plan.States["review"].Transitions);
    }

    /// <summary>Requires the same schema rejection at the original source location in both package modes.</summary>
    /// <param name="format">Syntax of the pinned release fixture.</param>
    /// <param name="member">Valid start member to replace with an integer.</param>
    /// <param name="replacement">Invalid typed value at the same source location.</param>
    [Theory]
    [InlineData("json", "\"start\": \"draft\"", "\"start\": 8")]
    [InlineData("yaml", "start: draft", "start: 8")]
    public void StartRequiresANameInEitherSyntax(string format, string member, string replacement)
    {
        var invalid = Example("publication", format).Replace(member, replacement, StringComparison.Ordinal);
        var issue = Reject(invalid, format, "invalid-shape");
        Assert.Equal("/machine/start", issue.Path);
        Assert.Contains(replacement, invalid.Split('\n')[issue.Line - 1]);
    }

    /// <summary>Verifies equivalent key order and escape variants hash identically while altered edges do not.</summary>
    [Fact]
    public void IdentityDependsOnTheLinkedGraph()
    {
        const string reordered = """
            {"releases":[{"use":"publication@1","version":1,"id":"editorial.article"}],
             "machine":{"states":{"published":{"end":true},"review":{"when":{"accept":"published","revise":"draft"}},
                                  "draft":{"when":{"submit":"review"}}},"start":"draft","version":1,"id":"publication"},
             "l\u0061nguage":"workflow/1"}
            """;
        Assert.Equal(ArticleDigest, Compile(reordered, "json").Digest);
        var changed = Compile(reordered.Replace("\"revise\":\"draft\"", "\"revise\":\"published\""), "json");
        Assert.NotEqual(ArticleDigest, changed.Digest);
        Assert.Equal("published", changed.States["review"].Transitions["revise"]);
    }

    /// <summary>Checks arbitrary valid names, quoted strings and case-sensitive signal selection.</summary>
    [Fact]
    public void NamesAndVersionAreIndependentOfTheFixture()
    {
        const string yaml = """
            language: workflow/1
            machine:
              id: Item_2
              version: 999999999
              start: 'yes'
              states:
                'yes': { when: { Send: END, send: 'yes' } }
                END: { end: true }
            releases: [{ id: example.v2, version: 6, use: Item_2@999999999 }]
            """;
        var plan = Compile(yaml, "yaml");
        Assert.Equal("END", plan.States["yes"].Transitions["Send"]);
        Assert.Equal("yes", plan.States["yes"].Transitions["send"]);
        Assert.Equal(999999999, plan.MachineVersion);
        Assert.Equal(6, plan.ReleaseVersion);
    }

    /// <summary>Applies each approved publication mutation to a clean copy and checks the declared rejection.</summary>
    /// <param name="id">Case identifier from the negative fixture.</param>
    [Theory]
    [InlineData("N07")]
    [InlineData("N08")]
    [InlineData("N28")]
    public void InvalidPublicationCaseLocatesTheOffendingField(string id)
    {
        var mutation = JsonNode.Parse(Fixture("cases/invalid.json"))!.AsArray().Single(row => row!["id"]!.GetValue<string>() == id)!;
        var path = mutation["path"]!.GetValue<string>();
        var keys = path.Split('/')[1..];
        var document = JsonNode.Parse(Example("publication", "json"))!;
        var parent = keys[..^1].Aggregate(document, (node, key) => node[key]!);
        parent[keys[^1]] = mutation["value"]!.DeepClone();
        var diagnostic = Reject(document.ToJsonString(), "json", mutation["expected"]!.GetValue<string>());
        Assert.Equal(path, diagnostic.Path);
    }

    /// <summary>Verifies that the duplicate, including escape normalization and pointer escaping, is located.</summary>
    /// <param name="format">Document encoding under test.</param>
    /// <param name="source">Two different spellings of the same key.</param>
    [Theory]
    [InlineData("json", "{\n  \"m\": {\"a~/\":1,\n  \"a\\u007e/\":2}}")]
    [InlineData("yaml", "m:\n  a~/: 1\n  \"a\\u007e/\": 2")]
    public void DuplicateDecodedKeysAreRejectedAtTheirSecondOccurrence(string format, string source)
    {
        var diagnostic = Reject(source, format, "duplicate-key");
        Assert.Equal("/m/a~0~1", diagnostic.Path);
        Assert.Equal((3, 3), (diagnostic.Line, diagnostic.Column));
    }

    /// <summary>Rejects YAML constructs with implicit, executable or non-unique interpretations.</summary>
    /// <param name="fragment">A forbidden value or key in an otherwise recognizable mapping.</param>
    [Theory]
    [InlineData("id: &shared publication")]
    [InlineData("id: *missing")]
    [InlineData("id: !!str publication")]
    [InlineData("id: !custom publication")]
    [InlineData("<<: { id: publication }")]
    [InlineData("true: publication")]
    [InlineData("[key]: publication")]
    [InlineData("id: yes")]
    [InlineData("id: !!str \"publication\"")]
    [InlineData("id: True")]
    [InlineData("id: ON")]
    [InlineData("id: Null")]
    [InlineData("id: 2026-12-15")]
    [InlineData("id: ~")]
    [InlineData("id: .inf")]
    [InlineData("version: 01")]
    [InlineData("version: +1")]
    [InlineData("version: 1.0")]
    [InlineData("version: 1e0")]
    [InlineData("version: 0x1")]
    [InlineData("version: 9007199254740992")]
    public void NonPortableYamlIsRejectedDuringIngestion(string fragment)
    {
        var source = Example("publication", "yaml").Replace("id: publication", fragment);
        var issue = Reject(source, "yaml", "invalid-source");
        Assert.Equal(3, issue.Line);
        Assert.StartsWith("/machine", issue.Path);
    }

    /// <summary>Confirms later documents cannot replace an earlier graph.</summary>
    [Fact]
    public void MultipleYamlDocumentsAreRejected()
    {
        var yaml = Example("publication", "yaml");
        Reject(yaml + "\n---\n" + yaml, "yaml", "invalid-source");
    }

    /// <summary>Checks numbers are rejected before coercion and malformed text returns a diagnostic.</summary>
    /// <param name="source">Invalid strict JSON input.</param>
    [Theory]
    [InlineData("{\"n\":1.0}")]
    [InlineData("{\"n\":1.1}")]
    [InlineData("{\"n\":1.1e9}")]
    [InlineData("{\"n\":1e0}")]
    [InlineData("{\"n\":9007199254740992}")]
    [InlineData("{\"n\":-9007199254740992}")]
    [InlineData("{\"n\":01}")]
    [InlineData("{\"id\":\"\\uD800\"}")]
    [InlineData("{\"id\":\"invalid\",}")]
    [InlineData("{}{}")]
    [InlineData("")]
    public void NonPortableJsonDoesNotThrow(string source)
    {
        Reject(source, "json", "invalid-source");
    }

    /// <summary>Checks malformed text cannot silently become a replacement character when encoded.</summary>
    [Fact]
    public void UnpairedSurrogateInSourceFails()
    {
        Reject("{\"x\":\"\uD800\"}", "json", "invalid-source");
    }

    /// <summary>Verifies schema constraints and graph errors remain distinguishable from parser errors.</summary>
    /// <param name="before">Part of a valid publication source.</param>
    /// <param name="after">Replacement introducing the defect.</param>
    /// <param name="code">Stable reason the document must be rejected.</param>
    [Theory]
    [InlineData("start: draft", "", "invalid-shape")]
    [InlineData("start: draft", "start: missing", "unknown-state")]
    [InlineData("when: { submit: review }", "when: { submit: published }", "unreachable-state")]
    [InlineData("published: { end: true }", "published: { when: { again: draft } }", "no-reachable-terminal")]
    [InlineData("publication@1", "publication@2", "unknown-machine")]
    [InlineData("version: 1", "version: '1'", "invalid-shape")]
    [InlineData("accept: published", "\"accept\\n\": published", "invalid-shape")]
    [InlineData("publication@1", "\"publication@1\\n\"", "invalid-shape")]
    [InlineData("start: draft", "start: null", "invalid-shape")]
    [InlineData("id: publication", "id: 1", "invalid-shape")]
    [InlineData("version: 1", "version: -0", "invalid-shape")]
    [InlineData("version: 1", "version: 1000000000", "invalid-shape")]
    [InlineData("published: { end: true }", "published: { end: false }", "invalid-shape")]
    [InlineData("id: publication", "id: \"publication\\n\"", "invalid-shape")]
    public void InvalidStructureOrGraphNeverProducesAPlan(string before, string after, string code)
    {
        Reject(Example("publication", "yaml").Replace(before, after), "yaml", code);
    }

    /// <summary>Distinguishes a valid feature outside the profile from malformed source.</summary>
    /// <param name="format">Format and extension of the follow-up fixture.</param>
    [Theory]
    [InlineData("json")]
    [InlineData("yaml")]
    public void TimersAndServiceSlotsAreUnsupported(string format)
    {
        var issue = Reject(Example("follow-up", format), format, "unsupported-feature");
        Assert.Equal("/machine/slots", issue.Path);
    }

    /// <summary>Rejects ambiguous release selection even when both release revisions conform to the language.</summary>
    [Fact]
    public void AdditionalReleaseIsUnsupported()
    {
        var document = JsonNode.Parse(Example("publication", "json"))!;
        var releases = document["releases"]!.AsArray();
        var next = releases[0]!.DeepClone();
        next["version"] = 2;
        releases.Add(next);
        Assert.Equal("/releases", Reject(document.ToJsonString(), "json", "unsupported-feature").Path);
    }

    /// <summary>Reports malformed YAML syntax and invalid escapes as source failures.</summary>
    /// <param name="source">Incorrect mapping, closing token or escaped string.</param>
    [Theory]
    [InlineData("")]
    [InlineData("id: {")]
    [InlineData("id: [}")]
    [InlineData("id: \"\\uD800\"")]
    [InlineData("id: \"\\UFFFFFFFF\"")]
    public void MalformedYamlNeverProducesAPlan(string source)
    {
        Reject(source, "yaml", "invalid-source");
    }

    /// <summary>Locates a malformed field by its escaped JSON Pointer rather than the parent state.</summary>
    [Fact]
    public void UnknownFieldPathEscapesSlashesAndTildes()
    {
        var root = JsonNode.Parse(Example("publication", "json"))!;
        root["machine"]!["states"]!["draft"]!["bad/~"] = true;
        var text = root.ToJsonString();
        var error = Reject(text, "json", "invalid-shape");
        Assert.Equal("/machine/states/draft/bad~1~0", error.Path);
        Assert.Equal(text.IndexOf("\"bad/~\"", StringComparison.Ordinal) + 1, error.Column);
    }

    /// <summary>Counts Unicode characters on the failing line instead of UTF-8 bytes.</summary>
    [Fact]
    public void SyntaxColumnCountsCharacters()
    {
        var error = Reject("{\n\"é\":1,}", "json", "invalid-source");
        Assert.Equal(2, error.Line);
        Assert.Equal(7, error.Column);
    }

    private static void AssertReadOnly<T>(IReadOnlyDictionary<string, T> map)
    {
        if (map is IDictionary<string, T> dictionary)
        {
            Assert.Throws<NotSupportedException>(() => dictionary.Clear());
        }
    }

    private static string Fixture(string path) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", path.Replace('/', Path.DirectorySeparatorChar)));

    private static string Example(string name, string format) => Fixture($"examples/{name}.{format}");

    private WorkflowPlan Compile(string source, string format)
    {
        var result = compiler.Compile(source, format);
        Assert.Empty(result.Diagnostics);
        return Assert.IsType<WorkflowPlan>(result.Plan);
    }

    private WorkflowDiagnostic Reject(string source, string format, string expected)
    {
        var result = compiler.Compile(source, format);
        Assert.Null(result.Plan);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(expected, diagnostic.Code);
        Assert.True(diagnostic.Line >= 1 && diagnostic.Column >= 1);
        Assert.False(string.IsNullOrWhiteSpace(diagnostic.Message));
        Assert.False(string.IsNullOrWhiteSpace(diagnostic.Suggestion));
        return diagnostic;
    }
}

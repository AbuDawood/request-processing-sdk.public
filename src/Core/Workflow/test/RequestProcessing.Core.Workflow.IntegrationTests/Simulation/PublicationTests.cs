using System.Text.Json;
using System.Text.Json.Nodes;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using Xunit;
using Xunit.Sdk;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Simulation;

/// <summary>Checks the native execution of article releases against the authored paths.</summary>
public sealed class PublicationTests
{
    /// <summary>Checks both visits to draft and review and the final committed publication.</summary>
    /// <param name="format">Source format of the article definition.</param>
    /// <returns>Completes after all P01 checkpoints have been verified.</returns>
    [Theory]
    [InlineData("json")]
    [InlineData("yaml")]
    public async Task RevisionReentersDraftAndReviewBeforePublication(string format)
    {
        var result = await RunPathAsync(format, "P01");

        Assert.Equal(SimulationStatus.Completed, result.Status);
        Assert.Distinct(result.Observations.Select(step => step.VisitId));
        Assert.Equal("completed", result.Observations[^1].Checkpoint);
        Assert.All(result.Observations.SkipLast(1), step => Assert.Equal("waiting", step.Checkpoint));
    }

    /// <summary>Checks that an early acceptance leaves the initial draft wait open.</summary>
    /// <param name="format">Source format of the article definition.</param>
    /// <returns>Completes after the P02 input disposition and unchanged visit have been verified.</returns>
    [Theory]
    [InlineData("json")]
    [InlineData("yaml")]
    public async Task AcceptanceInDraftPreservesTheOriginalWait(string format)
    {
        var result = await RunPathAsync(format, "P02");

        Assert.Equal(SimulationStatus.Waiting, result.Status);
        Assert.Equal(result.Observations[0].VisitId, result.Observations[1].VisitId);
        Assert.All(result.Observations, step => Assert.Equal("waiting", step.Checkpoint));
    }

    /// <summary>Checks that submission cannot reuse an acceptance already rejected in draft.</summary>
    /// <returns>Completes once only a fresh acceptance has closed the review.</returns>
    [Fact]
    public async Task SubmittedDraftWaitsForANewAcceptance()
    {
        var simulator = new WorkflowCoreSimulator();
        var plan = ArticleFixture.Compile("json");

        var pending = await simulator.SimulateAsync(plan, ["accept", "submit"]);
        var result = await simulator.SimulateAsync(plan, ["accept", "submit", "accept"]);

        Assert.Equal(SimulationStatus.Waiting, pending.Status);
        Assert.Equal(new[] { "draft", "draft", "review" }, pending.Observations.Select(step => step.State));
        Assert.Equal(SimulationStatus.Completed, result.Status);
        Assert.Equal(new[] { "draft", "draft", "review", "published" },
            result.Observations.Select(step => step.State));
        Assert.Equal(new[] { "applied", "unhandled", "applied", "applied" },
            result.Observations.Select(step => step.Disposition));
        Assert.Equal("waiting", result.Observations[2].Checkpoint);
        Assert.Equal("completed", result.Observations[3].Checkpoint);
    }

    /// <summary>Changes a single destination under a fresh revision and verifies the new native path.</summary>
    /// <returns>Completes after proving that the old expectation fails against the edited graph.</returns>
    [Fact]
    public async Task RevisedEdgeChangesTheNativePathEvenWhenTheOldPathIsExpected()
    {
        var source = JsonNode.Parse(ArticleFixture.Source("json"))!;
        var machine = source["machine"]!;
        machine["version"] = 2;
        machine["states"]!["review"]!["when"]!["revise"] = "published";
        var release = source["releases"]![0]!;
        release["version"] = 2;
        release["use"] = "publication@2";
        var edited = new WorkflowCompiler().Compile(source.ToJsonString(), "json");
        Assert.Empty(edited.Diagnostics);
        Assert.NotNull(edited.Plan);

        var simulator = new WorkflowCoreSimulator();
        string[] signals = ["submit", "revise"];
        var original = await simulator.SimulateAsync(ArticleFixture.Compile("json"), signals);
        var revised = await simulator.SimulateAsync(edited.Plan, signals);

        Assert.Equal(SimulationStatus.Waiting, original.Status);
        Assert.Equal(SimulationStatus.Completed, revised.Status);
        Assert.NotEqual(original.Evidence.ReleaseDigest, revised.Evidence.ReleaseDigest);
        Assert.NotEqual(original.Evidence.DefinitionId, revised.Evidence.DefinitionId);
        Assert.Equal(1, original.Evidence.ReleaseVersion);
        Assert.Equal(2, revised.Evidence.ReleaseVersion);
        Assert.Equal("1", original.Evidence.DefinitionVersion);
        Assert.Equal("1", revised.Evidence.DefinitionVersion);

        var oldPath = new[] { "draft", "review", "draft" };
        Assert.Equal(oldPath, original.Observations.Select(step => step.State));
        Assert.Throws<EqualException>(() => Assert.Equal(oldPath, revised.Observations.Select(step => step.State)));
        Assert.Equal(new[] { "draft", "review", "published" }, revised.Observations.Select(step => step.State));
        Assert.Equal("completed", revised.Observations[^1].Checkpoint);
    }

    /// <summary>Preserves opaque provider identifiers independently of the public numeric release.</summary>
    [Fact]
    public void EvidenceRoundTripsOpaqueRevisionsAndSteps()
    {
        var plan = ArticleFixture.Compile("yaml");
        var evidence = new SimulationEvidence(plan.Digest, "article", "release-blue", "compiler", "adapter", "engine",
            new Dictionary<string, string> { ["draft"] = "wait:editor" }, plan.ReleaseId, plan.ReleaseVersion);

        var json = JsonSerializer.Serialize(evidence, JsonSerializerOptions.Web);
        using var document = JsonDocument.Parse(json);
        var wire = document.RootElement;
        Assert.Equal("editorial.article", wire.GetProperty("releaseId").GetString());
        Assert.Equal(1, wire.GetProperty("releaseVersion").GetInt32());
        Assert.Equal("release-blue", wire.GetProperty("definitionVersion").GetString());
        Assert.Equal("wait:editor", wire.GetProperty("stateSteps").GetProperty("draft").GetString());

        var copy = JsonSerializer.Deserialize<SimulationEvidence>(json, JsonSerializerOptions.Web);
        Assert.NotNull(copy);
        Assert.Equal(evidence.DefinitionVersion, copy.DefinitionVersion);
        Assert.Equal(evidence.StateSteps["draft"], copy.StateSteps["draft"]);
        Assert.Equal(evidence.ReleaseId, copy.ReleaseId);
        Assert.Equal(evidence.ReleaseVersion, copy.ReleaseVersion);
    }

    private static async Task<SimulationResult> RunPathAsync(string format, string caseId)
    {
        var plan = ArticleFixture.Compile(format);
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "cases", "paths.json");
        using var cases = JsonDocument.Parse(File.ReadAllText(path));
        var scenario = cases.RootElement.EnumerateArray().Single(item => item.GetProperty("id").GetString() == caseId);
        var steps = scenario.GetProperty("steps").EnumerateArray().ToArray();
        var signals = steps.Skip(1).Select(step => step.GetProperty("signal").GetString()!).ToArray();

        var result = await new WorkflowCoreSimulator().SimulateAsync(plan, signals);

        Assert.Equal(scenario.GetProperty("release").GetString(), $"{plan.ReleaseId}@{plan.ReleaseVersion}");
        Assert.Equal(steps.Select(step => step.GetProperty("state").GetString()),
            result.Observations.Select(step => step.State));
        Assert.Equal(steps.Select(step => step.GetProperty("disposition").GetString()),
            result.Observations.Select(step => step.Disposition));
        Assert.All(result.Observations, step =>
        {
            Assert.NotEmpty(step.VisitId);
            Assert.Empty(step.Issued);
            Assert.Equal($"/machine/states/{step.State}", step.SourcePath);
            Assert.Contains(step.State, result.Evidence.StateSteps.Keys);
        });

        var evidence = result.Evidence;
        Assert.Equal(plan.Digest, evidence.ReleaseDigest);
        Assert.NotEmpty(evidence.DefinitionId);
        Assert.NotEmpty(evidence.DefinitionVersion);
        Assert.Equal(plan.ReleaseId, evidence.ReleaseId);
        Assert.Equal(plan.ReleaseVersion, evidence.ReleaseVersion);
        Assert.NotEmpty(evidence.CompilerVersion);
        Assert.NotEmpty(evidence.AdapterVersion);
        Assert.NotEmpty(evidence.EngineVersion);
        Assert.All(evidence.StateSteps.Values, id => Assert.NotEmpty(id));
        Assert.Equal(plan.States.Keys.Order(StringComparer.Ordinal), evidence.StateSteps.Keys.Order(StringComparer.Ordinal));
        Assert.Distinct(evidence.StateSteps.Values);
        return result;
    }
}

/// <summary>Loads the article definition copied from the language examples into the test output.</summary>
internal static class ArticleFixture
{
    /// <summary>Reads a source document without modifying its whitespace or keys.</summary>
    /// <param name="format">The JSON or YAML extension of the example.</param>
    /// <returns>The original article definition text.</returns>
    internal static string Source(string format) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "examples", $"publication.{format}"));

    /// <summary>Requires the original article fixture to compile without diagnostics.</summary>
    /// <param name="format">The example source format passed to the neutral compiler.</param>
    /// <returns>The validated plan to execute in the isolated host.</returns>
    internal static WorkflowPlan Compile(string format)
    {
        var result = new WorkflowCompiler().Compile(Source(format), format);
        Assert.Empty(result.Diagnostics);
        Assert.NotNull(result.Plan);
        return result.Plan;
    }
}

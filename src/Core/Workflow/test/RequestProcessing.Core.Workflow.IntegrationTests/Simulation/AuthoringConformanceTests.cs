using System.Diagnostics;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using Xunit;
using Xunit.Abstractions;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Simulation;

/// <summary>Measures paired private authoring runs using actual Workflow Core checkpoints.</summary>
/// <param name="output">Receives provider identities, sample counts and bounded observation timings.</param>
public sealed class AuthoringConformanceTests(ITestOutputHelper output)
{
    /// <summary>Runs the versioned article and timed authoring studies concurrently on independent hosts.</summary>
    /// <returns>Completion after all private hosts stop and each original release is verified.</returns>
    [Fact]
    public async Task ConcurrentComparisonsKeepSeparateCheckpointsAndEffects()
    {
        const int repetitions = 3;
        var checkpoint = TimeSpan.FromSeconds(5);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var paths = JsonDocument.Parse(Read(Path.Combine("cases", "paths.json")));
        using var study = JsonDocument.Parse(Read("definition-preview.study.json"));
        var article = paths.RootElement.EnumerateArray().Single(x => x.GetProperty("id").GetString() == "P01");
        var steps = article.GetProperty("steps").EnumerateArray().ToArray();
        var signals = steps.Skip(1).Select(x => x.GetProperty("signal").GetString()!).ToArray();
        var compiler = new WorkflowCompiler();
        var first = compiler.Compile(ArticleFixture.Source("yaml"), "yaml");
        var second = compiler.Compile(Read("publication-v2.json"), "json");
        var script = WorkflowComparisonTests.ReadScript(study.RootElement);
        var before = WorkflowComparisonTests.Plan(3, "yaml");
        var after = WorkflowComparisonTests.Plan(4, "json");
        var visits = new HashSet<string>(StringComparer.Ordinal);
        var scripts = new HashSet<string>(StringComparer.Ordinal);
        var completed = 0;
        var waiting = 0;
        var transfers = 0;
        var started = Stopwatch.GetTimestamp();
        for (int iteration = 1; iteration <= repetitions; iteration++)
        {
            var tick = Stopwatch.GetTimestamp();
            var simple = WorkflowComparison.CompareAsync(first, second, signals, checkpoint, budget.Token);
            var timed = WorkflowComparison.CompareAsync(before, after, script, checkpoint, budget.Token);
            var pair = await Task.WhenAll(simple, timed);
            var elapsed = Stopwatch.GetElapsedTime(tick);
            var publication = pair[0];
            var review = pair[1];
            Assert.Equal(2, publication.FirstDifference);
            Assert.Equal(steps.Select(x => x.GetProperty("state").GetString()),
                publication.Before.Native.Observations.Select(x => x.State));
            Assert.Equal("editing", publication.After.Samples[2].State);
            Assert.Equal(first.Plan!.Digest, publication.Before.Native.Evidence.ReleaseDigest);
            Assert.Equal(second.Plan!.Digest, publication.After.Native.Evidence.ReleaseDigest);
            Assert.Equal(1, review.FirstDifference);
            var expected = study.RootElement.GetProperty("expected");
            WorkflowComparisonTests.CheckStudyRun(review.Before, before, expected[0], script);
            WorkflowComparisonTests.CheckStudyRun(review.After, after, expected[1], script);
            Assert.NotEqual(publication.ScenarioDigest, review.ScenarioDigest);
            foreach (var comparison in pair)
            {
                scripts.Add(comparison.ScenarioDigest);
                foreach (var run in new[] { comparison.Before, comparison.After })
                {
                    var native = run.Native;
                    var evidence = native.Evidence;
                    Assert.Equal(publication.Before.Native.Evidence.EngineVersion, evidence.EngineVersion);
                    Assert.Equal(run.Deployment == null ? SimulationStatus.Completed : SimulationStatus.Waiting, native.Status);
                    Assert.All(native.Observations, observation =>
                    {
                        Assert.True(visits.Add(observation.VisitId));
                        Assert.Contains(observation.State, evidence.StateSteps.Keys);
                        Assert.Empty(observation.Issued);
                    });
                    Assert.All(run.Samples, sample =>
                    {
                        var observed = native.Observations[sample.Visit - 1];
                        Assert.Equal(observed.VisitId, sample.VisitId);
                        Assert.Equal(observed.State, sample.State);
                        Assert.Equal(observed.Checkpoint, sample.Checkpoint);
                    });
                    if (native.Status == SimulationStatus.Completed)
                    {
                        completed++;
                    }
                    else
                    {
                        waiting++;
                        transfers += run.Samples[^1].TransferIntents;
                    }
                }
            }
            var engine = review.Before.Native.Evidence;
            output.WriteLine(FormattableString.Invariant(
                $"round={iteration} concurrentComparisons=2 hosts=4 elapsedMs={elapsed.TotalMilliseconds:F2} provider={review.Before.Deployment!.Provider}@{review.Before.Deployment.ProviderVersion} engine={engine.EngineVersion} adapter={engine.AdapterVersion} compiler={engine.CompilerVersion}"));
        }
        Assert.Equal(2, scripts.Count);
        Assert.Equal((6, 6, 6, 54), (completed, waiting, transfers, visits.Count));
        output.WriteLine(FormattableString.Invariant(
            $"rounds={repetitions} completed={completed} waiting={waiting} transfers={transfers} visits={visits.Count} checkpointSeconds={checkpoint.TotalSeconds} totalMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F2}"));
    }

    private static string Read(string path) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", path));
}

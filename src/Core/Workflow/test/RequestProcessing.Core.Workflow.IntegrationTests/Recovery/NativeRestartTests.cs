using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Recovery;

/// <summary>Checks the private article store across process exits and concurrent isolated allocations.</summary>
public sealed class NativeRestartTests
{
    /// <summary>Runs only when the developer has explicitly requested SQL Server qualification.</summary>
    private sealed class SqlRecoveryFactAttribute : FactAttribute
    {
        /// <summary>Distinguishes an ordinary solution run from a requested probe with missing prerequisites.</summary>
        public SqlRecoveryFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("A1_RECOVERY_DIR") is null
                && Environment.GetEnvironmentVariable("A1_SQL_PROFILE") is null)
            {
                Skip = "Opt in with A1_RECOVERY_DIR and the private SQL profile. See Recovery/README.md.";
            }
        }
    }

    /// <summary>Checks original v1 execution and duplicate publication against two separate SQL stores.</summary>
    /// <returns>Completes after fresh readers verify the two retained, independently completed instances.</returns>
    [SqlRecoveryFact]
    public async Task ColdWorkersContinueTheOriginalReviewOnItsPinnedGraph()
    {
        var root = Environment.GetEnvironmentVariable("A1_RECOVERY_DIR")!;
        Assert.True(Path.IsPathFullyQualified(root));
        Assert.True(File.Exists(Environment.GetEnvironmentVariable("A1_SQL_PROFILE")));
        var worker = Path.Combine(root, "worker",
            "RequestProcessing.Core.Workflow.IntegrationTests.Recovery.NativeRestartWorker.dll");
        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(worker)));
        var run = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N")));
        var first = new Probe("a1_01", worker, hash, run.FullName);
        var second = new Probe("a1_02", worker, hash, run.FullName);

        var conflicts = await Task.WhenAll(first.RunAsync("conflict"), second.RunAsync("conflict"));
        Assert.All(conflicts, r => Assert.True(r.GetProperty("rejectedBeforeConnection").GetBoolean()));
        Assert.NotEqual(first.Database, second.Database);
        var setup = await Task.WhenAll(first.RunAsync("prepare"), second.RunAsync("prepare"));
        Assert.All(setup, r => Assert.Equal(10, r.GetProperty("expected").GetArrayLength()));
        var ids = await Task.WhenAll(CheckStoreAsync(first), CheckStoreAsync(second));
        Assert.NotEqual(ids[0], ids[1]);
        Assert.True(first.Started < second.Finished && second.Started < first.Finished,
            "The two start processes must overlap to demonstrate concurrent isolation.");
    }

    private static async Task<string> CheckStoreAsync(Probe probe)
    {
        var denied = await probe.RunAsync("permissions");
        Assert.Equal(262, denied.GetProperty("runtimeDdl").GetInt32());
        Assert.Equal(916, denied.GetProperty("runtimeCrossRead").GetInt32());
        Assert.Equal(916, denied.GetProperty("migrationCrossRead").GetInt32());

        var start = await probe.RunAsync("start");
        var firstPid = probe.ProcessId;
        var id = start.GetProperty("InstanceId").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(id));
        Assert.Equal("EntityFrameworkPersistenceProvider", start.GetProperty("Store").GetString());
        Assert.Equal("SingleNodeLockProvider", start.GetProperty("Locks").GetString());
        Assert.Equal("SingleNodeQueueProvider", start.GetProperty("Queue").GetString());
        var graph = start.GetProperty("Graph");
        Assert.Equal("editorial.article", graph.GetProperty("ReleaseId").GetString());
        Assert.Equal(1, graph.GetProperty("ReleaseVersion").GetInt32());
        Assert.Equal("e61850e5d100a1001e137f3c96c0540d52dd134e08f5914eede43d21188c4f68",
            graph.GetProperty("ReleaseDigest").GetString());

        var replay = await probe.RunAsync("prepare", "replay");
        Assert.True(JsonElement.DeepEquals(replay.GetProperty("before"), replay.GetProperty("expected")));
        var missing = await probe.RunAsync("missing");
        Assert.Equal("missing-definition", missing.GetProperty("blocked").GetString());
        Assert.Equal(id, missing.GetProperty("Id").GetString());
        var mismatch = await probe.CheckMismatchedEvidenceAsync();
        Assert.Equal("inconsistent-wait", mismatch.GetProperty("blocked").GetString());

        var resume = await probe.RunAsync("resume");
        Assert.NotEqual(firstPid, probe.ProcessId);
        Assert.Equal(id, resume.GetProperty("id").GetString());
        Assert.Equal(2, resume.GetProperty("registered").GetInt32());
        var first = start.GetProperty("Review");
        Assert.True(JsonElement.DeepEquals(first, resume.GetProperty("cold")));
        var second = resume.GetProperty("review");
        Assert.NotEqual(first.GetProperty("Subscription").GetString(), second.GetProperty("Subscription").GetString());
        CheckRepeat(resume.GetProperty("stale"), first.GetProperty("Visits")[1], "revise");
        CheckRepeat(resume.GetProperty("duplicate"), second.GetProperty("Visits")[3], "accept");

        var verify = await probe.RunAsync("verify");
        Assert.Equal(id, verify.GetProperty("Id").GetString());
        Assert.Equal(start.GetProperty("Before").GetInt64() + 1, verify.GetProperty("instances").GetInt64());
        Assert.Equal(0, verify.GetProperty("remaining").GetInt64());
        var final = verify.GetProperty("final");
        Assert.True(JsonElement.DeepEquals(resume.GetProperty("final"), final));
        Assert.Equal(DateTimeKind.Utc, final.GetProperty("Completed").GetDateTime().Kind);
        Assert.Equal(new[] { "draft", "review", "draft", "review", "published" },
            final.GetProperty("States").EnumerateArray().Select(s => s.GetString()));
        Assert.Distinct(final.GetProperty("Visits").EnumerateArray().Select(v => v.GetString()));
        return id;
    }

    private static void CheckRepeat(JsonElement observation, JsonElement visit, string signal)
    {
        Assert.Equal(visit.GetString(), observation.GetProperty("visit").GetString());
        Assert.Equal(signal, observation.GetProperty("signal").GetString());
        Assert.True(observation.GetProperty("elapsedMs").GetInt64() > 0);
        var records = observation.GetProperty("records").EnumerateArray().ToArray();
        Assert.Equal(2, records.Length);
        var ids = records.Select(r => r.GetProperty("Id").GetString()).ToArray();
        Assert.Distinct(ids);
        Assert.Contains(observation.GetProperty("original").GetString(), ids);
        // A processing flag is a point-in-time observation, never a business receipt.
        Assert.All(records, r => Assert.Equal(DateTimeKind.Utc, r.GetProperty("EventTime").GetDateTime().Kind));
    }

    private sealed class Probe(string slot, string worker, string hash, string root)
    {
        private readonly string _folder = Directory.CreateDirectory(Path.Combine(root, slot)).FullName;

        /// <summary>Gets the database reported by this allocation's first worker.</summary>
        internal string? Database
        {
            get; private set;
        }

        /// <summary>Gets the UTC beginning of the allocation's original worker process.</summary>
        internal DateTime Started
        {
            get; private set;
        }

        /// <summary>Gets the UTC time the original worker stopped its host.</summary>
        internal DateTime Finished
        {
            get; private set;
        }

        /// <summary>Gets the PID observed during the last completed phase.</summary>
        internal int ProcessId
        {
            get; private set;
        }

        /// <summary>Tests the comparison using a detached copy with a different subscription identity.</summary>
        /// <returns>The refusal reported before consumption of the original wait.</returns>
        internal async Task<JsonElement> CheckMismatchedEvidenceAsync()
        {
            var copy = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_folder, "start.json")))!;
            copy["result"]!["Review"]!["Subscription"] = Guid.NewGuid().ToString();
            var folder = Directory.CreateDirectory(Path.Combine(_folder, "mismatch")).FullName;
            await File.WriteAllTextAsync(Path.Combine(folder, "start.json"), copy.ToJsonString());
            return await RunAsync("mismatch", folder: folder);
        }

        /// <summary>Waits for one isolated worker to exit and preserves the redacted phase report.</summary>
        /// <param name="phase">One permitted worker command.</param>
        /// <param name="label">Optional evidence filename for a repeated phase.</param>
        /// <param name="folder">Optional private folder for the negative comparison.</param>
        /// <returns>The verified phase's result from the expected worker binary and database.</returns>
        internal async Task<JsonElement> RunAsync(string phase, string? label = null, string? folder = null)
        {
            folder ??= _folder;
            var report = await RecoveryProcess.RunAsync(worker, phase, slot, folder);
            Assert.Equal(hash, report.GetProperty("workerHash").GetString());
            Assert.Equal(slot, report.GetProperty("slot").GetString());
            Assert.Equal(phase, report.GetProperty("phase").GetString());
            if (phase == "start")
            {
                Started = report.GetProperty("started").GetDateTime();
                Finished = report.GetProperty("finished").GetDateTime();
            }

            ProcessId = report.GetProperty("pid").GetInt32();
            Database ??= report.GetProperty("Database").GetString();
            Assert.Equal(Database, report.GetProperty("Database").GetString());
            await File.WriteAllTextAsync(Path.Combine(folder, (label ?? phase) + ".json"), report.GetRawText());
            return report.GetProperty("result");
        }
    }
}

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Recovery;

/// <summary>Checks lost SQL checkpoint notifications with fresh readers and an independently delayed receiver.</summary>
public sealed class CheckpointEvidenceTests
{
    private sealed class EvidenceFactAttribute : FactAttribute
    {
        /// <summary>Skips only an entirely unrequested live test. Partial configuration must fail.</summary>
        public EvidenceFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("A2_RECOVERY_DIR") is null
                && Environment.GetEnvironmentVariable("A2_SQL_PROFILE") is null)
            {
                Skip = "Opt in to A2 with both settings in Recovery/README.md.";
            }
        }
    }

    /// <summary>Exercises both abrupt exits and verifies the complete original chain on two exclusive stores.</summary>
    /// <returns>Completes after the post-replay checks on both stores.</returns>
    [EvidenceFact]
    public async Task LostReviewAndTerminalNotificationsRecoverOneArticleWithAllVisits()
    {
        var root = Environment.GetEnvironmentVariable("A2_RECOVERY_DIR")!;
        Assert.True(Path.IsPathFullyQualified(root));
        Assert.True(File.Exists(Environment.GetEnvironmentVariable("A2_SQL_PROFILE")));
        var worker = Path.Combine(root, "worker",
            "RequestProcessing.Core.Workflow.IntegrationTests.Recovery.NativeRestartWorker.dll");
        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(worker)));
        var run = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N")));
        var bothWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = 0;
        Task WaitForPeerAsync(CancellationToken token)
        {
            if (Interlocked.Increment(ref waiting) == 2)
            {
                bothWaiting.TrySetResult();
            }
            return bothWaiting.Task.WaitAsync(token);
        }

        async Task<string> CheckAsync(Probe probe)
        {
            try
            {
                return await probe.ProveAsync();
            }
            finally
            {
                // Release a waiting peer if its sibling exited before reaching the barrier.
                bothWaiting.TrySetCanceled();
            }
        }

        var probes = new[] { "a2_01", "a2_02" }.Select(slot =>
            new Probe(worker, hash, slot, Directory.CreateDirectory(Path.Combine(run.FullName, slot)).FullName,
                WaitForPeerAsync)).ToArray();
        await Task.WhenAll(probes.Select(p => p.PrepareAsync()));
        Assert.NotEqual(probes[0].Database, probes[1].Database);
        Assert.NotEqual(probes[0].Reference, probes[1].Reference);
        var ids = await Task.WhenAll(probes.Select(CheckAsync));
        await File.WriteAllTextAsync(Path.Combine(run.FullName, "overlap.json"),
            JsonSerializer.Serialize(probes.Select(p => new { p.Blocked, p.Killed })));
        Assert.Distinct(ids);
        Assert.True(probes[0].Blocked < probes[1].Killed && probes[1].Blocked < probes[0].Killed,
            "The two first-review barriers must overlap on independent stores.");
    }

    /// <summary>Checks gaps, key conflicts and an acknowledgement lost after receipt persistence without SQL.</summary>
    [Fact]
    public void ReceiverKeepsOriginalReceiptsAndNeverSkipsAHole()
    {
        var folder = Directory.CreateTempSubdirectory("a2-replay-").FullName;
        var facts = Enumerable.Range(1, 10).Select(position => JsonSerializer.SerializeToElement(new
        {
            Identity = $"test/{position}",
            Position = position,
            State = "test"
        })).ToArray();
        CheckReplay(folder, facts[..3], facts);
    }

    private static void CheckReplay(string folder, JsonElement[] prefix, JsonElement[] facts)
    {
        var sink = new MilestoneReplay(folder);
        foreach (var fact in prefix)
        {
            Assert.Equal("accepted", sink.Deliver(fact));
        }
        Assert.Equal(3, sink.Cursor);
        Assert.Equal("accepted", sink.Deliver(facts[3]));
        Assert.Equal("accepted", sink.Deliver(facts[5]));
        Assert.Equal("duplicate", sink.Deliver(facts[5]));
        Assert.Equal(4, sink.Cursor);
        Assert.Equal([5], sink.Missing(6));
        sink = MilestoneReplay.Reopen(folder);
        Assert.Equal(4, sink.Cursor);
        Assert.Equal("accepted", sink.Deliver(facts[4]));
        Assert.Equal(6, sink.Cursor);
        var conflict = JsonNode.Parse(facts[5].GetRawText())!;
        conflict["State"] = "contradiction";
        Assert.Equal("conflict", sink.Deliver(JsonSerializer.SerializeToElement(conflict)));
        conflict["Position"] = 7;
        Assert.Equal("conflict", sink.Deliver(JsonSerializer.SerializeToElement(conflict)));
        Assert.Equal(6, sink.Count);
        foreach (var fact in facts[6..^1])
        {
            Assert.Equal("accepted", sink.Deliver(fact));
        }
        Assert.Equal([10], sink.Missing(facts.Length));
        Assert.Equal(9, sink.Cursor);
        Assert.Equal("accepted", sink.Deliver(facts[^1]));
        sink = MilestoneReplay.Reopen(folder);
        Assert.Equal("duplicate", sink.Deliver(facts[^1]));
        foreach (var fact in prefix.Concat(facts))
        {
            Assert.Equal("duplicate", sink.Deliver(fact));
        }
        Assert.Empty(sink.Missing(facts.Length));
        Assert.Equal(10, sink.Count);
        Assert.Equal(10, sink.Cursor);
        var log = File.ReadLines(Path.Combine(folder, "deliveries.jsonl"))
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        Assert.Equal(27, log.Length);
        Assert.Equal(Enumerable.Range(1, log.Length), log.Select(e => e.GetProperty("arrival").GetInt32()));
        Assert.Equal([4, 6, 6, 5], log.Skip(3).Take(4).Select(e => e.GetProperty("position").GetInt32()));
        Assert.Equal(2, log.Count(e => e.GetProperty("classification").GetString() == "conflict"));
    }

    private sealed class Probe(string worker, string hash, string slot, string folder,
        Func<CancellationToken, Task> waitForPeer)
    {
        private long _before;
        private string? _manifest;
        private int _attempt;

        /// <summary>Gets the reference created by the parent before launching any child.</summary>
        internal string Reference { get; } = Guid.NewGuid().ToString("N");

        /// <summary>Gets the allocated database validated by the first connection-free phase.</summary>
        internal string? Database
        {
            get; private set;
        }

        /// <summary>Gets the first review barrier time recorded by the parent.</summary>
        internal DateTime Blocked
        {
            get; private set;
        }

        /// <summary>Gets the parent's observation of the first worker's abrupt exit.</summary>
        internal DateTime Killed
        {
            get; private set;
        }

        /// <summary>Verifies both route refusal and the migration history before launching the article.</summary>
        /// <returns>Completes when the vendor schema is present and checked.</returns>
        internal async Task PrepareAsync()
        {
            Refusal(await RunAsync("conflict"), "binding");
            var setup = await RunAsync("prepare");
            Assert.Equal(10, setup.GetProperty("expected").GetArrayLength());
        }

        private static void Refusal(JsonElement report, string reason) =>
            Assert.Equal(reason, report.GetProperty("refused").GetString());

        private async Task<JsonElement> RunAsync(string phase, string? verify = null, string? manifest = null,
            string? reference = null, bool interrupt = false, JsonElement? expected = null,
            CancellationToken cancellationToken = default)
        {
            var path = Directory.CreateDirectory(Path.Combine(folder, $"{++_attempt:D2}-{phase}")).FullName;
            var request = new
            {
                Reference = reference ?? Reference,
                Database,
                Before = _before,
                Manifest = manifest ?? _manifest,
                ExpectedId = expected?.GetProperty("id").GetString(),
                ExpectedVisit = expected is null ? null : Facts(expected.Value)[^1].GetProperty("Visit").GetString(),
                ExpectedSubscription = expected?.GetProperty("result").GetProperty("Subscription").GetString(),
                phase,
                slot,
                attempt = _attempt,
                utc = DateTime.UtcNow,
                workerHash = hash
            };
            using (var file = new FileStream(Path.Combine(path, "request.json"), FileMode.CreateNew))
            {
                JsonSerializer.Serialize(file, request);
                file.Flush(true);
            }

            async Task<JsonElement> CheckBarrier(CancellationToken token)
            {
                if (phase == "start")
                {
                    Blocked = DateTime.UtcNow;
                    await waitForPeer(token);
                }
                var before = await RunAsync(verify!, cancellationToken: token);
                var barrier = JsonSerializer.Deserialize<JsonElement>(
                    await File.ReadAllTextAsync(Path.Combine(path, "barrier.json"), token));
                AssertSameChain(before, barrier);
                Assert.False(File.Exists(Path.Combine(path, "notification.json")));
                return before;
            }

            var report = await RecoveryProcess.RunAsync(worker, phase, slot, path,
                verify is null ? null : CheckBarrier, interrupt, cancellationToken);
            if (interrupt)
            {
                if (phase == "start")
                {
                    Killed = DateTime.UtcNow;
                }
                Assert.False(File.Exists(Path.Combine(path, "notification.json")));
                Assert.False(File.Exists(Path.Combine(path, "report.json")));
                Assert.Single(Directory.GetFiles(path, "interrupted-*.json"));
                return report;
            }

            Assert.Equal(hash, report.GetProperty("workerHash").GetString());
            Database ??= report.GetProperty("Database").GetString();
            Assert.Equal(Database, report.GetProperty("Database").GetString());
            await File.WriteAllTextAsync(Path.Combine(path, "report.json"), report.GetRawText());
            var result = report.GetProperty("result");
            if (phase == "notify")
            {
                var notification = JsonSerializer.Deserialize<JsonElement>(
                    await File.ReadAllTextAsync(Path.Combine(path, "notification.json")));
                Assert.True(JsonElement.DeepEquals(notification, result.GetProperty("result")));
            }
            return result;
        }

        /// <summary>Advances only via the original native host and checks replay using read-only workers.</summary>
        /// <returns>The verified instance ID, unchanged from the first review to the last read.</returns>
        internal async Task<string> ProveAsync()
        {
            var grants = await RunAsync("permissions");
            Assert.Equal(7, grants.GetProperty("tables").GetArrayLength());
            Assert.Equal(229, grants.GetProperty("historyWrites").GetInt32());
            Assert.Equal(916, grants.GetProperty("crossWrite").GetInt32());
            var baseline = await RunAsync("baseline");
            _before = baseline.GetProperty("instances").GetInt64();
            _manifest = baseline.GetProperty("manifest").GetString()!;
            Assert.Equal("EntityFrameworkPersistenceProvider", baseline.GetProperty("store").GetString());
            Assert.Equal("SingleNodeQueueProvider", baseline.GetProperty("queue").GetString());
            Assert.Equal("SingleNodeLockProvider", baseline.GetProperty("locks").GetString());
            Assert.Equal("e61850e5d100a1001e137f3c96c0540d52dd134e08f5914eede43d21188c4f68",
                baseline.GetProperty("graph").GetProperty("ReleaseDigest").GetString());

            var review = await RunAsync("start", "review", interrupt: true);
            var id = review.GetProperty("id").GetString()!;
            Assert.Equal(1, review.GetProperty("remaining").GetInt64());
            Assert.NotNull(review.GetProperty("result").GetProperty("Subscription").GetString());
            var replay = await RunAsync("prepare");
            Assert.True(JsonElement.DeepEquals(replay.GetProperty("before"), replay.GetProperty("expected")));
            await CheckDiagnosticsAsync(id);
            await RefuseStartAsync(1);
            Refusal(await RunAsync("missing"), "definition");
            Refusal(await RunAsync("review", manifest: new string('0', 64)), "binary");
            Refusal(await RunAsync("review", reference: Guid.NewGuid().ToString("N")), "identity");
            var controls = await RunAsync("controls");
            Assert.True(controls.GetProperty("invalidSamplesRejected").GetBoolean());
            Assert.True(controls.GetProperty("absentAttempts").GetInt32() > 0);
            var coldReview = await RunAsync("review");
            AssertSameChain(review, coldReview);
            AssertSameChain(review, await RunAsync("review"));

            var final = await RunAsync("complete", "terminal", interrupt: true, expected: coldReview);
            Assert.Equal(id, final.GetProperty("id").GetString());
            Assert.Equal(0, final.GetProperty("remaining").GetInt64());
            Assert.Equal(DateTimeKind.Utc, final.GetProperty("result").GetProperty("Completed").GetDateTime().Kind);
            var terminal = await RunAsync("terminal");
            AssertSameChain(final, terminal);
            AssertSameChain(final, await RunAsync("terminal"));
            Assert.True((await RunAsync("terminal-controls")).GetProperty("terminalContradictionsRejected").GetBoolean());
            await RefuseStartAsync(0);
            AssertSameChain(final, await RunAsync("notify", "terminal"));

            var prefix = Facts(coldReview);
            var facts = Facts(terminal);
            Assert.Equal(3, prefix.Length);
            Assert.Equal(10, facts.Length);
            AssertPrefix(prefix, facts);
            Assert.Distinct(facts.Select(f => f.GetProperty("Identity").GetString()));
            var entries = facts.Where(f => f.GetProperty("Kind").GetString() == "entry").ToArray();
            Assert.Distinct(entries.Select(f => f.GetProperty("Visit").GetString()));
            Assert.Equal(new[] { "draft", "review", "draft", "review", "published" },
                entries.Select(f => f.GetProperty("State").GetString()));
            Assert.Equal(new[] { "submit", "revise", "submit", "accept" }, facts
                .Where(f => f.GetProperty("Kind").GetString() == "applied").Select(f => f.GetProperty("Signal").GetString()));
            Assert.Equal("completed", facts[^1].GetProperty("Kind").GetString());
            Assert.Equal(entries[^1].GetProperty("Visit").GetString(), facts[^1].GetProperty("Visit").GetString());
            var oracle = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(
                Directory.GetFiles(folder, "barrier.json", SearchOption.AllDirectories)
                    .Single(p => Path.GetDirectoryName(p)!.EndsWith("-complete", StringComparison.Ordinal))));
            foreach (var live in oracle.GetProperty("reads").EnumerateArray())
            {
                AssertPrefix(live.GetProperty("chain").GetProperty("Facts").EnumerateArray().ToArray(), facts);
            }

            CheckReplay(folder, prefix, facts);
            AssertSameChain(final, await RunAsync("terminal"));
            return id;
        }

        private async Task RefuseStartAsync(int pending)
        {
            var refusal = await RunAsync("start");
            Refusal(refusal, "previous-attempt");
            Assert.Equal(1, refusal.GetProperty("matches").GetInt32());
            Assert.Equal(pending, refusal.GetProperty("pending").GetInt64());
            Assert.Equal(_before + 1, refusal.GetProperty("instances").GetInt64());
        }

        private async Task CheckDiagnosticsAsync(string id)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync("fault"));
            var path = Directory.GetDirectories(folder, "*-fault").Single();
            var trace = Directory.GetFiles(path, "trace-*.jsonl").Single();
            var original = await File.ReadAllTextAsync(trace);
            var failure = JsonSerializer.Deserialize<JsonElement>(File.ReadLines(trace).Last());
            Assert.Equal("identified", failure.GetProperty("verified").GetString());
            Assert.Equal("InvalidOperationException", failure.GetProperty("failure").GetString());
            Assert.Equal(id, failure.GetProperty("instance").GetString());
            Assert.Equal(Reference, failure.GetProperty("reference").GetString());
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync("timeout"));
            Assert.Contains("timeout, PID", error.Message);
            var stalled = Directory.GetDirectories(folder, "*-timeout").Single();
            Assert.Single(Directory.GetFiles(stalled, "timeout-*.json"));
            Assert.Contains(id, await File.ReadAllTextAsync(Directory.GetFiles(stalled, "trace-*.jsonl").Single()));
            var malformed = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync("malformed"));
            Assert.Contains("malformed, PID", malformed.Message);
            Assert.Single(Directory.GetFiles(Directory.GetDirectories(folder, "*-malformed").Single(), "malformed-*.json"));
            Assert.Equal(original, await File.ReadAllTextAsync(trace));
            foreach (var artifact in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
            {
                Assert.DoesNotContain("A2_SECRET_SENTINEL", await File.ReadAllTextAsync(artifact));
            }
        }

        private static JsonElement[] Facts(JsonElement report) =>
            report.GetProperty("result").GetProperty("Facts").EnumerateArray().ToArray();

        private static void AssertSameChain(JsonElement left, JsonElement right)
        {
            Assert.Equal(left.GetProperty("id").GetString(), right.GetProperty("id").GetString());
            Assert.True(JsonElement.DeepEquals(left.GetProperty("result"), right.GetProperty("result")));
        }

        private static void AssertPrefix(JsonElement[] prefix, JsonElement[] facts)
        {
            Assert.True(prefix.Length <= facts.Length);
            for (var i = 0; i < prefix.Length; i++)
            {
                Assert.True(JsonElement.DeepEquals(prefix[i], facts[i]));
            }
        }
    }
}

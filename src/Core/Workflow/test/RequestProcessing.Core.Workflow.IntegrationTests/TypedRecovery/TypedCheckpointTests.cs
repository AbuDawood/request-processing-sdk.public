using System.Text.Json;
using RequestProcessing.Core.Workflow.IntegrationTests.Recovery;
using Xunit;

namespace RequestProcessing.Core.Workflow.IntegrationTests.TypedRecovery;

/// <summary>Qualifies native typed commits across abrupt exits on two explicitly selected private stores.</summary>
public sealed class TypedCheckpointTests
{
    private sealed class TypedSqlFactAttribute : FactAttribute
    {
        /// <summary>Skips only when neither live setting is supplied.</summary>
        public TypedSqlFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("B2_SQL_PROFILE") is null
                && Environment.GetEnvironmentVariable("B2_RECOVERY_DIR") is null)
            {
                Skip = "Opt in with both settings in TypedRecovery/README.md.";
            }
        }
    }

    /// <summary>Rejects both mixed pairs, an unlinked destination, a failed turn and an extra application.</summary>
    [Fact]
    public void ContradictoryObservationsCannotProveRecovery()
    {
        var before = new TypedCheckpointEvidence("run", "assign", false, null, null, false, 0,
            null, null, "original", "empty", "prior");
        var after = new TypedCheckpointEvidence("run", "assign", true, "verify", "assign", false, 1,
            "operation", "assigned", "original", "reviewer", "next");
        Assert.True(before.IsConsistent() && after.IsConsistent());
        Assert.False((before with
        {
            Accepted = 1,
            Result = after.Result,
            Operation = after.Operation
        }).IsConsistent());
        Assert.False((after with
        {
            Accepted = 0,
            Operation = null,
            Result = null
        }).IsConsistent());
        Assert.False((after with
        {
            Predecessor = "unrelated"
        }).IsConsistent());
        Assert.False((after with
        {
            Completed = false
        }).IsConsistent());
        Assert.False((after with
        {
            Accepted = 2
        }).IsConsistent());
    }

    /// <summary>Interrupts the same assignment before and after commit and verifies cold continuation.</summary>
    /// <returns>Completes after both isolated executions and populated migration replays pass.</returns>
    [TypedSqlFact]
    public async Task TypedAssignmentAndPointerRecoverTogether()
    {
        var root = Environment.GetEnvironmentVariable("B2_RECOVERY_DIR")!;
        Assert.True(Path.IsPathFullyQualified(root));
        Assert.True(File.Exists(Environment.GetEnvironmentVariable("B2_SQL_PROFILE")));
        var worker = Path.Combine(root, "worker", "RequestProcessing.Core.Workflow.IntegrationTests.TypedRecovery.TypedRestartWorker.dll");
        Assert.True(File.Exists(worker));
        var run = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
        var slots = new[] { "b2_01", "b2_02" }.Select(slot => new Probe(worker, run, slot)).ToArray();
        await Task.WhenAll(slots.Select(p => p.BindAsync()));
        Assert.NotEqual(slots[0].Allocation, slots[1].Allocation);
        Assert.NotEqual(slots[0].Reference, slots[1].Reference);
        await Task.WhenAll(slots.Select(p => p.InstallAsync()));
        await Task.WhenAll(slots.Select(p => p.BaselineAsync()));
        using var stop = new CancellationTokenSource();
        var bothHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = 0;
        async Task OverlapAsync()
        {
            if (Interlocked.Increment(ref waiting) == slots.Length)
            {
                await File.WriteAllTextAsync(Path.Combine(run, "overlap.json"),
                    JsonSerializer.Serialize(new
                    {
                        at = DateTime.UtcNow,
                        references = slots.Select(p => p.Reference)
                    }));
                bothHeld.TrySetResult();
            }
            await bothHeld.Task.WaitAsync(TimeSpan.FromSeconds(20), stop.Token);
        }
        async Task RunAsync(Probe probe)
        {
            try
            {
                await probe.ProveAsync(OverlapAsync, stop.Token);
            }
            catch
            {
                await stop.CancelAsync();
                throw;
            }
        }
        await Task.WhenAll(slots.Select(RunAsync));
    }

    private sealed class Probe(string worker, string run, string slot)
    {
        private string? _binaries;
        private long _count;
        private int _attempt;
        private JsonElement _installation;

        /// <summary>Identifies the verified store without exposing connection settings.</summary>
        internal string? Allocation
        {
            get; private set;
        }

        /// <summary>Identifies the sole permitted start across all attempts and cold processes.</summary>
        internal string Reference { get; } = Guid.NewGuid().ToString("N");

        private string Request(string phase)
        {
            var name = $"{Interlocked.Increment(ref _attempt):D2}-{phase}";
            var folder = Directory.CreateDirectory(Path.Combine(run, slot, name)).FullName;
            using var stream = new FileStream(Path.Combine(folder, "request.json"), FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(stream, new
            {
                Reference,
                Allocation,
                Binaries = _binaries
            });
            stream.Flush(true);
            return folder;
        }

        private async Task<JsonElement> RunAsync(string phase, CancellationToken token = default)
        {
            var folder = Request(phase);
            var report = await RecoveryProcess.RunAsync(worker, phase, slot, folder, cancellationToken: token);
            Allocation ??= report.GetProperty("allocation").GetString();
            _binaries ??= report.GetProperty("binaries").GetString();
            Assert.Equal(Allocation, report.GetProperty("allocation").GetString());
            Assert.Equal(_binaries, report.GetProperty("binaries").GetString());
            return report.GetProperty("result");
        }

        /// <summary>Checks swapped connection settings before either allocation can be opened.</summary>
        /// <returns>Completes once the allocation and worker manifest are pinned.</returns>
        internal async Task BindAsync() =>
            Assert.Equal("refused", (await RunAsync("binding")).GetProperty("swapped").GetString());

        /// <summary>Applies the unchanged vendor set before any cross-store probes.</summary>
        /// <returns>Completes after checking the installation inventory.</returns>
        internal async Task InstallAsync()
        {
            _installation = await RunAsync("install");
            Assert.Equal(10, _installation.GetProperty("expected").GetArrayLength());
        }

        /// <summary>Verifies effective grants and captures the initial instance count.</summary>
        /// <returns>Completes when the original store can safely receive a new run.</returns>
        internal async Task BaselineAsync()
        {
            await RunAsync("permissions");
            var baseline = await RunAsync("baseline");
            _count = baseline.GetProperty("instances").GetInt64() + 1;
        }

        private async Task<TypedCheckpointEvidence> ReadAsync(CancellationToken token)
        {
            using var observation = CancellationTokenSource.CreateLinkedTokenSource(token);
            observation.CancelAfter(TimeSpan.FromSeconds(20));
            var report = await RunAsync("read", observation.Token);
            Assert.True(report.GetProperty("startRefused").GetBoolean());
            return TypedCheckpointEvidence.Read(report, _count);
        }

        private static JsonElement Evidence(string folder, string marker) =>
            JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(folder, marker + "-evidence.json")));

        private static void CheckExit(string folder, JsonElement barrier)
        {
            var interrupted = Directory.GetFiles(folder, "interrupted-*.json").Single();
            var exit = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(interrupted));
            Assert.Equal(barrier.GetProperty("pid").GetInt32(), exit.GetProperty("pid").GetInt32());
            Assert.False(File.Exists(Path.Combine(folder, "report.json")));
            Assert.False(File.Exists(Path.Combine(folder, "release")));
        }

        private async Task<(TypedCheckpointEvidence Prior, JsonElement Barrier)> InterruptBeforeAsync(
            Func<Task> overlap, CancellationToken token)
        {
            var folder = Request("before");
            using var abort = CancellationTokenSource.CreateLinkedTokenSource(token);
            TypedCheckpointEvidence? prior = null;
            var writer = RecoveryProcess.RunAsync(worker, "before", slot, folder, _ =>
            {
                var barrier = Evidence(folder, "ready");
                prior!.CheckBarrier(barrier, "before");
                return Task.FromResult(barrier);
            }, interrupt: true, cancellationToken: abort.Token);
            try
            {
                using var initial = CancellationTokenSource.CreateLinkedTokenSource(token);
                initial.CancelAfter(TimeSpan.FromSeconds(20));
                while (!File.Exists(Path.Combine(folder, "initial")))
                {
                    if (writer.IsCompleted)
                    {
                        await writer;
                        throw new InvalidDataException("No initial hold.");
                    }
                    await Task.Delay(25, initial.Token);
                }
                await overlap();
                var identity = Evidence(folder, "initial");
                prior = await ReadAsync(token);
                Assert.False(prior.Completed);
                Assert.Equal(identity.GetProperty("Id").GetString(), prior.Id);
                Assert.Equal(identity.GetProperty("visit").GetString(), prior.Visit);
                var invalid = await RunAsync("offer", token);
                Assert.Equal(10, invalid.GetProperty("refusals").GetArrayLength());
                Assert.Equal(0, invalid.GetProperty("applications").GetInt32());
                Assert.Equal(prior, await ReadAsync(token));
                await File.WriteAllTextAsync(Path.Combine(folder, "proceed"), "", token);
                var observed = await writer;
                CheckExit(folder, observed);
                return (prior, observed);
            }
            finally
            {
                await abort.CancelAsync();
                await ((Task)writer).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        /// <summary>Verifies rollback, a lost acknowledgement, two repeat offers and terminal replay.</summary>
        /// <param name="overlap">Waits until both writers are at their first eligible visit.</param>
        /// <param name="token">Cancels supervision if the other store fails.</param>
        /// <returns>Completes when a final cold read agrees with the sole original completion.</returns>
        internal async Task ProveAsync(Func<Task> overlap, CancellationToken token)
        {
            var (prior, before) = await InterruptBeforeAsync(overlap, token);
            Assert.Equal(prior, await ReadAsync(token));
            Assert.Equal(prior, await ReadAsync(token));

            var folder = Request("after");
            TypedCheckpointEvidence? committed = null;
            var after = await RecoveryProcess.RunAsync(worker, "after", slot, folder, async ct =>
            {
                var barrier = Evidence(folder, "ready");
                prior.CheckBarrier(barrier, "after");
                Assert.NotEqual(before.GetProperty("transaction").GetGuid(), barrier.GetProperty("transaction").GetGuid());
                Assert.Equal(before.GetProperty("digest").GetString(), barrier.GetProperty("digest").GetString());
                committed = await ReadAsync(ct);
                committed.CheckTransition(prior, barrier);
                return barrier;
            }, interrupt: true, cancellationToken: token);
            CheckExit(folder, after);
            Assert.NotNull(committed);
            Assert.Equal(committed, await ReadAsync(token));
            Assert.Equal(committed, await ReadAsync(token));
            var repeat = await RunAsync("offer", token);
            Assert.Equal(committed.Result, repeat.GetProperty("duplicate").GetString());
            Assert.Equal("conflict", repeat.GetProperty("conflict").GetString());
            Assert.Equal(0, repeat.GetProperty("applications").GetInt32());
            Assert.Equal(committed, await ReadAsync(token));

            var terminal = committed with
            {
                Terminal = true
            };
            Assert.Equal(terminal, TypedCheckpointEvidence.Read(await RunAsync("finish", token), _count));
            Assert.Equal(terminal, await ReadAsync(token));
            var replay = await RunAsync("install", token);
            Assert.Equal(_installation.GetProperty("expected").GetRawText(), replay.GetProperty("before").GetRawText());
            Assert.Equal(_installation.GetProperty("objects").GetRawText(), replay.GetProperty("objects").GetRawText());
            Assert.Equal(terminal, await ReadAsync(token));
        }
    }
}

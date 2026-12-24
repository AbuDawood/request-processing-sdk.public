using System.Text.Json.Nodes;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.UnitTests.Ingress;
using RequestProcessing.Core.Workflow.UnitTests.Releases;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Ingress.IngressFixtures;

namespace RequestProcessing.Core.Workflow.UnitTests.Signals;

/// <summary>Verifies ordered wake and checkpoint handoff against actual checked article metadata.</summary>
public sealed class SignalDeliveryTests
{
    private sealed class SingleRelease : IReleaseStore
    {
        private ReleaseArtifact? _article;

        /// <summary>Retains one article for the current test.</summary>
        /// <param name="candidate">Compiled article under test.</param>
        /// <param name="cancellationToken">Publication cancellation.</param>
        /// <returns>The original artifact.</returns>
        public Task<ReleaseArtifact> ClaimAsync(ReleaseArtifact candidate, CancellationToken cancellationToken) =>
            Task.FromResult(_article ??= candidate);

        /// <summary>Finds the article by its original publication identity.</summary>
        /// <param name="scope">Test isolation boundary.</param>
        /// <param name="key">Requested release.</param>
        /// <param name="cancellationToken">Lookup cancellation.</param>
        /// <returns>The retained artifact only for an exact match.</returns>
        public Task<ReleaseArtifact?> FindAsync(ReleaseScope scope, ReleaseKey key, CancellationToken cancellationToken) =>
            Task.FromResult(_article is { } row && row.Scope == scope && row.Key == key ? row : null);
    }

    private static async Task<(SignalProbe Probe, DurableSignalDelivery Delivery)> Open(
        Action<SignalObservation>? sink = null, string? source = null)
    {
        var host = await IngressFixtures.Create();
        var receipt = await host.Submit();
        var admission = (await host.Client.FindAsync(receipt.RunId))!;
        var activation = admission.Selection;
        var pin = activation.Metadata.Deployment;
        IReleaseReader reader = host;
        if (source != null)
        {
            var catalog = new DurableReleaseCatalog(new SingleRelease(), new(), TimeProvider.System);
            var release = await catalog.PublishAsync(admission.Identity.Scope, source, "json", "author", "cancel");
            pin = pin with
            {
                ReleaseDigest = release.Plan.Digest
            };
            var manifest = activation.Metadata.Manifest;
            var route = new DurableReleaseRoute(manifest.Route, catalog, host, TimeProvider.System);
            activation = await route.ActivateConfiguredAsync(Guid.NewGuid(), new(null, 0), pin, manifest, "operator", "deploy");
            reader = catalog;
        }
        var worker = new StartWorker(admission.Identity.Scope, admission.Binding.Placement, pin, activation.Metadata.Digest,
            TimeSpan.FromSeconds(30));
        var request = new SignalRequest(receipt.RunId, new string('a', 32), pin, 1, new string('b', 64),
            "draft", "submit", "private-operation", "private-correlation", "private-cause", Guid.NewGuid(), new string('c', 64));
        var probe = new SignalProbe
        {
            Reservation = new(Guid.NewGuid(), 1, DateTimeOffset.UnixEpoch, request, activation),
            Due = [receipt.RunId]
        };
        return (probe, new(worker, probe, reader, probe, sink));
    }

    /// <summary>Recovers a checkpoint after response loss without emitting a second wake.</summary>
    /// <returns>Completion after verifying the original selected input across two delivery contexts.</returns>
    [Fact]
    public async Task ColdRepairObservesTheWinnerWithoutPublishingAgain()
    {
        var logs = new List<SignalObservation>();
        var (probe, delivery) = await Open(item =>
        {
            logs.Add(item);
            throw new InvalidOperationException("log failure");
        });
        var original = probe.Reservation;
        probe.Fault = "wake";
        await Deny(() => delivery.RepairAsync(1), "wake");
        Assert.Equal(["reserve", "observe", "renew", "wake", "release"], probe.Calls);
        Assert.NotNull(probe.Checkpoint);
        probe.Fault = null;
        probe.Reservation = original with
        {
            Generation = 2,
            ClaimId = Guid.NewGuid(),
            Request = original.Request with
            {
                DeliveryId = Guid.NewGuid()
            }
        };
        Assert.Equal(1, await delivery.RepairAsync(1));
        Assert.Equal(["reserve", "observe", "settle"], probe.Calls.Skip(5));
        Assert.Equal(2, logs.Select(log => log.DeliveryId).Distinct().Count());
        Assert.All(logs, item =>
        {
            Assert.Equal(original.Request.RunId, item.RunId);
            Assert.Equal(original.Request.Ordinal, item.Ordinal);
            Assert.DoesNotContain("private-", item.ToString());
        });
    }

    /// <summary>Checks Visit, canonical fact identity and the pinned successor before accepting provider evidence.</summary>
    /// <returns>Completion after rejecting each conflicting certificate without a wake or settlement.</returns>
    [Fact]
    public async Task ACheckpointMustProveTheReservedEdge()
    {
        var (probe, delivery) = await Open();
        var proof = probe.Proof();
        foreach (var bad in new[]
        {
            proof with { Reference = new string('e', 32) }, proof with { Ordinal = 2 },
            proof with { VisitId = new string('e', 64) }, proof with { InputDigest = new string('e', 64) },
            proof with { Signal = "accept" }, proof with { NextVisitId = proof.VisitId },
            proof with { NextState = "published" }, proof with { Completed = true },
            proof with { EvidenceDigest = "unverified" }
        })
        {
            probe.Checkpoint = bad;
            await Deny(() => delivery.RepairAsync(1), "invalid-checkpoint");
        }
        Assert.DoesNotContain("wake", probe.Calls);
        Assert.DoesNotContain("settle", probe.Calls);
    }

    /// <summary>Refuses invalid ownership or activation and observes the exact terminal transition on recovery.</summary>
    /// <returns>Completion after one verified terminal handoff.</returns>
    [Fact]
    public async Task OnlyLiveEligibleWorkCanReachTheProvider()
    {
        var (probe, delivery) = await Open();
        var lease = probe.Reservation;
        var run = lease.Request.RunId;
        probe.Reservation = lease with
        {
            ExpiresUtc = default
        };
        await Deny(() => delivery.DeliverAsync(run), "corrupt-signal");
        probe.Reservation = lease with
        {
            Request = lease.Request with
            {
                Signal = "accept"
            }
        };
        await Deny(() => delivery.DeliverAsync(run), "corrupt-signal");
        probe.Reservation = lease with
        {
            Request = lease.Request with
            {
                Deployment = lease.Request.Deployment with
                {
                    ProviderVersion = 2
                }
            }
        };
        await Deny(() => delivery.DeliverAsync(run), "deployment-mismatch");
        Assert.DoesNotContain("observe", probe.Calls);
        probe.Reservation = lease with
        {
            Request = lease.Request with
            {
                State = "review",
                Signal = "accept"
            }
        };
        probe.Checkpoint = probe.Proof() with
        {
            NextState = "published",
            Completed = true
        };
        Assert.Equal("applied", (await delivery.DeliverAsync(run))!.Disposition);
        Assert.DoesNotContain("wake", probe.Calls);
    }

    /// <summary>Checks the exact review cancellation edge before interacting with the provider.</summary>
    /// <param name="state">Source of the reserved outcome.</param>
    /// <param name="destination">Declared destination, or null for the original article without cancellation.</param>
    /// <param name="terminal">Whether the declared cancellation state ends the workflow.</param>
    /// <param name="allowed">Whether this graph permits a cancellation at the selected visit.</param>
    /// <returns>Completion after verifying either a refusal or one matching terminal checkpoint.</returns>
    [Theory]
    [InlineData("review", null, false, false)]
    [InlineData("draft", "cancelled", true, false)]
    [InlineData("review", "published", true, false)]
    [InlineData("review", "cancelled", false, false)]
    [InlineData("review", "cancelled", true, true)]
    public async Task CancelRequiresThePinnedTerminalReviewEdge(string state, string? destination, bool terminal, bool allowed)
    {
        var source = JsonNode.Parse(ArticleSources.Article(1, 1))!;
        var states = source["machine"]!["states"]!;
        if (destination != null)
        {
            states[state]!["when"]!["cancel"] = destination;
        }
        if (destination == "cancelled")
        {
            states["cancelled"] = JsonNode.Parse(terminal ? """{"end":true}""" : """{"when":{"submit":"review"}}""");
        }
        var (probe, delivery) = await Open(source: source.ToJsonString());
        var request = probe.Reservation.Request with
        {
            State = state,
            Signal = "cancel"
        };
        probe.Reservation = probe.Reservation with
        {
            Request = request
        };
        if (!allowed)
        {
            await Deny(() => delivery.DeliverAsync(request.RunId), "corrupt-signal");
            Assert.Equal(["reserve", "release"], probe.Calls);
            return;
        }

        probe.Checkpoint = probe.Proof() with
        {
            NextState = "cancelled",
            Completed = true
        };
        Assert.Equal("applied", (await delivery.DeliverAsync(request.RunId))!.Disposition);
        Assert.Equal(["reserve", "observe", "settle"], probe.Calls);
    }

    /// <summary>Distinguishes an ambiguous observation, an expired claim, and a wake without checkpoint evidence.</summary>
    /// <param name="fault">Boundary at which delivery must stop.</param>
    /// <param name="code">Expected safe failure code.</param>
    /// <returns>Completion after ensuring ownership is released without a false application.</returns>
    [Theory]
    [InlineData("observe", "observe")]
    [InlineData("renew", "renew")]
    [InlineData("no-evidence", "signal-unconfirmed")]
    public async Task UncertainDeliveryRemainsUnsettled(string fault, string code)
    {
        var (probe, delivery) = await Open();
        probe.Fault = fault;
        await Deny(() => delivery.RepairAsync(1), code);
        Assert.Equal(fault == "no-evidence", probe.Calls.Contains("wake"));
        Assert.Equal("release", probe.Calls.Last());
        Assert.DoesNotContain("settle", probe.Calls);
    }

    /// <summary>A bad first run cannot starve a healthy neighbor in the same repair batch.</summary>
    /// <returns>Completion after observing both the failure and a verified settlement.</returns>
    [Fact]
    public async Task CorruptHeadDoesNotPreventNeighborSettlement()
    {
        var (probe, delivery) = await Open();
        probe.BrokenRun = Guid.NewGuid();
        probe.Due = [probe.BrokenRun, probe.Reservation.Request.RunId];
        await Deny(() => delivery.RepairAsync(2), "corrupt-signal");
        Assert.Contains("settle", probe.Calls);
    }

    /// <summary>Preserves the bad ordinal and exposes a redacted diagnostic while rotating a one-item pass.</summary>
    /// <returns>Completion when the second pass settles only the healthy peer.</returns>
    [Fact]
    public async Task ARepairLimitOfOneCannotStarveTheNextRun()
    {
        var log = new List<SignalObservation>();
        var (probe, delivery) = await Open(log.Add);
        probe.BrokenRun = Guid.NewGuid();
        probe.Due = [probe.BrokenRun, probe.Reservation.Request.RunId];
        await Deny(() => delivery.RepairAsync(1), "corrupt-signal");
        Assert.Equal((probe.BrokenRun, 1L, "corrupt-signal"), (log.Single().RunId, log.Single().Ordinal, log.Single().Code));
        Assert.Equal(1, await delivery.RepairAsync(1));
        Assert.Single(probe.Calls, step => step == "settle");
    }

    /// <summary>Stops the batch on a shared failure and does not defer a healthy head.</summary>
    /// <param name="failure">Non-local failure from the directory.</param>
    /// <returns>Completion after proving no second attempt or masked cancellation.</returns>
    [Theory]
    [InlineData("storage-unavailable")]
    [InlineData("deployment-mismatch")]
    public async Task SystemicFailuresAreNotIsolated(string failure)
    {
        var (probe, delivery) = await Open();
        probe.BrokenRun = Guid.NewGuid();
        probe.Fault = failure;
        probe.Due = [probe.BrokenRun, probe.Reservation.Request.RunId];
        await Deny(() => delivery.RepairAsync(2), failure);
        Assert.Equal(["reserve"], probe.Calls);
        Assert.Equal(probe.BrokenRun, probe.Due[0]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delivery.RepairAsync(2, new CancellationToken(true)));
        Assert.Single(probe.Calls);
    }

    /// <summary>Refuses invalid or repeated candidates and leaves ownership contention to another worker.</summary>
    /// <returns>Completion after exercising bounded discovery.</returns>
    [Fact]
    public async Task RepairIsBoundedAndCannotAcquireTheSameRunTwice()
    {
        var (probe, delivery) = await Open();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => delivery.RepairAsync(101));
        var run = probe.Reservation.Request.RunId;
        probe.Due = [run, run];
        await Deny(() => delivery.RepairAsync(2), "corrupt-signal");
        Assert.Empty(probe.Calls);
        probe.Due = [run];
        probe.Fault = "claim-busy";
        Assert.Equal(0, await delivery.RepairAsync(1));
        Assert.Equal(["reserve"], probe.Calls);
    }
}

/// <summary>Records the neutral protocol at the storage and provider boundaries independently of infrastructure.</summary>
internal sealed class SignalProbe : ISignalStore, ISignalProvider
{
    /// <summary>Records each authenticated message passed to the directory.</summary>
    internal List<SignalInput> Inputs { get; } = [];

    /// <summary>Captures provider and reservation operations in order.</summary>
    internal List<string> Calls { get; } = [];

    /// <summary>Controls a pending boundary fault or lost provider response.</summary>
    internal string? Fault
    {
        get; set;
    }

    /// <summary>Supplies the current detached ownership and original selection.</summary>
    internal SignalReservation Reservation { get; set; } = null!;

    /// <summary>Identifies a failed head before any reserve has committed.</summary>
    internal Guid BrokenRun
    {
        get; set;
    }

    /// <summary>Supplies bounded discovery candidates.</summary>
    internal IReadOnlyList<Guid> Due { get; set; } = [];

    /// <summary>Preserves independent provider progress through a lost acknowledgement.</summary>
    internal SignalCheckpoint? Checkpoint
    {
        get; set;
    }

    /// <summary>Creates the positive control for a draft submission.</summary>
    /// <returns>Evidence matching the exact selection.</returns>
    internal SignalCheckpoint Proof()
    {
        var r = Reservation.Request;
        return new(r.Reference, r.Ordinal, r.VisitId, r.Signal, new string('d', 64), "review", false, new string('e', 64), r.InputDigest);
    }

    private void Hit(string step)
    {
        Calls.Add(step);
        if (step == Fault)
        {
            throw new ReleaseFailure(step);
        }
    }

    /// <summary>Records the checked envelope and compares its semantic fingerprint with the first one.</summary>
    /// <param name="input">Verified delivery.</param>
    /// <param name="token">Pending cancellation.</param>
    /// <returns>A stable synthetic receipt.</returns>
    Task<SignalReceipt> ISignalStore.ReceiveAsync(SignalInput input, CancellationToken token)
    {
        Inputs.Add(input);
        if (Fault != null || input.Digest() != Inputs[0].Digest())
        {
            throw new ReleaseFailure(Fault ?? "signal-conflict");
        }
        return Task.FromResult(new SignalReceipt(input.Wait.Target.Run, 1, DateTimeOffset.UnixEpoch,
            input.Wait.IsInitial ? "parked" : "received"));
    }

    /// <summary>Returns the supplied candidates for bounded recovery.</summary>
    /// <param name="worker">Trusted worker.</param>
    /// <param name="limit">Requested batch bound.</param>
    /// <param name="token">Pending cancellation.</param>
    /// <returns>Test candidates.</returns>
    Task<IReadOnlyList<SignalCandidate>> ISignalStore.DueAsync(StartWorker worker, int limit, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<SignalCandidate>>(Due.Take(limit)
            .Select(run => new SignalCandidate(run, 1, 0, DateTimeOffset.UnixEpoch)).ToArray());

    /// <summary>Moves a failed pre-reservation head behind its healthy neighbors.</summary>
    /// <param name="worker">Bound worker.</param>
    /// <param name="candidate">Snapshot observed before reserve.</param>
    /// <param name="token">Pending cancellation.</param>
    /// <returns>Completion of the guarded rotation.</returns>
    Task ISignalStore.DeferAsync(StartWorker worker, SignalCandidate candidate, CancellationToken token)
    {
        if (candidate.RunId == BrokenRun)
        {
            Due = [.. Due.Where(run => run != BrokenRun), BrokenRun];
        }
        return Task.CompletedTask;
    }

    /// <summary>Returns one controlled selection or simulates contention.</summary>
    /// <param name="worker">Trusted worker.</param>
    /// <param name="runId">Public run under inspection.</param>
    /// <param name="token">Pending cancellation.</param>
    /// <returns>The detached selection.</returns>
    Task<SignalReservation?> ISignalStore.ReserveAsync(StartWorker worker, Guid runId, CancellationToken token)
    {
        Hit("reserve");
        if (runId == BrokenRun)
        {
            throw new ReleaseFailure(Fault ?? "corrupt-signal");
        }
        if (Fault == "claim-busy")
        {
            throw new ReleaseFailure(Fault);
        }
        return Task.FromResult<SignalReservation?>(Reservation);
    }

    /// <summary>Models a guarded database lease extension.</summary>
    /// <param name="worker">Trusted worker.</param>
    /// <param name="reservation">Current claim.</param>
    /// <param name="token">Pending cancellation.</param>
    /// <returns>Updated expiry with the original ownership.</returns>
    Task<SignalReservation> ISignalStore.RenewAsync(StartWorker worker, SignalReservation reservation, CancellationToken token)
    {
        Hit("renew");
        return Task.FromResult(reservation with
        {
            ExpiresUtc = reservation.ExpiresUtc.AddSeconds(1)
        });
    }

    /// <summary>Records a verified disposition.</summary>
    /// <param name="worker">Trusted worker.</param>
    /// <param name="reservation">Live claim.</param>
    /// <param name="checkpoint">Provider evidence.</param>
    /// <param name="token">Pending cancellation.</param>
    /// <returns>Verified application of the selected ordinal.</returns>
    Task<SignalReceipt> ISignalStore.SettleAsync(StartWorker worker, SignalReservation reservation, SignalCheckpoint checkpoint,
        CancellationToken token)
    {
        Hit("settle");
        return Task.FromResult(new SignalReceipt(reservation.Request.RunId, reservation.Request.Ordinal,
            DateTimeOffset.UnixEpoch, "applied"));
    }

    /// <summary>Records relinquishment of a live delivery claim.</summary>
    /// <param name="worker">Trusted worker.</param>
    /// <param name="reservation">Original reservation.</param>
    /// <param name="token">Pending cancellation.</param>
    /// <returns>Completion after release.</returns>
    Task ISignalStore.ReleaseAsync(StartWorker worker, SignalReservation reservation, CancellationToken token)
    {
        Hit("release");
        return Task.CompletedTask;
    }

    /// <summary>Reads committed evidence independently of wake success.</summary>
    /// <param name="request">Selected fact.</param>
    /// <param name="token">Pending cancellation.</param>
    /// <returns>The supplied checkpoint or a live wait.</returns>
    async Task<SignalCheckpoint?> ISignalProvider.ObserveAsync(SignalRequest request, CancellationToken token)
    {
        await Task.Yield();
        Hit("observe");
        return Checkpoint;
    }

    /// <summary>Models either a lost wake or a committed action with a lost acknowledgement.</summary>
    /// <param name="request">Reserved input.</param>
    /// <param name="token">Pending cancellation.</param>
    /// <returns>Completion of the simulated wake.</returns>
    Task ISignalProvider.WakeAsync(SignalRequest request, CancellationToken token)
    {
        if (Fault != "no-evidence")
        {
            Checkpoint = Proof();
        }
        Hit("wake");
        return Task.CompletedTask;
    }
}

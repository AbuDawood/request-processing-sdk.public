using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.UnitTests.Admissions;
using RequestProcessing.Core.Workflow.UnitTests.Ingress;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Dispatch;

/// <summary>Exercises the single authorization and checkpoint boundary using actual admission and activation metadata.</summary>
public sealed class StartDispatchTests
{
    private static async Task<Probe> Create(bool west = false)
    {
        var host = await IngressFixtures.Create(west);
        host.Identity = host.Identity with
        {
            Cause = "upstream",
            CauseScope = host.Identity.Scope
        };
        var receipt = await host.Submit("accepted");
        Assert.Equal(receipt, await host.Submit("redelivery"));
        var row = Assert.IsType<AdmissionRecord>(await host.Client.FindAsync(receipt.RunId));
        var origin = host.Winners[receipt.RunId];
        var context = new StartContext(origin.Correlation, origin.Occurrence, origin.Cause, origin.Submitter.Tenant, null);
        host.Closed = true;
        return new Probe(host, new(row, context, Guid.NewGuid(), 1, DateTimeOffset.UtcNow.AddMinutes(1)));
    }

    /// <summary>Distinguishes a lost send authorization from a lost start or confirmation acknowledgement.</summary>
    /// <param name="fault">Commit boundary at which the response disappears.</param>
    /// <param name="sends">Expected total submissions after a fresh dispatch.</param>
    /// <param name="reads">Expected observations, excluding an already confirmed read.</param>
    /// <returns>Completion after checking the recovered facts and exact call counts.</returns>
    [Theory]
    [InlineData("authorize", 0, 1)]
    [InlineData("start", 1, 1)]
    [InlineData("confirm", 1, 1)]
    public async Task RecoveryNeverReauthorizes(string fault, int sends, int reads)
    {
        var probe = await Create();
        probe.Fault = fault;
        await IngressFixtures.Deny(() => probe.Run(), "commit-uncertain");
        Assert.Contains("release", probe.Calls);
        var reference = probe.Claim.Reference;
        Assert.NotNull(reference);
        probe.Fault = null;
        if (fault == "authorize")
        {
            await IngressFixtures.Deny(() => probe.Run(), "start-unconfirmed");
            Assert.Null(probe.Claim.Confirmation);
        }
        else
        {
            var result = await probe.Run();
            Assert.Equal(reference, result.Reference);
            Assert.Equal(probe.Checkpoint, result);
            Assert.Equal(result, await probe.Run());
        }
        Assert.Single(probe.Calls, x => x == "authorize");
        Assert.Equal(sends, probe.Calls.Count(x => x == "start"));
        Assert.Equal(reads, probe.Calls.Count(x => x == "observe"));
        Assert.Equal(reference, probe.Claim.ProviderReference());
    }

    /// <summary>Requires exact historical input, placement, activation and context before any provider preparation.</summary>
    /// <returns>Completion after rejecting mismatched detached claims and worker pins.</returns>
    [Fact]
    public async Task MismatchedHistoryStopsBeforePreparation()
    {
        var probe = await Create();
        var claim = probe.Claim;
        var worker = probe.Worker;
        foreach (var invalid in new[]
        {
            worker with { Placement = new("group", 3) },
            worker with { Deployment = worker.Deployment with { ProviderVersion = 2 } },
            worker with { ConfigurationDigest = new string('0', 64) }
        })
        {
            probe.Worker = invalid;
            await IngressFixtures.Deny(() => probe.Run(), "deployment-mismatch");
        }
        probe.Worker = worker;
        probe.Claim = claim with
        {
            Context = claim.Context with
            {
                Cause = "bad value"
            }
        };
        await IngressFixtures.Deny(() => probe.Run(), "corrupt-start");
        probe.Claim = claim with
        {
            Reference = new string('0', 32)
        };
        await IngressFixtures.Deny(() => probe.Run(), "corrupt-start");
        probe.Claim = claim;
        var wrongReader = WorkflowCaseTests.Input(WorkflowDataRole.Signal).Contract;
        await Assert.ThrowsAsync<WorkflowDataException>(() => probe.Run(reader: wrongReader));
        Assert.Empty(probe.Requests);
        Assert.DoesNotContain("authorize", probe.Calls);
    }

    /// <summary>Rejects malformed leases and requires the durable receipt to have no remaining owner or expiry.</summary>
    /// <returns>Completion after exercising both live and confirmed shapes without consulting the worker clock.</returns>
    [Fact]
    public async Task OnlyTheStoreDecidesWhenAWellFormedLeaseHasExpired()
    {
        var probe = await Create();
        var lease = probe.Claim;
        probe.Claim = lease with
        {
            ExpiresUtc = default
        };
        await IngressFixtures.Deny(() => probe.Run(), "corrupt-start");
        probe.Claim = lease with
        {
            ExpiresUtc = lease.ExpiresUtc.ToOffset(TimeSpan.FromHours(1))
        };
        await IngressFixtures.Deny(() => probe.Run(), "corrupt-start");
        Assert.Empty(probe.Requests);

        probe.Claim = lease with
        {
            ExpiresUtc = DateTimeOffset.UnixEpoch
        };
        var result = await probe.Run();
        var closed = probe.Claim;
        Assert.Equal(result, await probe.Run());
        probe.Claim = closed with
        {
            ExpiresUtc = lease.ExpiresUtc
        };
        await IngressFixtures.Deny(() => probe.Run(), "corrupt-start");
        probe.Claim = closed with
        {
            ClaimId = lease.ClaimId
        };
        await IngressFixtures.Deny(() => probe.Run(), "corrupt-start");
        Assert.Single(probe.Requests);
    }

    /// <summary>Prevents a synchronous diagnostic callback from intervening between authorization and submission.</summary>
    /// <returns>Completion after checking the actual callback order outside the protected observer.</returns>
    [Fact]
    public async Task NoObserverRunsInsideTheAuthorizedHandoff()
    {
        var probe = await Create();
        await probe.Run(item => probe.Calls.Add("log." + item.Stage));
        var authorization = probe.Calls.IndexOf("authorize");
        Assert.True(authorization >= 0);
        Assert.Equal("start", probe.Calls[authorization + 1]);
        Assert.Contains("log.send", probe.Calls);
    }

    /// <summary>Preserves the original authorization when cancellation or ambiguous evidence interrupts dispatch.</summary>
    /// <param name="cancel">Cancel just after authorization, or fail observation after submission.</param>
    /// <returns>Completion after an observation-only recovery attempt.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedHandoffDoesNotPermitASecondAuthorization(bool cancel)
    {
        var probe = await Create();
        using var source = new CancellationTokenSource();
        probe.OnStep = step =>
        {
            if (cancel && step == "authorize")
            {
                source.Cancel();
            }
            if (step == "observe")
            {
                throw new ReleaseFailure("conflicting-start");
            }
        };
        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.Run(token: source.Token));
        }
        else
        {
            await IngressFixtures.Deny(() => probe.Run(), "conflicting-start");
        }
        Assert.DoesNotContain("confirm", probe.Calls);
        Assert.Contains("release", probe.Calls);
        probe.OnStep = null;
        if (cancel)
        {
            await IngressFixtures.Deny(() => probe.Run(), "start-unconfirmed");
            Assert.DoesNotContain("start", probe.Calls);
        }
        else
        {
            Assert.Equal(probe.Checkpoint, await probe.Run());
            Assert.Single(probe.Calls, step => step == "start");
        }
        Assert.Single(probe.Calls, step => step == "authorize");
    }

    /// <summary>Proves that an unavailable deployment or lost lease cannot reserve a send.</summary>
    /// <param name="fault">Point of failure before the single authorization.</param>
    /// <returns>Completion after checking the order of the successful takeover.</returns>
    [Theory]
    [InlineData("prepare")]
    [InlineData("renew")]
    public async Task FailureBeforeReservationLeavesTheSendAvailable(string fault)
    {
        var probe = await Create();
        probe.Fault = fault;
        await IngressFixtures.Deny(() => probe.Run(), "commit-uncertain");
        Assert.Null(probe.Claim.Reference);
        Assert.DoesNotContain("start", probe.Calls);
        probe.Fault = null;
        probe.Calls.Clear();
        await probe.Run();
        Assert.Equal(["acquire", "prepare", "renew", "authorize", "start", "observe", "confirm"], probe.Calls);
    }

    /// <summary>Rejects contradictory private observations and a substituted confirmed receipt.</summary>
    /// <returns>Completion after recovery of only the original verified milestone.</returns>
    [Fact]
    public async Task ContradictionsCannotConfirmOrTriggerAnotherStart()
    {
        var probe = await Create();
        probe.Fault = "start";
        await IngressFixtures.Deny(() => probe.Run(), "commit-uncertain");
        probe.Fault = null;
        var original = Assert.IsType<StartConfirmation>(probe.Checkpoint);
        foreach (var invalid in new[]
        {
            original with { Reference = new string('a', 32) },
            original with { State = "review" },
            original with { VisitId = "private/instance" },
            original with { EvidenceDigest = new string('A', 64) }
        })
        {
            probe.Checkpoint = invalid;
            await IngressFixtures.Deny(() => probe.Run(), "invalid-confirmation");
        }
        Assert.DoesNotContain("confirm", probe.Calls);
        probe.Checkpoint = original;
        Assert.Equal(original, await probe.Run());
        probe.Claim = probe.Claim with
        {
            Confirmation = original with
            {
                State = "other"
            }
        };
        await IngressFixtures.Deny(() => probe.Run(), "invalid-confirmation");
        Assert.Single(probe.Calls, step => step == "start");
        Assert.Single(probe.Calls, step => step == "confirm");
    }

    /// <summary>Retains original causality across worker loss while concurrent deliveries isolate safe log scopes.</summary>
    /// <returns>Completion after a throwing diagnostic sink and independent tenant recovery.</returns>
    [Fact]
    public async Task DeliveryScopesSurviveSinkFailureAndRemainIsolated()
    {
        var east = await Create();
        var west = await Create(west: true);
        var observations = new System.Collections.Concurrent.ConcurrentQueue<StartObservation>();
        void Log(StartObservation item)
        {
            observations.Enqueue(item);
            throw new InvalidOperationException("sink unavailable");
        }

        east.Fault = "start";
        await Task.WhenAll(IngressFixtures.Deny(() => east.Run(Log), "commit-uncertain"), west.Run(Log));
        east.Fault = null;
        await east.Run(Log);
        Assert.Equal(3, observations.Select(x => x.DeliveryId).Distinct().Count());
        Assert.NotEqual(east.Claim.Reference, west.Claim.Reference);
        Assert.Equal(2, east.Requests.Count);
        Assert.Single(west.Requests);
        foreach (var probe in new[] { east, west })
        {
            foreach (var request in probe.Requests)
            {
                Assert.Equal("accepted", request.Context.Correlation);
                Assert.Equal("upstream", request.Context.Cause);
                Assert.Equal(probe.Claim.Context, request.Context);
                Assert.Equal(probe.Claim.Reference, request.Reference);
                Assert.Equal(WorkflowCaseTests.Input().Digest, request.InputDigest);
                var scope = observations.Where(x => x.DeliveryId == request.DeliveryId).ToArray();
                Assert.Equal("pending", scope.First().Code);
                Assert.All(scope, item =>
                {
                    Assert.Equal(request.RunId, item.RunId);
                    Assert.Equal(request.Context.Occurrence, item.Cause);
                    Assert.DoesNotContain(request.Context.Tenant!, item.ToString());
                    Assert.DoesNotContain(request.Context.Correlation, item.ToString());
                });
            }
        }
    }

    private sealed class Probe(IngressFixtures catalog, StartClaim initial) : IStartDispatchStore, IStartProvider
    {
        /// <summary>Retains immutable authorization and confirmation across fresh coordinators.</summary>
        internal StartClaim Claim { get; set; } = initial;

        /// <summary>Supplies the independently installed deployment.</summary>
        internal StartWorker Worker
        {
            get; set;
        } = new(initial.Admission.Identity.Scope, initial.Admission.Binding.Placement,
            initial.Admission.Selection.Metadata.Deployment, initial.Admission.Selection.Metadata.Digest, TimeSpan.FromMinutes(1));

        /// <summary>Specifies an operation whose acknowledgement should be lost.</summary>
        internal string? Fault
        {
            get; set;
        }

        /// <summary>Injects cancellation or a contradictory result at an exact operation boundary.</summary>
        internal Action<string>? OnStep
        {
            get; set;
        }

        /// <summary>Supplies the provider's independently committed checkpoint.</summary>
        internal StartConfirmation? Checkpoint
        {
            get; set;
        }

        /// <summary>Records all boundaries in order.</summary>
        internal List<string> Calls { get; } = [];

        /// <summary>Records the context of each worker delivery reaching provider preparation.</summary>
        internal List<StartRequest> Requests { get; } = [];

        /// <summary>Opens a fresh coordinator for this admission.</summary>
        /// <param name="log">Optional worker observer.</param>
        /// <param name="reader">Optional replacement reader for incompatible input tests.</param>
        /// <param name="token">Cancels the current delivery only.</param>
        /// <returns>The verified evidence returned to the worker.</returns>
        internal Task<StartConfirmation> Run(Action<StartObservation>? log = null, WorkflowDataContract<string>? reader = null,
            CancellationToken token = default) =>
            new DurableStartDispatch<string>(Worker, this, catalog, reader ?? WorkflowCaseTests.Input().Contract, this, log)
                .DispatchAsync(Claim.Admission.Receipt.RunId, token);

        private void Hit(string name)
        {
            Calls.Add(name);
            OnStep?.Invoke(name);
            if (name == Fault)
            {
                throw new ReleaseFailure("commit-uncertain");
            }
        }

        /// <summary>Returns a fresh claim or the confirmed result.</summary>
        /// <param name="worker">Worker under test.</param>
        /// <param name="runId">Requested run.</param>
        /// <param name="token">Call cancellation.</param>
        /// <returns>The next detached snapshot.</returns>
        Task<StartClaim> IStartDispatchStore.AcquireAsync(StartWorker worker, Guid runId, CancellationToken token)
        {
            Hit("acquire");
            if (Claim.Confirmation is null)
            {
                Claim = Claim with
                {
                    ClaimId = Guid.NewGuid(),
                    Generation = Claim.Generation + 1
                };
            }
            return Task.FromResult(Claim);
        }

        /// <summary>Models a successful lease extension or loss.</summary>
        /// <param name="worker">Bound worker.</param>
        /// <param name="claim">Original owner.</param>
        /// <param name="token">Call cancellation.</param>
        /// <returns>The same ownership with a fresh expiry.</returns>
        Task<StartClaim> IStartDispatchStore.RenewAsync(StartWorker worker, StartClaim claim, CancellationToken token)
        {
            Hit("renew");
            return Task.FromResult(claim with
            {
                ExpiresUtc = claim.ExpiresUtc.AddSeconds(1)
            });
        }

        /// <summary>Records a failed dispatch relinquishing ownership.</summary>
        /// <param name="worker">Bound worker.</param>
        /// <param name="claim">Owner being released.</param>
        /// <param name="token">Call cancellation.</param>
        /// <returns>Completion after releasing ownership.</returns>
        Task IStartDispatchStore.ReleaseAsync(StartWorker worker, StartClaim claim, CancellationToken token)
        {
            Hit("release");
            return Task.CompletedTask;
        }

        /// <summary>Reserves the only possible send before simulating any response loss.</summary>
        /// <param name="worker">Bound worker.</param>
        /// <param name="claim">Current owner.</param>
        /// <param name="reference">Stable start reference.</param>
        /// <param name="token">Call cancellation.</param>
        /// <returns>Completion after authorization.</returns>
        Task IStartDispatchStore.AuthorizeAsync(StartWorker worker, StartClaim claim, string reference, CancellationToken token)
        {
            Assert.Null(Claim.Reference);
            Claim = Claim with
            {
                Reference = reference
            };
            Hit("authorize");
            return Task.CompletedTask;
        }

        /// <summary>Persists confirmation before any lost response.</summary>
        /// <param name="worker">Bound worker.</param>
        /// <param name="claim">Current owner.</param>
        /// <param name="confirmation">Committed provider visit.</param>
        /// <param name="token">Call cancellation.</param>
        /// <returns>Completion after confirmation.</returns>
        Task IStartDispatchStore.ConfirmAsync(StartWorker worker, StartClaim claim, StartConfirmation confirmation,
            CancellationToken token)
        {
            Assert.Equal(Claim.Reference, confirmation.Reference);
            Claim = Claim with
            {
                ClaimId = Guid.Empty,
                ExpiresUtc = default,
                Confirmation = confirmation
            };
            Hit("confirm");
            return Task.CompletedTask;
        }

        /// <summary>Yields before preparing the exact installed graph.</summary>
        /// <param name="request">Scoped start.</param>
        /// <param name="token">Call cancellation.</param>
        /// <returns>Completion after preparation.</returns>
        async Task IStartProvider.PrepareAsync(StartRequest request, CancellationToken token)
        {
            await Task.Yield();
            Requests.Add(request);
            Hit("prepare");
        }

        /// <summary>Commits an independent checkpoint before the simulated acknowledgement.</summary>
        /// <param name="request">Newly authorized start.</param>
        /// <param name="token">Call cancellation.</param>
        /// <returns>Completion after provider submission.</returns>
        Task IStartProvider.StartAsync(StartRequest request, CancellationToken token)
        {
            Assert.Equal(Claim.Reference, request.Reference);
            Checkpoint = new(request.Reference, request.Plan.Start, "visit.1", new string('b', 64));
            Hit("start");
            return Task.CompletedTask;
        }

        /// <summary>Reads the checkpoint without authorizing work.</summary>
        /// <param name="request">Original request identity.</param>
        /// <param name="token">Call cancellation.</param>
        /// <returns>Current committed evidence, if visible.</returns>
        Task<StartConfirmation?> IStartProvider.ObserveAsync(StartRequest request, CancellationToken token)
        {
            Hit("observe");
            return Task.FromResult(Checkpoint);
        }
    }
}

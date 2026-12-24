using System.Text.Json;
using System.Transactions;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.Telemetry;
using RequestProcessing.Core.Workflow.UnitTests.Capabilities;
using RequestProcessing.Core.Workflow.UnitTests.Ingress;
using RequestProcessing.Core.Workflow.UnitTests.Releases;
using RequestProcessing.Core.Workflow.UnitTests.Signals;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Operations;

/// <summary>Challenges the typed local boundary with a detached publication and independent owner receipts.</summary>
public sealed class LocalEntryTests : IEntryAttemptStore
{
    private readonly IngressFixtures _host = new();
    private readonly SignalProbe _signals = new();
    private readonly List<LocalEntryObservation> _events = [];
    private readonly List<LocalEntryInvocation> _calls = [];
    private readonly Guid _run = Guid.NewGuid();
    private LocalEntryProfile _profile = null!;
    private VerifiedEntryPlan _plan = null!;
    private StartWorker _worker = null!;
    private LocalEntryIntent _intent = null!;
    private EntryAuthorization? _authorization;
    private LocalEntryReceipt<string>? _receipt;
    private int _claims, _probes, _released, _disposed;
    private bool _loseAuthorization, _loseReply, _releaseFails;
    private Action? _onObservation;
    private Func<EntryClaim, EntryClaim> _issue = claim => claim;
    private Func<CancellationToken, Task>? _delay;

    // The launch budget must come from the store, independently of the worker's wall clock.
    private DateTimeOffset _storeTime = DateTimeOffset.UnixEpoch;
    private readonly List<EntryDecision> _decisions = [];
    private int _jitter;
    private int _transientReads;
    private EntryBindingDescriptor Descriptor => _profile.Descriptor;
    private WorkflowDataContract<string> Reader => (WorkflowDataContract<string>)Descriptor.Contract.Outcomes[_plan.Outcome];

    private async Task Install(string outcome = "reserved", EntryPolicy? policy = null)
    {
        var (catalog, row, profile) = await EntryPublicationTests.LocalAsync(outcome, policy);
        _profile = profile;
        _plan = await catalog.ReadLocalEntryAsync(profile, row.Digest);
        _worker = new(row.Scope, new("group", 1), profile.Deployment!, new string('b', 64), TimeSpan.FromMinutes(1));
        var cause = Guid.NewGuid().ToString("N");
        var evidence = Descriptor.Evidence;
        _host.Identity = new(row.Scope, evidence.Authority.Id, "actor", evidence.Producer.Id, 7,
            "tenant", "cases", cause, row.Scope);
        var visit = new string('a', 64);
        var operation = LocalEntryIntent.OperationId(row.Scope, _run, visit, _plan.RequestState, Descriptor);
        var input = ((WorkflowDataContract<string>)Descriptor.Contract.Input).Capture("");
        var target = new ReplyTarget(_run, visit, operation, LocalEntryIntent.OwnerKey(operation, Descriptor),
            input.Digest, _worker.Placement, Descriptor.Contract.Reference, evidence.Authority.Version);
        _intent = new(new("private-reference", row.Scope, "tenant", evidence.Authority.Id, evidence.Producer.Id,
            target, outcome, new(Reader.Id, Reader.Version, Reader.Digest), "private-correlation", cause), input.ToArray());
    }

    private Task<SignalReceipt> Run(CancellationToken token = default)
    {
        var wrapper = new LocalEntryWrapper<string, string>(_profile, _plan, () => new Owner(this), observation =>
        {
            _events.Add(observation);
            _onObservation?.Invoke();
            throw new IOException("private-sink");
        });
        return new DurableLocalEntry<string, string>(_worker, this, wrapper, _host, _signals).ExecuteAsync(_run, token);
    }

    private async Task Deny(string code) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<ReleaseFailure>(() => Run())).Code);

    /// <summary>Separates stable operation and owner identities from the commitment to the actual input.</summary>
    /// <returns>Completion after challenging each independent identity component and conflicting bytes.</returns>
    [Fact]
    public async Task IdentityIsScopedAndInputIsCheckedSeparately()
    {
        await Install();
        var wait = _intent.Wait;
        var visit = wait.Target.Visit;
        var scope = wait.Scope;
        var other = EntryFixture.Local(EntryFixture.Direct with
        {
            KeyNamespace = "other"
        });
        var identities = new[]
        {
            _intent.Operation,
            LocalEntryIntent.OperationId(new("other", scope.Catalog), _run, visit, "ask", Descriptor),
            LocalEntryIntent.OperationId(new(scope.Environment, "another"), _run, visit, "ask", Descriptor),
            LocalEntryIntent.OperationId(scope, Guid.NewGuid(), visit, "ask", Descriptor),
            LocalEntryIntent.OperationId(scope, _run, new string('b', 64), "ask", Descriptor),
            LocalEntryIntent.OperationId(scope, _run, visit, "other", Descriptor),
            LocalEntryIntent.OperationId(scope, _run, visit, "ask", other)
        };
        Assert.Distinct(identities.Select(id => LocalEntryIntent.OwnerKey(id, Descriptor)));
        Assert.NotEqual(_intent.Key, LocalEntryIntent.OwnerKey(_intent.Operation, other));
        var contract = new WorkflowDataContract<string>("value", 1, WorkflowDataRole.OperationInput,
            [new("text", WorkflowFieldType.String)],
            v => new Dictionary<string, object?> { ["text"] = v }, f => (string)f["text"]!);
        var first = contract.Capture("first");
        var second = contract.Capture("second");
        LocalEntryIntent Bind(WorkflowPayload<string> value) =>
            new(wait with
            {
                Target = wait.Target with
                {
                    InputDigest = value.Digest
                }
            }, value.ToArray());
        Assert.Equal(Bind(first).Key, Bind(second).Key);
        Assert.Equal(Bind(first).Operation, Bind(second).Operation);
        Assert.Equal("entry-conflict", Assert.Throws<ReleaseFailure>(() =>
            new LocalEntryIntent(Bind(first).Wait, second.ToArray())).Code);
    }

    /// <summary>Rejects a changed historical association, reader or live identity before committing a send right.</summary>
    /// <returns>Completion with no owner call and no ingress.</returns>
    [Fact]
    public async Task HistoricalPinsAndCurrentAuthorityMustAgree()
    {
        await Install();
        Assert.Equal("deployment-mismatch", Assert.Throws<ReleaseFailure>(() =>
            new LocalEntryWrapper<string, int>(_profile, _plan, () => throw new InvalidOperationException())).Code);
        var rebound = EntryFixture.Install(Descriptor).WithDeployment(_worker.Deployment with
        {
            ProviderVersion = 2
        });
        Assert.Equal("deployment-mismatch", Assert.Throws<ReleaseFailure>(() =>
            new LocalEntryWrapper<string, string>(rebound, _plan, () => throw new InvalidOperationException())).Code);
        var original = _intent;
        var bytes = ((WorkflowDataContract<string>)Descriptor.Contract.Input).Capture("").ToArray();
        var wait = original.Wait;
        var target = wait.Target;
        foreach (var changed in new[] { wait with { Owner = "another" }, wait with { Producer = "other" },
            wait with { Signal = "chosen" }, wait with { Cause = new string('A', 32) },
            wait with { ResultSchema = new(Reader.Id, 2, Reader.Digest) },
            wait with { Target = target with { Visit = new string('c', 64) } },
            wait with { Target = target with { Contract = new(target.Contract.Id, 2, target.Contract.Digest) } },
            wait with { Target = target with { Key = new string('b', 64) } } })
        {
            _intent = new(changed, bytes);
            await Deny("entry-conflict");
        }
        _intent = original;
        var worker = _worker;
        _worker = worker with
        {
            Deployment = worker.Deployment with
            {
                ProviderVersion = 2
            }
        };
        await Deny("entry-conflict");
        _worker = worker;
        _host.Identity = _host.Identity with
        {
            Cause = Guid.NewGuid().ToString("N")
        };
        await Deny("admission-forbidden");
        Assert.Null(_authorization);
        Assert.Empty(_calls);
        Assert.Empty(_signals.Inputs);
    }

    /// <summary>Requires both the send right and its database issue time before opening the owner scope.</summary>
    /// <param name="missingRight">Omit the right or only the lease clock sample.</param>
    /// <returns>Completion with no owner interaction and no accepted result.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IncompleteAuthorizationCannotInvoke(bool missingRight)
    {
        await Install();
        _issue = claim => missingRight ? claim with { Authorization = null } : claim with { IssuedUtc = null };
        await Deny(missingRight ? "stale-claim" : "entry-blocked");
        Assert.Empty(_calls);
        Assert.Equal(0, _disposed);
        Assert.Empty(_signals.Inputs);
    }

    /// <summary>Proves a lost authorization acknowledgement leaves lookup as the only option, even with no receipt.</summary>
    /// <returns>Completion once all lookup rights are exhausted without a mutation.</returns>
    [Fact]
    public async Task LostAuthorizationNeverSends()
    {
        await Install();
        _loseAuthorization = true;
        await Deny("commit-uncertain");
        var limit = Descriptor.Limits.ProbeLimit;
        for (var i = 0; i <= limit; i++)
        {
            await Deny("entry-blocked");
        }
        Assert.Equal(limit, _calls.Count);
        Assert.All(_calls, call => Assert.True(call.IsLookup));
        Assert.Equal((limit + 2, limit, limit + 2), (_released, _disposed, _claims));
        Assert.Empty(_signals.Inputs);
    }

    /// <summary>Preserves the owner's result through reply loss and failures in both automatic and intentional logs.</summary>
    /// <param name="outcome">Pinned entry result, which may share a name with an article signal.</param>
    /// <returns>Completion after checking distinct deliveries, redaction and the original authorized result.</returns>
    [Theory]
    [InlineData("reserved")]
    [InlineData("delivered")]
    [InlineData("cancel")]
    public async Task UnknownSendRecoversOnlyByOriginalReceipt(string outcome)
    {
        await Install(outcome);
        _loseReply = true;
        _releaseFails = true;
        var diagnostic = new List<WorkflowLog>();
        var telemetry = new WorkflowTelemetry(record =>
        {
            diagnostic.Add(record);
            throw new IOException("private-sink");
        });
        using (telemetry.Activate())
        {
            await Deny("entry-blocked");
        }
        Assert.Empty(_signals.Inputs);
        using (telemetry.Activate())
        {
            Assert.Equal("received", (await Run()).Disposition);
        }
        var deliveries = diagnostic.Where(x => x.Fields["Boundary"] is "invoke" or "lookup").ToArray();
        Assert.Equal(new[] { "pending", "handler", "blocked", "pending", "receipt" }, deliveries.Select(x => x.Code));
        Assert.NotEqual(deliveries[0].Fields["DeliveryId"], deliveries[^1].Fields["DeliveryId"]);
        foreach (var field in new[] { "CorrelationId", "Cause", "OperationId", "VisitId", "AttemptId" })
        {
            Assert.Equal(deliveries[0].Fields[field], deliveries[^1].Fields[field]);
        }
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(diagnostic));
        var accepted = Assert.Single(_signals.Inputs);
        Assert.Equal(_intent.Wait, accepted.Wait);
        Assert.Equal(outcome, accepted.Wait.Signal);
        Assert.Equal(Descriptor.Reference, accepted.EntryBinding);
        Assert.Null(accepted.CommandAttemptId);
        Assert.Equal(_intent.Operation, accepted.MessageId);
        Assert.Equal(new[] { false, true }, _calls.Select(c => c.IsLookup));
        Assert.Distinct(_calls.Select(c => c.DeliveryId));
        Assert.All(_calls, call =>
        {
            Assert.Equal((_intent.Operation, _intent.Key, _intent.InputDigest), (call.OperationId, call.Key, call.InputDigest));
            Assert.Equal((_authorization!.AttemptId, 1), (call.AttemptId, call.AttemptNumber));
            Assert.Equal((_intent.Wait.Correlation, _intent.Wait.Cause), (call.CorrelationId, call.Cause));
            Assert.Equal((_run, _intent.Wait.Target.Visit, _plan.Graph.Digest), (call.RunId, call.VisitId, call.ReleaseDigest));
        });
        Assert.Equal((2, 2), (_disposed, _released));
        Assert.Equal(new[] { "invoke", "handler", "blocked", "lookup", "receipt" }, _events.Select(e => e.Stage));
        Assert.All(_events, observation =>
        {
            var call = Assert.Single(_calls, c => c.DeliveryId == observation.DeliveryId);
            Assert.Equal((call.RunId, call.AttemptId, call.OperationId, Guid.Parse(call.Cause)),
                (observation.RunId, observation.AttemptId, observation.OperationId, observation.Cause));
        });
        var log = JsonSerializer.Serialize(_events);
        foreach (var secret in new[] { "private-", _intent.Key, _intent.InputDigest, _intent.Wait.Target.Visit })
        {
            Assert.DoesNotContain(secret, log);
        }
    }

    /// <summary>Preserves receipt conflicts through a failed lease release.</summary>
    /// <param name="field">Independent contradiction in the owner's stored answer.</param>
    /// <returns>Completion without admission of the conflicting receipt.</returns>
    [Theory]
    [InlineData("operation")]
    [InlineData("key")]
    [InlineData("digest")]
    [InlineData("owner")]
    [InlineData("producer")]
    [InlineData("correlation")]
    [InlineData("outcome")]
    public async Task ReceiptCannotRedirectAnUnknownSend(string field)
    {
        await Install();
        _loseReply = true;
        await Deny("entry-blocked");
        var receipt = _receipt!;
        _receipt = field switch
        {
            "operation" => receipt with { OperationId = _intent.Key },
            "key" => receipt with { Key = _intent.Operation },
            "digest" => receipt with { InputDigest = _intent.Key },
            "owner" => receipt with { Owner = receipt.Producer },
            "producer" => receipt with { Producer = receipt.Owner },
            "correlation" => receipt with { CorrelationId = "other" },
            "outcome" => receipt with { Result = new("other", Reader, "") },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        _releaseFails = true;
        await Deny("entry-conflict");
        Assert.Equal(2, _released);
        Assert.Equal(new[] { false, true }, _calls.Select(c => c.IsLookup));
        Assert.Empty(_signals.Inputs);
    }

    /// <summary>Verifies buffered diagnostics run only after durable acceptance and cleanup.</summary>
    /// <returns>Completion after a delayed, failing observer and independent cancellation.</returns>
    [Fact]
    public async Task BlockedObserverCannotChangeTheBusinessResult()
    {
        await Install();
        using var cancellation = new CancellationTokenSource();
        var observing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        _onObservation = () =>
        {
            observing.TrySetResult();
            resume.Wait(TimeSpan.FromSeconds(5));
        };
        var buffered = false;
        using var telemetry = new WorkflowTelemetry(entry =>
        {
            if (entry.Fields["Boundary"] is "invoke" && entry.Code == "pending")
            {
                buffered = _released == 1 && _signals.Inputs.Count == 1;
            }
        }).Activate();
        var pending = Task.Run(() => Run(cancellation.Token));
        try
        {
            await observing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            Assert.Equal(1, _released);
            Assert.Single(_signals.Inputs);
        }
        finally
        {
            resume.Set();
        }
        Assert.Equal("received", (await pending).Disposition);
        Assert.True(buffered);
        Assert.Equal(new[] { "invoke", "handler", "receipt" }, _events.Select(e => e.Stage));
    }

    /// <summary>Prevents acquisition under an ambient transaction or a pre-cancelled caller.</summary>
    /// <returns>Completion without a lease or owner interaction.</returns>
    [Fact]
    public async Task NoAmbientEnlistmentOrCancelledAcquisition()
    {
        await Install();
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await Deny("entry-enlistment");
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(new(true)));
        Assert.Equal(0, _claims);
        Assert.Empty(_calls);
    }

    /// <summary>Bounds an outstanding invocation by the lease and honors independent caller cancellation.</summary>
    /// <param name="cancel">Whether the caller cancels while the owner is waiting.</param>
    /// <returns>Completion after release and a read-only recovery attempt.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedCallCannotBeRepeated(bool cancel)
    {
        await Install();
        using var stop = new CancellationTokenSource();
        _delay = token =>
        {
            if (cancel)
            {
                stop.Cancel();
            }
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(stop.Token));
        }
        else
        {
            _worker = _worker with
            {
                Lease = TimeSpan.FromMilliseconds(250)
            };
            await Deny("entry-blocked").WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(1, _released);
        await Deny("entry-blocked");
        Assert.Equal(new[] { false, true }, _calls.Select(c => c.IsLookup));
        Assert.Empty(_signals.Inputs);
    }

    /// <summary>Runs both scripted routing reads through the typed wrapper using the fixture's clock and jitter.</summary>
    /// <param name="issue">Synthetic retry case.</param>
    /// <returns>Completion after verifying the original operation, exact dispatch times and final disposition.</returns>
    [Theory]
    [InlineData("Q-19")]
    [InlineData("Q-20")]
    public async Task RoutingReadUsesTheOriginalWindow(string issue)
    {
        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "cases", "retries.json")));
        var fixture = document.RootElement;
        Assert.Equal("workflow-retry-examples/1", fixture.GetProperty("format").GetString());
        Assert.True(fixture.GetProperty("synthetic").GetBoolean());
        Assert.Equal("attendance.presence@2", fixture.GetProperty("release").GetString());
        var operation = fixture.GetProperty("operations").EnumerateArray()
            .Single(x => x.GetProperty("operationId").GetString() == issue);
        Assert.Equal("route", operation.GetProperty("slot").GetString());
        var policyName = fixture.GetProperty("operationPolicies").GetProperty("route").GetString()!;
        Assert.Equal("routing-read@1", policyName);
        Assert.Equal(policyName, operation.GetProperty("policy").GetString());
        var policy = fixture.GetProperty("policies").GetProperty(policyName);
        int Limit(string property) => policy.GetProperty(property).GetInt32();
        var transient = Assert.Single(policy.GetProperty("eligibleCodes").EnumerateArray()).GetString();
        Assert.Equal("delivery.transient", transient);
        var attempts = operation.GetProperty("attempts").EnumerateArray().ToArray();
        Assert.Equal(2, attempts.Length);
        var first = attempts[0];
        var last = attempts[1];
        Assert.Equal(transient, first.GetProperty("outcome").GetString());
        var start = first.GetProperty("startedAt").GetDateTimeOffset();
        var due = first.GetProperty("nextRetryAt").GetDateTimeOffset();
        var expected = operation.GetProperty("expected");
        _storeTime = start;
        _jitter = first.GetProperty("jitterSeconds").GetInt32();
        var diagnostics = new List<WorkflowLog>();
        using var telemetry = new WorkflowTelemetry(diagnostics.Add).Activate();
        _transientReads = attempts.Count(x => x.GetProperty("outcome").GetString() == transient);
        _delay = _ =>
        {
            _storeTime = last.GetProperty("endedAt").GetDateTimeOffset();
            return Task.CompletedTask;
        };
        var timeout = Limit("attemptTimeoutSeconds");
        var limit = Limit("maxAttempts");
        await Install("primaryAssigned", new EntryPolicy("routing-read", 1, limit, timeout, timeout, 2, Limit("windowSeconds"), 60, false)
        {
            Retry = new(true, Limit("baseDelaySeconds"), Limit("capSeconds"), Limit("maxJitterSeconds"), limit)
        });

        await Deny("entry-retry-scheduled");
        Assert.Contains(diagnostics, x => x.Code == "retry-scheduled");
        Assert.Equal("schedule", first.GetProperty("decision").GetString());
        Assert.Equal(first.GetProperty("endedAt").GetDateTimeOffset(), _storeTime);
        Assert.Equal(due, last.GetProperty("startedAt").GetDateTimeOffset());
        Assert.Equal(new EntryDecision("retry-scheduled", due), Assert.Single(_decisions));
        Assert.Empty(_signals.Inputs);
        Assert.Single(_calls);
        _storeTime = due;
        if (_transientReads == 2)
        {
            await Deny("entry-failed");
            Assert.Equal("stop", last.GetProperty("decision").GetString());
            Assert.Equal("attempt-limit", last.GetProperty("reason").GetString());
            Assert.Equal("exhausted", expected.GetProperty("disposition").GetString());
            Assert.Equal(new EntryDecision("attempt-exhausted", null), _decisions[1]);
            Assert.Empty(_signals.Inputs);
        }
        else
        {
            Assert.Equal("received", (await Run()).Disposition);
            Assert.Equal(last.GetProperty("outcome").GetString(), Assert.Single(_signals.Inputs).Wait.Signal);
            Assert.Equal("finish", last.GetProperty("decision").GetString());
            Assert.Equal("recovered", expected.GetProperty("disposition").GetString());
            Assert.Single(_decisions);
        }
        Assert.Equal(last.GetProperty("endedAt").GetDateTimeOffset(), _storeTime);
        Assert.Equal(expected.GetProperty("retries").GetInt32(), _calls.Count - 1);
        Assert.Equal(attempts.Select(x => x.GetProperty("number").GetInt32()), _calls.Select(c => c.AttemptNumber));
        Assert.Distinct(_calls.Select(c => c.AttemptId));
        Assert.Distinct(_calls.Select(c => c.DeliveryId));
        Assert.All(_calls, call =>
        {
            Assert.False(call.IsLookup);
            Assert.Equal((_run, _plan.Graph.Digest), (call.RunId, call.ReleaseDigest));
            Assert.Equal((_intent.Wait.Correlation, _intent.Wait.Cause), (call.CorrelationId, call.Cause));
            Assert.Equal((_intent.Operation, _intent.Key, _intent.InputDigest, _intent.Wait.Target.Visit),
                (call.OperationId, call.Key, call.InputDigest, call.VisitId));
        });
        Assert.Equal((start, due, start.AddSeconds(Limit("windowSeconds"))),
            (_authorization!.FirstUtc!.Value, _authorization.AtUtc, _authorization.DeadlineUtc));
    }

    /// <summary>Does not treat a lost write reply as an eligible failure, even with a remaining attempt.</summary>
    /// <returns>Completion after reading the original receipt without a second mutation.</returns>
    [Fact]
    public async Task UncertainMutationNeverReissuesUnderRetryPolicy()
    {
        await Install(policy: new EntryPolicy("debit", 1, 2, 5, 5, 2, 30, 60, false)
        {
            Retry = new(false, 1, 2, 1, 2)
        });
        _loseReply = true;
        await Deny("entry-blocked");
        Assert.Equal("received", (await Run()).Disposition);
        Assert.Equal(new[] { false, true }, _calls.Select(call => call.IsLookup));
        Assert.All(_calls, call => Assert.Equal(_authorization!.AttemptId, call.AttemptId));
        Assert.Empty(_decisions);
    }

    /// <summary>Only an explicitly installed read can turn a local timeout into a safe retry.</summary>
    /// <param name="readOnly">Whether the operator attested that this handler is read-only.</param>
    /// <returns>Completion after checking a single bounded call and its resulting decision.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TimeoutClassificationDependsOnTheInstalledEffect(bool readOnly)
    {
        await Install(policy: new EntryPolicy("timed", 1, 2, 1, 5, 2, 30, 60, false)
        {
            Retry = new(readOnly, 1, 2, 1, 2)
        });
        _delay = token => Task.Delay(Timeout.InfiniteTimeSpan, token);
        await Deny(readOnly ? "entry-retry-scheduled" : "entry-blocked").WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(Assert.Single(_calls).IsLookup);
        Assert.Empty(_signals.Inputs);
        if (readOnly)
        {
            Assert.Equal("retry-scheduled", Assert.Single(_decisions).Code);
        }
        else
        {
            Assert.Empty(_decisions);
        }
    }

    private sealed class Owner(LocalEntryTests test) : ILocalEntryScope<string, string>
    {
        /// <summary>Identifies the independently resolved implementation.</summary>
        public CapabilityRef Binding => test.Descriptor.Reference;

        /// <summary>Captures the original keyed receipt before simulating response loss.</summary>
        /// <param name="context">Committed send context.</param>
        /// <param name="input">Typed historical argument.</param>
        /// <param name="cancellationToken">Bounded owner call.</param>
        /// <returns>The committed result if the response survives.</returns>
        public async Task<LocalEntryReceipt<string>?> InvokeAsync(LocalEntryInvocation context, string input,
            CancellationToken cancellationToken)
        {
            test._calls.Add(context);
            context.Observe();
            if (context.AttemptNumber <= test._transientReads)
            {
                test._storeTime = test._storeTime.AddSeconds(2);
                throw context.NoEffect(transient: true);
            }
            if (test._delay != null)
            {
                await test._delay(cancellationToken);
            }
            test._receipt = new(context.OperationId, context.Key, context.InputDigest, test.Descriptor.Evidence.Authority,
                test.Descriptor.Evidence.Producer, context.CorrelationId, new(test._plan.Outcome, test.Reader, ""));
            return test._loseReply ? throw new IOException("private-owner") : test._receipt;
        }

        /// <summary>Reads only the prior receipt from an independent scope.</summary>
        /// <param name="context">Reconciliation context.</param>
        /// <param name="cancellationToken">Bounded query.</param>
        /// <returns>Original evidence or no result.</returns>
        public Task<LocalEntryReceipt<string>?> LookupAsync(LocalEntryInvocation context, CancellationToken cancellationToken)
        {
            test._calls.Add(context);
            return Task.FromResult(test._receipt);
        }

        /// <summary>Records closure of this delivery's scope.</summary>
        /// <returns>Immediate disposal.</returns>
        public ValueTask DisposeAsync()
        {
            test._disposed++;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Issues a new lease over the same operation and prior send right.</summary>
    /// <param name="worker">Installed lease.</param>
    /// <param name="runId">Operation owner.</param>
    /// <param name="token">Caller cancellation.</param>
    /// <returns>Fresh ownership and the existing authorization.</returns>
    Task<EntryClaim> IEntryStore.AcquireAsync(StartWorker worker, Guid runId, CancellationToken token) =>
        Task.FromResult(new EntryClaim(_intent, Guid.NewGuid(), ++_claims, _storeTime + worker.Lease, _authorization, _probes)
        {
            RetryDue = _decisions.LastOrDefault()?.DueUtc == _storeTime
        });

    /// <summary>Records the scripted time of the classified failure and preserves the sampled schedule.</summary>
    /// <param name="worker">Worker of the original operation.</param>
    /// <param name="claim">Current lease and issued right.</param>
    /// <param name="grant">Authenticated reply permission.</param>
    /// <param name="failure">Proof from this invocation.</param>
    /// <param name="token">Caller cancellation.</param>
    /// <returns>The policy decision for the current attempt.</returns>
    Task<EntryDecision> IEntryAttemptStore.FailAsync(StartWorker worker, EntryClaim claim, AdmissionAccess grant,
        EntryFailure failure, CancellationToken token)
    {
        Assert.Equal(_worker, worker);
        Assert.Equal(_authorization, claim.Authorization);
        Assert.Equal(_authorization!.AttemptId, failure.AttemptId);
        var decision = EntryRetry.Decide(Descriptor.Limits, _authorization, _storeTime, failure.Transient, failure.RetryAfterUtc, _jitter);
        _decisions.Add(decision);
        return Task.FromResult(decision);
    }

    /// <summary>The dispatch path must not require access to the inspection view.</summary>
    /// <param name="worker">Worker requesting the history.</param>
    /// <param name="runId">Public run identity.</param>
    /// <param name="grant">Current reply authority.</param>
    /// <param name="token">Caller cancellation.</param>
    /// <returns>No inspection data in this dispatch-only fixture.</returns>
    Task<IReadOnlyList<EntryAttempt>> IEntryAttemptStore.HistoryAsync(StartWorker worker, Guid runId,
        AdmissionAccess grant, CancellationToken token) => throw new NotSupportedException();

    /// <summary>Persists one authorization even when the caller loses its acknowledgement.</summary>
    /// <param name="worker">Installed worker.</param>
    /// <param name="claim">Original lease.</param>
    /// <param name="grant">Checked right.</param>
    /// <param name="token">Caller cancellation.</param>
    /// <returns>Authorized claim.</returns>
    Task<EntryClaim> IEntryStore.AuthorizeAsync(StartWorker worker, EntryClaim claim, AdmissionAccess grant,
        CancellationToken token)
    {
        var now = _storeTime;
        if (_authorization == null)
        {
            _authorization = new(claim.ClaimId, now, now.AddSeconds(Descriptor.Limits.ExpirySeconds));
        }
        else
        {
            Assert.True(claim.RetryDue);
            Assert.Equal(now, Assert.Single(_decisions).DueUtc);
            _authorization = new(claim.ClaimId, now, _authorization.DeadlineUtc, 2, _authorization.AtUtc);
        }
        return _loseAuthorization ? throw new ReleaseFailure("commit-uncertain") :
            Task.FromResult(_issue(claim with
            {
                Authorization = _authorization,
                IssuedUtc = now
            }));
    }

    /// <summary>Accounts for each durable receipt lookup.</summary>
    /// <param name="worker">Installed worker.</param>
    /// <param name="claim">Original lease.</param>
    /// <param name="grant">Checked right.</param>
    /// <param name="token">Caller cancellation.</param>
    /// <returns>Claim with one more lookup.</returns>
    Task<EntryClaim> IEntryStore.ProbeAsync(StartWorker worker, EntryClaim claim, AdmissionAccess grant,
        CancellationToken token) =>
        Task.FromResult(claim with
        {
            Probes = ++_probes,
            IssuedUtc = _storeTime
        });

    /// <summary>Verifies cleanup remains independent of cancellation.</summary>
    /// <param name="worker">Installed worker.</param>
    /// <param name="claim">Lease to release.</param>
    /// <param name="token">Independent cancellation.</param>
    /// <returns>Completion after recording release.</returns>
    Task IEntryStore.ReleaseAsync(StartWorker worker, EntryClaim claim, CancellationToken token)
    {
        Assert.False(token.CanBeCanceled);
        _released++;
        return _releaseFails ? throw new ReleaseFailure("stale-claim") : Task.CompletedTask;
    }

    /// <summary>Rejects unexpected registration during delivery.</summary>
    /// <typeparam name="T">Argument type.</typeparam>
    /// <param name="worker">Installed worker.</param>
    /// <param name="runId">Original run.</param>
    /// <param name="input">Proposed argument.</param>
    /// <param name="cancellationToken">Caller cancellation.</param>
    /// <returns>No replacement intent is permitted.</returns>
    Task<LocalEntryIntent> IEntryStore.RegisterAsync<T>(StartWorker worker, Guid runId, WorkflowPayload<T> input,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    /// <summary>Rejects unregistered visit discovery during an explicit delivery.</summary>
    /// <param name="worker">Installed worker.</param>
    /// <param name="limit">Requested count.</param>
    /// <param name="cancellationToken">Caller cancellation.</param>
    /// <returns>No discovery is permitted.</returns>
    Task<IReadOnlyList<Guid>> IEntryStore.PendingAsync(StartWorker worker, int limit, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    /// <summary>Rejects background work discovery during an explicit delivery.</summary>
    /// <param name="worker">Installed worker.</param>
    /// <param name="limit">Requested count.</param>
    /// <param name="cancellationToken">Caller cancellation.</param>
    /// <returns>No discovery is permitted.</returns>
    Task<IReadOnlyList<Guid>> IEntryStore.DueAsync(StartWorker worker, int limit, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    /// <summary>Forbids extending the lease to bypass a timeout.</summary>
    /// <param name="worker">Installed worker.</param>
    /// <param name="claim">Original ownership.</param>
    /// <param name="cancellationToken">Caller cancellation.</param>
    /// <returns>No renewal is permitted.</returns>
    Task<EntryClaim> IEntryStore.RenewAsync(StartWorker worker, EntryClaim claim, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    /// <summary>Forbids cached responses before the first acceptance.</summary>
    /// <param name="worker">Installed worker.</param>
    /// <param name="claim">Current lease.</param>
    /// <param name="grant">Current permission.</param>
    /// <param name="cancellationToken">Caller cancellation.</param>
    /// <returns>No previously accepted response is available.</returns>
    Task<SignalReceipt> IEntryStore.CheckReceiptAsync(StartWorker worker, EntryClaim claim, AdmissionAccess grant,
        CancellationToken cancellationToken) => throw new NotSupportedException();
}

using System.Transactions;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Http;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.UnitTests.Capabilities;
using RequestProcessing.Core.Workflow.UnitTests.Ingress;
using RequestProcessing.Core.Workflow.UnitTests.Releases;
using RequestProcessing.Core.Workflow.UnitTests.Signals;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Http;

/// <summary>Challenges typed HTTP roles without opening a socket or manufacturing an invocation.</summary>
public sealed class HttpEntryTests
{
    private static OwnerHttpTransport Transport(Action<HttpMethod, byte[]?> intercept) =>
        new(new OwnerHttpDestination(new("https://owner.invalid/reserve"), new("https://owner.invalid/receipt"),
            () => throw new InvalidOperationException("Credentials must never be requested."), TimeSpan.FromSeconds(5)),
            next => new StopBeforeNetwork(next, intercept));

    private sealed class StopBeforeNetwork(HttpMessageHandler next, Action<HttpMethod, byte[]?> intercept) : DelegatingHandler(next)
    {
        /// <summary>Observes the application request, then interrupts it before any network or credential access.</summary>
        /// <param name="request">Request prepared by the role.</param>
        /// <param name="token">Bounded delivery deadline.</param>
        /// <returns>No owner response.</returns>
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            await Task.Yield();
            intercept(request.Method, request.Content == null ? null : await request.Content.ReadAsByteArrayAsync(token));
            throw new IOException("private-owner");
        }
    }

    /// <summary>Requires an installed direct mutation and a distinct original reader before any delivery.</summary>
    [Fact]
    public void OnlyProtectedDirectBindingsSupportBothTypedRoles()
    {
        var transport = Transport((_, _) => throw new InvalidOperationException());
        var direct = EntryFixture.Local();
        var handler = new HttpEntryHandler<string, string>(direct, transport);
        var reader = new HttpReceiptQuery<string>(direct, transport);
        Assert.Equal(direct.Delivery.Handler, handler.Handler);
        Assert.Equal(direct.Delivery.Connector, handler.Connector);
        Assert.Equal(direct.Evidence.ReceiptQuery, reader.Reader);
        Assert.Throws<BindingFailure>(() => new HttpEntryHandler<int, string>(direct, transport));
        Assert.Throws<BindingFailure>(() => new HttpEntryHandler<string, int>(direct, transport));
        Assert.Throws<BindingFailure>(() => new HttpReceiptQuery<int>(direct, transport));

        var unit = EntryFixture.Pin("workflow.dispatch", '1');
        var sender = new EntryInstallation(direct.Evidence.Producer, unit);
        var command = EntryFixture.Local(direct.Delivery with
        {
            Kind = "command",
            Transactions = [new("outbox", unit)]
        }, sender);
        var sameConnector = EntryFixture.Create(evidence: direct.Evidence with
        {
            ReceiptQuery = direct.Delivery.Connector
        }, contract: direct.Contract);
        var eventOnly = EntryFixture.Create(evidence: direct.Evidence with
        {
            ReceiptQuery = null,
            ResultEvent = EntryFixture.Pin("event", 'a')
        }, policy: direct.Limits with
        {
            ProbeLimit = 0
        }, contract: direct.Contract);
        foreach (var descriptor in new[] { command, sameConnector, eventOnly, EntryFixture.Create(), EntryFixture.Local(installed: sender) })
        {
            Assert.Throws<BindingFailure>(() => new HttpEntryHandler<string, string>(descriptor, transport));
            Assert.Throws<BindingFailure>(() => new HttpReceiptQuery<string>(descriptor, transport));
        }
        Assert.Throws<BindingFailure>(() => EntryFixture.Local(direct.Delivery with
        {
            Deduplicate = false
        }));
    }

    /// <summary>Refuses crossed roles, changed effective keys and changed payloads before touching the channel.</summary>
    /// <returns>Completion with no application handler invocation or credential request.</returns>
    [Fact]
    public async Task WrongAuthorityOrArgumentCannotReachTheChannel()
    {
        var (descriptor, send, lookup) = await ContextsAsync();
        var contacts = 0;
        var transport = Transport((_, _) => contacts++);
        var handler = new HttpEntryHandler<string, string>(descriptor, transport);
        var reader = new HttpReceiptQuery<string>(descriptor, transport);
        static async Task Deny(Func<Task> call) => Assert.Equal("entry-conflict", (await Assert.ThrowsAsync<ReleaseFailure>(call)).Code);

        await Deny(() => handler.InvokeAsync(lookup, "", default));
        await Deny(() => reader.LookupAsync(send, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.InvokeAsync(send, "", new(true)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.LookupAsync(lookup, new(true)));
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await Deny(() => handler.InvokeAsync(send, "", default));
            await Deny(() => reader.LookupAsync(lookup, default));
        }

        var crossed = EntryFixture.Local(outcome: "delivered");
        await Deny(() => new HttpEntryHandler<string, string>(crossed, transport).InvokeAsync(send, "", default));
        await Deny(() => new HttpReceiptQuery<string>(crossed, transport).LookupAsync(lookup, default));
        var changed = EntryFixture.Local(descriptor.Delivery with
        {
            KeyNamespace = "foreign"
        });
        await Deny(() => new HttpReceiptQuery<string>(changed, transport).LookupAsync(lookup, default));
        var argument = new WorkflowDataContract<string>("input", 1, WorkflowDataRole.OperationInput,
            [new("value", WorkflowFieldType.String)], value => new Dictionary<string, object?> { ["value"] = value },
            fields => (string)fields["value"]!);
        var contract = new ServiceContract("reserve", 1, "entry", argument, descriptor.Contract.Outcomes);
        var replacement = EntryFixture.Create(contract: contract, evidence: descriptor.Evidence with
        {
            Decoder = contract
        });
        await Deny(() => new HttpEntryHandler<string, string>(replacement, transport).InvokeAsync(send, "changed", default));
        Assert.Equal(0, contacts);
    }

    /// <summary>Shows the canonical POST and a distinct read after loss with redacted automatic and intentional observations.</summary>
    /// <param name="logging">Install a failing sink or disable observation entirely.</param>
    /// <returns>Completion with one send and one lookup for the same original authorization.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedPostCanOnlyReachTheReceiptReader(bool logging)
    {
        var requests = new List<(HttpMethod Method, byte[]? Body)>();
        var observations = new List<LocalEntryObservation>();
        void Observe(LocalEntryObservation item)
        {
            observations.Add(item);
            throw new InvalidOperationException("private-diagnostic");
        }

        var transport = Transport((method, bytes) => requests.Add((method, bytes)));
        var (descriptor, calls) = await ExerciseAsync(transport, logging ? Observe : null);
        var input = ((WorkflowDataContract<string>)descriptor.Contract.Input).Capture("");
        Assert.Equal(new[] { HttpMethod.Post, HttpMethod.Get }, requests.Select(r => r.Method));
        Assert.Equal(input.ToArray(), requests[0].Body);
        Assert.Null(requests[1].Body);
        Assert.Equal(input.Digest, calls[0].InputDigest);
        Assert.Equal(calls[0].AttemptId, calls[1].AttemptId);
        Assert.Equal(calls[0].Key, calls[1].Key);
        Assert.Equal(calls[0].CorrelationId, calls[1].CorrelationId);
        Assert.NotEqual(calls[0].DeliveryId, calls[1].DeliveryId);
        if (!logging)
        {
            Assert.Empty(observations);
            return;
        }
        Assert.Equal(new[] { "invoke", "handler", "blocked", "lookup", "handler", "blocked" }, observations.Select(o => o.Stage));
        foreach (var call in calls)
        {
            var observed = observations.Where(o => o.DeliveryId == call.DeliveryId).ToArray();
            Assert.Equal(3, observed.Length);
            Assert.All(observed, o => Assert.Equal((call.OperationId, call.AttemptId, call.Cause),
                (o.OperationId, o.AttemptId, o.Cause.ToString("N"))));
            var rendered = System.Text.Json.JsonSerializer.Serialize(observed);
            Assert.DoesNotContain(call.Key, rendered);
            Assert.DoesNotContain("private-", rendered);
        }
    }

    /// <summary>Obtains one send and one lookup for the same operation through the public entry worker.</summary>
    /// <returns>Installed descriptor and independent delivery contexts for protocol tests.</returns>
    internal static async Task<(EntryBindingDescriptor Descriptor, LocalEntryInvocation Send, LocalEntryInvocation Lookup)> ContextsAsync()
    {
        var (descriptor, calls) = await ExerciseAsync();
        return (descriptor, calls[0], calls[1]);
    }

    private static async Task<(EntryBindingDescriptor Descriptor, List<LocalEntryInvocation> Calls)> ExerciseAsync(
        OwnerHttpTransport? transport = null, Action<LocalEntryObservation>? observe = null)
    {
        var (catalog, row, profile) = await EntryPublicationTests.LocalAsync(transport == null ? "reserved" : "delivered");
        var plan = await catalog.ReadLocalEntryAsync(profile, row.Digest);
        var descriptor = profile.Descriptor;
        var worker = new StartWorker(row.Scope, new("group", 1), profile.Deployment!, new string('b', 64), TimeSpan.FromMinutes(1));
        var run = Guid.NewGuid();
        var visit = new string('a', 64);
        var operation = LocalEntryIntent.OperationId(row.Scope, run, visit, plan.RequestState, descriptor);
        var cause = Guid.NewGuid().ToString("N");
        var evidence = descriptor.Evidence;
        var owner = evidence.Authority.Id;
        var producer = evidence.Producer.Id;
        var host = new IngressFixtures
        {
            Identity = new(row.Scope, owner, "actor", producer, 7, "tenant", "cases", cause, row.Scope)
        };
        var input = ((WorkflowDataContract<string>)descriptor.Contract.Input).Capture("");
        var result = descriptor.Contract.Outcomes[plan.Outcome];
        var target = new ReplyTarget(run, visit, operation, LocalEntryIntent.OwnerKey(operation, descriptor),
            input.Digest, worker.Placement, descriptor.Contract.Reference, evidence.Authority.Version);
        var intent = new LocalEntryIntent(new("private-reference", row.Scope, "tenant", owner, producer, target,
            plan.Outcome, new(result.Id, result.Version, result.Digest), "private-correlation", cause), input.ToArray());
        var calls = new List<LocalEntryInvocation>();
        var wrapper = new LocalEntryWrapper<string, string>(profile, plan, () => new Scope(descriptor, calls, transport), observe);
        var signals = new SignalProbe();
        var coordinator = new DurableLocalEntry<string, string>(worker, new Store(intent, descriptor.Limits), wrapper, host, signals);
        for (var i = 0; i < 2; i++)
        {
            var error = await Assert.ThrowsAsync<ReleaseFailure>(() => coordinator.ExecuteAsync(run));
            Assert.Contains(error.Code, new[] { "entry-blocked", "entry-conflict" });
        }
        Assert.Empty(signals.Inputs);
        Assert.Equal(new[] { false, true }, calls.Select(x => x.IsLookup));
        return (descriptor, calls);
    }

    private sealed class Scope(EntryBindingDescriptor descriptor, List<LocalEntryInvocation> calls,
        OwnerHttpTransport? transport) : ILocalEntryScope<string, string>
    {
        /// <summary>Identifies the installed test binding.</summary>
        public CapabilityRef Binding => descriptor.Reference;

        /// <summary>Captures the send and optionally hands it to the supervised HTTP role.</summary>
        /// <param name="context">Authorized operation.</param>
        /// <param name="input">Original typed input.</param>
        /// <param name="token">Call deadline.</param>
        /// <returns>No evidence from an interrupted request.</returns>
        public Task<LocalEntryReceipt<string>?> InvokeAsync(LocalEntryInvocation context, string input, CancellationToken token)
        {
            calls.Add(context);
            return transport == null ? Task.FromResult<LocalEntryReceipt<string>?>(null)
                : new HttpEntryHandler<string, string>(descriptor, transport).InvokeAsync(context, input, token);
        }

        /// <summary>Captures an independent receipt lookup without authorizing another mutation.</summary>
        /// <param name="context">Authorized receipt lookup.</param>
        /// <param name="token">Read deadline.</param>
        /// <returns>No evidence from an interrupted lookup.</returns>
        public Task<LocalEntryReceipt<string>?> LookupAsync(LocalEntryInvocation context, CancellationToken token)
        {
            calls.Add(context);
            return transport == null ? Task.FromResult<LocalEntryReceipt<string>?>(null)
                : new HttpReceiptQuery<string>(descriptor, transport).LookupAsync(context, token);
        }

        /// <summary>Ends this delivery.</summary>
        /// <returns>Immediate completion.</returns>
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Store(LocalEntryIntent intent, EntryPolicy limits) : IEntryStore
    {
        private EntryAuthorization? _issued;
        private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

        /// <summary>Claims the same committed operation twice.</summary>
        /// <param name="worker">Execution policy.</param>
        /// <param name="runId">Admitted run.</param>
        /// <param name="token">Cancellation.</param>
        /// <returns>The original authorization when present.</returns>
        public Task<EntryClaim> AcquireAsync(StartWorker worker, Guid runId, CancellationToken token) =>
            Task.FromResult(new EntryClaim(intent, Guid.NewGuid(), _issued == null ? 1 : 2, Now + worker.Lease, _issued));

        /// <summary>Allows a single send.</summary>
        /// <param name="worker">Execution policy.</param>
        /// <param name="claim">Current claim.</param>
        /// <param name="grant">Current callback grant.</param>
        /// <param name="token">Cancellation.</param>
        /// <returns>The only mutation authorization.</returns>
        public Task<EntryClaim> AuthorizeAsync(StartWorker worker, EntryClaim claim, AdmissionAccess grant, CancellationToken token)
        {
            Assert.Null(_issued);
            _issued = new(claim.ClaimId, Now, Now.AddSeconds(limits.ExpirySeconds));
            return Task.FromResult(claim with
            {
                Authorization = _issued,
                IssuedUtc = Now
            });
        }

        /// <summary>Issues the first lookup only.</summary>
        /// <param name="worker">Execution policy.</param>
        /// <param name="claim">Current claim.</param>
        /// <param name="grant">Current callback grant.</param>
        /// <param name="token">Cancellation.</param>
        /// <returns>One consumed investigation right.</returns>
        public Task<EntryClaim> ProbeAsync(StartWorker worker, EntryClaim claim, AdmissionAccess grant, CancellationToken token) =>
            Task.FromResult(claim with
            {
                IssuedUtc = Now,
                Probes = 1
            });

        /// <summary>Releases the simulated claim.</summary>
        /// <param name="worker">Execution policy.</param>
        /// <param name="claim">Original ownership.</param>
        /// <param name="token">Cancellation.</param>
        /// <returns>Immediate completion.</returns>
        public Task ReleaseAsync(StartWorker worker, EntryClaim claim, CancellationToken token) => Task.CompletedTask;

        /// <summary>Refuses setup during a call.</summary>
        /// <typeparam name="T">Input type.</typeparam>
        /// <param name="worker">Execution policy.</param>
        /// <param name="runId">Admitted run.</param>
        /// <param name="input">Proposed argument.</param>
        /// <param name="token">Cancellation.</param>
        /// <returns>No new intent.</returns>
        public Task<LocalEntryIntent> RegisterAsync<T>(StartWorker worker, Guid runId, WorkflowPayload<T> input,
            CancellationToken token) => throw new NotSupportedException();

        /// <summary>Excludes setup discovery.</summary>
        /// <param name="worker">Execution policy.</param>
        /// <param name="limit">Query bound.</param>
        /// <param name="token">Cancellation.</param>
        /// <returns>No discovery result.</returns>
        public Task<IReadOnlyList<Guid>> PendingAsync(StartWorker worker, int limit, CancellationToken token) =>
            throw new NotSupportedException();

        /// <summary>Excludes worker discovery.</summary>
        /// <param name="worker">Execution policy.</param>
        /// <param name="limit">Query bound.</param>
        /// <param name="token">Cancellation.</param>
        /// <returns>No discovery result.</returns>
        public Task<IReadOnlyList<Guid>> DueAsync(StartWorker worker, int limit, CancellationToken token) =>
            throw new NotSupportedException();

        /// <summary>Refuses renewal in this bounded exercise.</summary>
        /// <param name="worker">Execution policy.</param>
        /// <param name="claim">Current claim.</param>
        /// <param name="token">Cancellation.</param>
        /// <returns>No renewed ownership.</returns>
        public Task<EntryClaim> RenewAsync(StartWorker worker, EntryClaim claim, CancellationToken token) =>
            throw new NotSupportedException();

        /// <summary>Refuses a cached receipt in this exercise.</summary>
        /// <param name="worker">Execution policy.</param>
        /// <param name="claim">Current claim.</param>
        /// <param name="grant">Current callback grant.</param>
        /// <param name="token">Cancellation.</param>
        /// <returns>No previous acceptance.</returns>
        public Task<SignalReceipt> CheckReceiptAsync(StartWorker worker, EntryClaim claim, AdmissionAccess grant,
            CancellationToken token) => throw new NotSupportedException();
    }
}

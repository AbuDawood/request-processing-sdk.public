using System.Text;
using RequestProcessing.Core.Messaging;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Messaging;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.UnitTests.Ingress;
using RequestProcessing.Core.Workflow.UnitTests.Releases;
using RequestProcessing.Core.Workflow.UnitTests.Signals;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Capabilities.EntryFixture;

namespace RequestProcessing.Core.Workflow.UnitTests.Messaging;

/// <summary>Checks paired owner units and the protected association independently of any SQL transport.</summary>
public sealed class WorkflowCommandTests
{
    private static readonly CapabilityRef Dispatch = Pin("workflow.dispatch", '1');
    private static readonly CapabilityRef Replies = Pin("finance.replies", '2');
    private static readonly EntryDelivery Command = Direct with
    {
        Connector = Pin("reserve", '3'),
        Kind = "command",
        Transactions = [new("outbox", Dispatch)]
    };
    private static readonly EntryEvidence Results = Evidence with
    {
        Decoder = new ServiceContract("finance.reserve", 1, "entry", Text(WorkflowDataRole.OperationInput),
            [new("reserved", Text(WorkflowDataRole.OperationResult))]),
        ResultEvent = Pin("reserved", '4')
    };
    private static readonly EntryBindingDescriptor Binding = Descriptor();
    private static readonly WorkflowDataContract<string> Reader = (WorkflowDataContract<string>)Binding.Contract.Outcomes["reserved"];
    private readonly Guid _attempt = Guid.NewGuid();
    private readonly Guid _start = Guid.NewGuid();
    private readonly Guid _command = Guid.NewGuid();
    private readonly LocalEntryIntent _intent;

    /// <summary>Installs an independent operation, original visit, argument and protected reply target per test.</summary>
    public WorkflowCommandTests()
    {
        var scope = new ReleaseScope("test", "east");
        var run = Guid.NewGuid();
        var visit = new string('a', 64);
        var input = ((WorkflowDataContract<string>)Binding.Contract.Input).Capture("20");
        var operation = LocalEntryIntent.OperationId(scope, run, visit, "waiting", Binding);
        var target = new ReplyTarget(run, visit, operation, LocalEntryIntent.OwnerKey(operation, Binding),
            input.Digest, new("group", 1), Binding.Contract.Reference, Results.Authority.Version);
        _intent = new LocalEntryIntent(new("private-reference", scope, "tenantA", Results.Authority.Id,
            Results.Producer.Id, target, "reserved", new(Reader.Id, Reader.Version, Reader.Digest), "correlation",
            _command.ToString("N")), input.ToArray());
    }

    private static WorkflowDataContract<string> Text(WorkflowDataRole role, int version = 1) => new("text", version, role,
        [new("value", WorkflowFieldType.String, Maximum: 64)],
        value => new Dictionary<string, object?> { ["value"] = value }, fields => (string)fields["value"]!);

    private static EntryBindingDescriptor Descriptor(EntryDelivery? delivery = null, EntryEvidence? evidence = null) =>
        Create(delivery ?? Command, evidence ?? Results, installed: new(Results.Producer, Dispatch), contract: Results.Decoder);

    private WorkflowCommand<string, string> Install(EntryBindingDescriptor? binding = null, LocalEntryIntent? intent = null,
        CapabilityRef? dispatch = null, CapabilityRef? replies = null) =>
        new(binding ?? Binding, intent ?? _intent, "waiting", _attempt, _start, dispatch ?? Dispatch, replies ?? Replies);

    private static IngressFixtures Source(SignalWaitSpec wait) => new()
    {
        Identity = new(wait.Scope, wait.Owner, "actor", wait.Producer, 7, wait.Tenant, "cases", wait.Cause, wait.Scope),
        History = [new(wait.Reference, wait.Scope, wait.Tenant, wait.Owner, wait.Producer, wait.Target,
            wait.Correlation, wait.Cause, wait.Signal, wait.ResultSchema, Reader)]
    };

    private static ReplyAuthorization<string> Authority(IngressFixtures source) =>
        new(source, IngressFixtures.Scopes, source);

    /// <summary>Requires a matching command installation, occurrence and committed attempt for a typed owner result.</summary>
    /// <returns>Completion after checking restored evidence and refusal before an unauthorized replay.</returns>
    [Fact]
    public async Task AlternateOutcomeRequiresTheOriginalCommandAndLiveAuthority()
    {
        var local = Local(outcome: "delivered");
        var descriptor = Create(Command, local.Evidence with
        {
            ResultEvent = Results.ResultEvent
        },
            installed: new(Results.Producer, Dispatch), contract: local.Contract);
        var (_, plan) = await EntryPublicationTests.CommandAsync(descriptor, Replies);
        var profile = plan.Profile;
        Assert.True(plan.IsCommand);
        Assert.Equal("dispatch", plan.RequestState);
        Assert.Equal("sent", plan.Graph.States[plan.RequestState].Transitions[plan.Outcome]);
        Assert.Throws<ReleaseFailure>(() => new LocalEntryWrapper<string, string>(profile, plan, () => throw new Exception()));
        var scope = profile.Manifest.Reference.Scope;
        var original = _intent.Wait.Target;
        var operation = LocalEntryIntent.OperationId(scope, original.Run, original.Visit, plan.RequestState, descriptor);
        var input = ((WorkflowDataContract<string>)descriptor.Contract.Input).Capture("");
        var reader = (WorkflowDataContract<string>)descriptor.Contract.Outcomes[plan.Outcome];
        var target = new ReplyTarget(original.Run, original.Visit, operation, LocalEntryIntent.OwnerKey(operation, descriptor),
            input.Digest, original.Placement, descriptor.Contract.Reference, Results.Authority.Version);
        var cause = profile.CommandId(operation, _start);
        var wait = new SignalWaitSpec("private-reference", scope, "tenantA", Results.Authority.Id, Results.Producer.Id,
            target, plan.Outcome, new(reader.Id, reader.Version, reader.Digest), "correlation", cause.ToString("N"));
        wait.ValidateEntry(plan);
        Assert.Throws<ReleaseFailure>(wait.Validate);
        Assert.Throws<ReleaseFailure>(() => (wait with { Signal = "reserved" }).ValidateEntry(plan));
        Assert.NotEqual(cause, profile.CommandId(operation, Guid.NewGuid()));
        var flow = new WorkflowCommand<string, string>(descriptor, new(wait, input.ToArray()), plan.RequestState,
            _attempt, _start, Dispatch, Replies);
        Assert.Equal(wait, flow.Intent.Wait);
        var source = Source(wait);
        source.History = [source.History.Single() with { Reader = reader }];
        var authority = new ReplyAuthorization<string>(source, new([(scope, wait.Tenant)]), source);
        var store = new SignalProbe();
        var box = new Capture(Replies.Id);
        var id = Guid.NewGuid();
        await flow.StageResultAsync(box, id, new(plan.Outcome, reader, ""));
        var response = Assert.Single(box.Rows);
        var receipt = await flow.ReceiveResultAsync(response, authority, store);
        Assert.Equal(original.Run, receipt.RunId);
        var accepted = Assert.Single(store.Inputs);
        Assert.Equal(id.ToString("N"), accepted.MessageId);
        Assert.Equal(_attempt, accepted.CommandAttemptId);
        Assert.True(accepted.MatchesCommand(profile, _start, _attempt));
        Assert.False(accepted.MatchesCommand(profile, _start, Guid.NewGuid()));
        Assert.False(accepted.MatchesCommand(profile, Guid.NewGuid(), _attempt));
        source.Revoked = true;
        await Assert.ThrowsAsync<ReleaseFailure>(() => flow.ReceiveResultAsync(response, authority, store));
        Assert.Single(store.Inputs);
    }

    /// <summary>Preserves Start to command to result provenance and rechecks access for every result alias.</summary>
    /// <returns>Completion after verifying two equivalent events and refusing a revoked lookup.</returns>
    [Fact]
    public async Task OriginalEvidenceSurvivesRedeliveryAndRequiresFreshAuthority()
    {
        var flow = Install();
        var sender = new Capture(Dispatch.Id);
        await flow.StageCommandAsync(sender);
        var message = Assert.Single(sender.Rows);
        Assert.Equal("reserve@1", message.Contract);
        Assert.Equal(_command, message.Id);
        Assert.Equal(_start.ToString("N"), message.Cause);
        Assert.Equal(_intent.Wait.Correlation, message.Correlation);
        Assert.DoesNotContain(_intent.Wait.Reference, Encoding.UTF8.GetString(message.Body.Span));
        Assert.Equal(_intent.InputDigest, Install().ReadCommand(message, Dispatch).Digest);
        Assert.Equal("20", flow.ReadCommand(message, Dispatch).Read());
        var result = new OperationResult<string>("reserved", Reader, "approved");
        var owner = new Capture(Replies.Id);
        var source = Source(_intent.Wait);
        var authority = Authority(source);
        for (var i = 0; i < 2; ++i)
        {
            var id = Guid.NewGuid();
            await flow.StageResultAsync(owner, id, result);
            var answer = owner.Rows[i];
            Assert.Equal(id, answer.Id);
            Assert.Equal("reserved@1", answer.Contract);
            Assert.Equal(message.Id.ToString("N"), answer.Cause);
            Assert.Equal(message.Correlation, answer.Correlation);
            var verified = await Install().VerifyResultAsync(answer, authority);
            Assert.Equal(result.Payload.Digest, verified.Payload.Digest);
            Assert.Equal("approved", verified.Payload.Read());
        }
        source.Revoked = true;
        var failure = await Assert.ThrowsAsync<ReleaseFailure>(() => flow.VerifyResultAsync(owner.Rows[0], authority));
        Assert.Equal("admission-forbidden", failure.Code);
    }

    /// <summary>Refuses direct delivery, shared senders, changed original keys and absent recovery paths.</summary>
    [Fact]
    public void RejectsUnqualifiedInstallation()
    {
        Assert.Throws<ReleaseFailure>(() => Install(Local()));
        Assert.Throws<ReleaseFailure>(() => Install(dispatch: Pin(Dispatch.Id, '9')));
        Assert.Throws<ReleaseFailure>(() => Install(replies: Dispatch));
        Assert.Throws<ReleaseFailure>(() => Install(Descriptor(evidence: Results with { ResultEvent = null })));
        Assert.Throws<ReleaseFailure>(() => Install(Descriptor(evidence: Results with { ReceiptQuery = Command.Connector })));
        var wait = _intent.Wait;
        var argument = _intent.ReadInput((WorkflowDataContract<string>)Binding.Contract.Input).ToArray();
        foreach (var other in new[]
        {
            wait with { Scope = new("test", "west") },
            wait with { Target = wait.Target with { Key = "changed" } },
            wait with { Target = wait.Target with { OwnerRevision = 2 } },
            wait with { Cause = _start.ToString("N") },
            wait with { Producer = "other" }
        })
        {
            Assert.Throws<ReleaseFailure>(() => Install(intent: new LocalEntryIntent(other, argument)));
        }
    }

    /// <summary>Rejects crossed units, altered messages and a different implementation under the same operation key.</summary>
    /// <returns>Completion after confirming only the authorized command reached staging.</returns>
    [Fact]
    public async Task RefusesWrongUnitOrChangedCommand()
    {
        var flow = Install();
        var sender = new Capture(Dispatch.Id);
        var owner = new Capture(Replies.Id);
        await Assert.ThrowsAsync<ReleaseFailure>(() => flow.StageCommandAsync(owner));
        await Assert.ThrowsAsync<ReleaseFailure>(() =>
            flow.StageResultAsync(sender, Guid.NewGuid(), new("reserved", Reader, "approved")));
        await Assert.ThrowsAsync<ReleaseFailure>(() => flow.StageResultAsync(owner, _command, new("reserved", Reader, "approved")));
        await Assert.ThrowsAsync<ReleaseFailure>(() =>
            flow.StageResultAsync(owner, Guid.NewGuid(), new("other", Reader, "approved")));
        await Assert.ThrowsAsync<ReleaseFailure>(() =>
            flow.StageResultAsync(owner, Guid.NewGuid(), new("reserved", Text(WorkflowDataRole.OperationResult, 2), "approved")));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => flow.StageCommandAsync(sender, new(true)));
        Assert.Empty(owner.Rows);
        await flow.StageCommandAsync(sender);
        var message = Assert.Single(sender.Rows);
        Assert.Throws<ReleaseFailure>(() => flow.ReadCommand(message, Pin(Dispatch.Id, '9')));
        var changed = Install(Descriptor(Command with
        {
            Handler = Pin("handler", '9')
        }));
        Assert.Throws<ReleaseFailure>(() => changed.ReadCommand(message, Dispatch));
        var changedInput = ((WorkflowDataContract<string>)Binding.Contract.Input).Capture("80");
        var changedWait = _intent.Wait with
        {
            Target = _intent.Wait.Target with
            {
                InputDigest = changedInput.Digest
            }
        };
        var otherAmount = Install(intent: new LocalEntryIntent(changedWait, changedInput.ToArray()));
        Assert.Throws<ReleaseFailure>(() => otherAmount.ReadCommand(message, Dispatch));
        foreach (var other in Changes(message))
        {
            Assert.Throws<ReleaseFailure>(() => flow.ReadCommand(other, Dispatch));
        }
    }

    /// <summary>Refuses altered result evidence and a self-consistent foreign authority for the same target.</summary>
    /// <returns>Completion after all mismatched deliveries are rejected.</returns>
    [Fact]
    public async Task RequiresExactHistoricalAssociation()
    {
        var flow = Install();
        var owner = new Capture(Replies.Id);
        await flow.StageResultAsync(owner, Guid.NewGuid(), new("reserved", Reader, "approved"));
        var message = Assert.Single(owner.Rows);
        var source = Source(_intent.Wait);
        foreach (var changed in Changes(message))
        {
            await Assert.ThrowsAsync<ReleaseFailure>(() => flow.VerifyResultAsync(changed, Authority(source)));
        }
        var wrong = Source(_intent.Wait with
        {
            Producer = "elsewhere"
        });
        var refusal = await Assert.ThrowsAsync<ReleaseFailure>(() => flow.VerifyResultAsync(message, Authority(wrong)));
        Assert.Equal("admission-forbidden", refusal.Code);
        await Assert.ThrowsAsync<ReleaseFailure>(() =>
            Install(replies: Pin(Replies.Id, '6')).VerifyResultAsync(message, Authority(source)));
    }

    private static IEnumerable<DurableMessage> Changes(DurableMessage message)
    {
        yield return new("other@2", message.Id, message.Correlation, message.Cause, message.Body);
        yield return new(message.Contract, Guid.NewGuid(), message.Correlation, message.Cause, message.Body);
        yield return new(message.Contract, message.Id, "other", message.Cause, message.Body);
        yield return new(message.Contract, message.Id, message.Correlation, "other", message.Body);
        yield return new(message.Contract, message.Id, message.Correlation, message.Cause, "{}"u8.ToArray());
        yield return new(message.Contract, message.Id, message.Correlation, message.Cause,
            message.Body.ToArray().Append((byte)' ').ToArray());
    }

    private sealed class Capture(string unit) : IEnlistedOutbox
    {
        /// <summary>Names the trusted transaction owner.</summary>
        public string Unit => unit;

        /// <summary>Records only staged application messages.</summary>
        internal List<DurableMessage> Rows { get; } = [];

        /// <summary>Captures the staged payload without simulating a commit.</summary>
        /// <param name="message">Original application message.</param>
        /// <param name="cancellationToken">Staging cancellation.</param>
        /// <returns>Immediate completion after capture.</returns>
        public Task StageAsync(DurableMessage message, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Rows.Add(message);
            return Task.CompletedTask;
        }
    }
}

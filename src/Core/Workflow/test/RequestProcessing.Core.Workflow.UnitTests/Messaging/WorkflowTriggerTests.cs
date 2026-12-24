using System.Text;
using System.Text.Json;
using RequestProcessing.Core.Messaging;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Messaging;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.UnitTests.Admissions;
using RequestProcessing.Core.Workflow.UnitTests.Ingress;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Ingress.IngressFixtures;

namespace RequestProcessing.Core.Workflow.UnitTests.Messaging;

/// <summary>Exercises both sender contracts and authenticated delivery through the real admission coordinator.</summary>
public sealed class WorkflowTriggerTests
{
    private const string Unit = "editor.referrals";
    private static readonly WorkflowDataContract<string> Reader = WorkflowCaseTests.Input().Contract;
    private static readonly WorkflowStart<string> Request = new("private-subject", "review", "private-key", "private-input", "original");

    private sealed class Outbox : IEnlistedOutbox
    {
        /// <summary>Identifies the transaction currently bound to the sender.</summary>
        public string Unit { get; set; } = WorkflowTriggerTests.Unit;

        /// <summary>Retains only frames staged by the test sender.</summary>
        internal List<DurableMessage> Messages { get; } = [];

        /// <summary>Captures the sender's message without simulating delivery or commit.</summary>
        /// <param name="message">Detached logical message.</param>
        /// <param name="cancellationToken">Cancels staging.</param>
        /// <returns>Completion of capture.</returns>
        public Task StageAsync(DurableMessage message, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Messages.Add(message);
            return Task.CompletedTask;
        }
    }

    private static async Task<DurableMessage> Message(bool referral, WorkflowStart<string> request)
    {
        var outbox = new Outbox();
        var sender = new WorkflowTriggers<string>(outbox, Unit, Reader);
        var id = Guid.NewGuid();
        if (referral)
        {
            await sender.StageReferralAsync(id, "event", request.Correlation!, request.Subject, request.Key, request.Input);
        }
        else
        {
            await sender.StageStartAsync(id, "event", request);
        }
        var frame = Assert.Single(outbox.Messages);
        Assert.Equal(id, frame.Id);
        Assert.Equal("event", frame.Cause);
        Assert.Equal(request.Correlation, frame.Correlation);
        return frame;
    }

    private static WorkflowTriggerReceiver<string> Bind(IngressFixtures host, DurableMessage frame,
        Action<IngressObservation>? observe = null)
    {
        host.Identity = host.Identity with
        {
            Cause = frame.Id.ToString("N"),
            CauseScope = host.Identity.Scope
        };
        var assigned = host.Identity;
        return new(host.Client, host, Scopes, Reader, "review",
            (principal, id) => principal == assigned && id == frame.Id ? frame : null, observe);
    }

    /// <summary>Checks the two wire shapes, the installed mapping and the stable original acceptance on transport replay.</summary>
    /// <param name="referral">Whether the subject is mapped from a referral.</param>
    /// <returns>Completion after replay, a new logical alias and contradictory reuse.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdmissionRetainsTheFirstKeyInputAndOrigin(bool referral)
    {
        var host = await Create();
        var frame = await Message(referral, Request);
        Assert.Equal(referral ? "workflow.referral@1" : "workflow.start@1", frame.Contract);
        using var body = JsonDocument.Parse(frame.Body);
        var fields = body.RootElement;
        Assert.Equal(referral ? 3 : 4, fields.EnumerateObject().Count());
        Assert.Equal(Request.Subject, fields.GetProperty(referral ? "referralId" : "subject").GetString());
        Assert.Equal(Request.Key, fields.GetProperty("key").GetString());
        Assert.Equal(Reader.Capture(Request.Input).ToArray(), fields.GetProperty("input").GetBytesFromBase64());
        Assert.Equal(!referral, fields.TryGetProperty("purpose", out _));

        var receiver = Bind(host, frame);
        var receipt = await receiver.ReceiveAsync(frame);
        host.Closed = true;
        Assert.Equal(receipt, await receiver.ReceiveAsync(frame));
        var alias = await Message(referral, Request with
        {
            Key = "alias",
            Correlation = "later"
        });
        Assert.Equal(receipt, await Bind(host, alias).ReceiveAsync(alias));
        var changed = await Message(referral, Request with
        {
            Input = "different"
        });
        await Deny(() => Bind(host, changed).ReceiveAsync(changed), "command-conflict");
        var crossed = await Message(referral, Request with
        {
            Subject = "another"
        });
        await Deny(() => Bind(host, crossed).ReceiveAsync(crossed), "command-conflict");
        var origin = Assert.Single(host.Winners).Value;
        Assert.Equal(frame.Id.ToString("N"), origin.Cause);
        Assert.Equal(frame.Correlation, origin.Correlation);
        var row = await host.Client.FindAsync(receipt.RunId);
        Assert.Equal(Request.Purpose, row!.Purpose);
        Assert.Equal(Request.Subject, row.Identity.Subject);
        Assert.Equal(Request.Input, row.ReadInput(Reader).Read());
    }

    /// <summary>Rejects a new business intent under an authenticated logical ID even when both admission keys change.</summary>
    /// <param name="referral">Exercises either the command or the approved event mapping.</param>
    /// <returns>Completion after a cold replay, with the sole original receipt unchanged.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeliveryIdentityCannotBeReassignedToFreshBusinessKeys(bool referral)
    {
        var host = await Create();
        var original = await Message(referral, Request);
        var another = await Message(referral, Request with
        {
            Subject = "private-other",
            Key = "private-new",
            Input = "private-replacement"
        });
        var changed = new DurableMessage(original.Contract, original.Id, original.Correlation, original.Cause, another.Body);
        var first = Bind(host, original);
        await Deny(() => first.ReceiveAsync(changed), "command-conflict");
        Assert.Empty(host.Calls);
        var receipt = await first.ReceiveAsync(original);
        var prior = host.Calls.Count;
        var events = new List<IngressObservation>();
        foreach (var unassigned in new DurableMessage?[] { null, another })
        {
            var missing = new WorkflowTriggerReceiver<string>(host.Client, host, Scopes, Reader, "review",
                (_, _) => unassigned);
            await Deny(() => missing.ReceiveAsync(original));
        }
        var restarted = Bind(host, original, events.Add);
        await Deny(() => restarted.ReceiveAsync(changed), "command-conflict");
        await Deny(() => restarted.ReceiveAsync(new(original.Contract, original.Id, "altered", original.Cause, original.Body)),
            "command-conflict");
        await Deny(() => restarted.ReceiveAsync(new(original.Contract, original.Id, original.Correlation, "altered", original.Body)),
            "command-conflict");
        Assert.Equal(prior, host.Calls.Count);
        Assert.Equal("command-conflict", events.Last().Code);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(events));
        Assert.Equal(receipt, await restarted.ReceiveAsync(original));
        Assert.Single(host.Winners);
    }

    /// <summary>Rejects attempts to supply reserved, extra, duplicated or stale fields before directory access.</summary>
    /// <returns>Completion after exercising malformed frames and an incompatible reader.</returns>
    [Fact]
    public async Task OnlyTheExactInstalledReferralIsAccepted()
    {
        var host = await Create();
        var frame = await Message(true, Request);
        var receiver = Bind(host, frame);
        var wire = Encoding.UTF8.GetString(frame.Body.Span);
        Task Reject(string body, string contract = "workflow.referral@1") =>
            Deny(() => receiver.ReceiveAsync(new(contract, frame.Id, frame.Correlation, frame.Cause,
                Encoding.UTF8.GetBytes(body))), "invalid-ingress");
        foreach (var field in new[] { "key", "purpose", "tenant", "scope", "owner", "actor", "producer",
            "cause", "correlation", "deployment", "route" })
        {
            await Reject("{\"" + field + "\":\"override\"," + wire[1..]);
        }
        await Reject(wire, "workflow.referral@2");
        await Reject(wire, "workflow.start@1");
        await Reject("[]");
        await Reject(wire.Replace("private-key", "\\uD800"));
        await Reject("{");
        await Reject(wire.Replace("\"input\":\"", "\"input\":\"!"));
        var wrong = new WorkflowDataContract<string>("entry", 2, WorkflowDataRole.Start,
            [new WorkflowField("value", WorkflowFieldType.String)], value => new Dictionary<string, object?> { ["value"] = value },
            fields => (string)fields["value"]!);
        await Deny(() => new WorkflowTriggerReceiver<string>(host.Client, host, Scopes, wrong, "review", (_, _) => frame)
            .ReceiveAsync(frame), "invalid-ingress");
        Assert.Empty(host.Calls);
        Assert.Empty(host.Winners);
    }

    /// <summary>Rejects unsupported versions and invalid correlation syntax before any host-controlled decoding.</summary>
    /// <returns>Completion after verifying early refusal without evaluating trust or typed readers.</returns>
    [Fact]
    public async Task UnsupportedMetadataCannotReachTheHost()
    {
        var host = await Create();
        var frame = await Message(false, Request);
        var receiver = Bind(host, frame);
        host.AllowCorrelation = false;
        await Deny(() => receiver.ReceiveAsync(new("workflow.start@2", frame.Id, frame.Correlation, frame.Cause, frame.Body)),
            "invalid-ingress");
        await Deny(() => receiver.ReceiveAsync(new(frame.Contract, frame.Id, "A:invalid", frame.Cause, frame.Body)),
            "invalid-ingress");
        Assert.Empty(host.Calls);
    }

    /// <summary>Requires an independently granted endpoint, approved correlation and causal binding on every delivery.</summary>
    /// <returns>Completion after the original and repeat delivery checks.</returns>
    [Fact]
    public async Task EvenTheOriginalReceiptRequiresLivePermission()
    {
        var host = await Create();
        var frame = await Message(false, Request);
        var receiver = Bind(host, frame);
        var original = host.Identity;
        foreach (var accepted in new[] { false, true })
        {
            if (accepted)
            {
                await receiver.ReceiveAsync(frame);
            }
            foreach (var invalid in new[]
            {
                original with { Cause = null, CauseScope = null },
                original with { Cause = Guid.NewGuid().ToString("N") },
                original with { CauseScope = new("test", "west") },
                original with { Tenant = "tenantB" }
            })
            {
                host.Identity = invalid;
                await Deny(() => receiver.ReceiveAsync(frame));
            }
            host.Identity = original;
            host.AllowCorrelation = false;
            await Deny(() => receiver.ReceiveAsync(frame));
            host.AllowCorrelation = true;
            host.Revoked = true;
            await Deny(() => receiver.ReceiveAsync(frame));
            host.Revoked = false;
            Assert.Equal(accepted ? 1 : 0, host.Winners.Count);
        }
    }

    /// <summary>Preserves the committed result through acknowledgement loss and isolates a throwing observer.</summary>
    /// <returns>Completion after the independently authenticated replay.</returns>
    [Fact]
    public async Task LostAcknowledgementRecoversOneAdmissionWithRedactedDiagnostics()
    {
        var host = await Create();
        var frame = await Message(true, Request);
        var observations = new List<IngressObservation>();
        var receiver = Bind(host, frame, entry =>
        {
            observations.Add(entry);
            throw new InvalidOperationException(Request.Input);
        });
        host.Pause = phase => phase == "committed" ? throw new IOException(Request.Subject) : Task.CompletedTask;
        await Deny(() => receiver.ReceiveAsync(frame), "ingress-unavailable");
        host.Closed = true;
        var receipt = await receiver.ReceiveAsync(frame);
        Assert.Equal(receipt.RunId, Assert.Single(host.Winners).Key);
        Assert.Equal(new[] { "pending", "ingress-unavailable", "pending", "completed" }, observations.Select(x => x.Code));
        Assert.NotEqual(observations[0].ObservationId, observations[2].ObservationId);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(observations));
    }

    /// <summary>Refuses misbound units, absent correlations, incompatible schemas and cancellation before staging.</summary>
    /// <returns>Completion with no staged messages.</returns>
    [Fact]
    public async Task AChangedOwnerUnitCannotStage()
    {
        var outbox = new Outbox();
        Assert.Throws<ReleaseFailure>(() => new WorkflowTriggers<string>(outbox, "other", Reader));
        Assert.Throws<ArgumentException>(() => new WorkflowTriggers<string>(outbox, Unit,
            WorkflowCaseTests.Input(WorkflowDataRole.OperationInput).Contract));
        var sender = new WorkflowTriggers<string>(outbox, Unit, Reader);
        var id = Guid.NewGuid();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sender.StageStartAsync(id, "event", Request, new CancellationToken(true)));
        await Deny(() => sender.StageStartAsync(id, "event", Request with { Correlation = null }), "invalid-ingress");
        outbox.Unit = "other";
        await Deny(() => sender.StageStartAsync(id, "event", Request), "invalid-transaction");
        Assert.Empty(outbox.Messages);
    }
}

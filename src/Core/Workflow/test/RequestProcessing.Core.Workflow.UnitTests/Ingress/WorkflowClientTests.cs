using System.Text;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.UnitTests.Admissions;
using RequestProcessing.Core.Workflow.UnitTests.Signals;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Ingress.IngressFixtures;

namespace RequestProcessing.Core.Workflow.UnitTests.Ingress;

/// <summary>Exercises the public embedded clients through the original authenticated coordinators.</summary>
public sealed class WorkflowClientTests
{
    private static readonly WorkflowStart<string> Request = new("42", "review", "k", "one", "original");

    private static WorkflowClient<string> Client(IngressFixtures host) => new(host.Open(), WorkflowCaseTests.Input().Contract);

    /// <summary>Preserves original admission, historical input, command conflicts and public evidence across both APIs.</summary>
    /// <returns>Completion after a single committed start and authorized reads.</returns>
    [Fact]
    public async Task TypedStartSharesTheOriginalReceiptAndHidesPrivateDetails()
    {
        var host = await Create();
        var client = Client(host);
        var receipt = await client.StartAsync(Request);
        host.Closed = true;
        Assert.Equal(receipt, await host.Submit());
        Assert.Equal(receipt, await client.StartAsync(Request with
        {
            Key = "alias",
            Correlation = "retry"
        }));
        await Deny(() => client.StartAsync(Request with { Input = "changed" }), "command-conflict");
        Assert.Equal("original", Assert.Single(host.Winners).Value.Correlation);
        var row = await host.Open().ReadRunAsync(Run(receipt.RunId));
        Assert.Equal(WorkflowCaseTests.Input().Digest, row!.ReadInput(WorkflowCaseTests.Input().Contract).Digest);

        var view = new WorkflowInspection(receipt.RunId, receipt.AcceptedUtc, "review");
        Assert.Equal(view, await client.InspectAsync(receipt.RunId));
        Assert.Equal(view, await client.InspectCaseAsync("42", "review"));
        Assert.Equal(new[] { "AcceptedUtc", "Purpose", "RunId" },
            JsonSerializer.SerializeToElement(view).EnumerateObject().Select(p => p.Name).Order());
        Assert.Null(await client.InspectCaseAsync("missing", "review"));
        Assert.Null(await client.InspectAsync(Guid.NewGuid()));
        Assert.Equal(nameof(WorkflowStart<string>), Request.ToString());
    }

    /// <summary>Checks separate read grants, mismatched principals, revocation during lookup and retry authorization.</summary>
    /// <returns>Completion after testing each action against a real prior admission.</returns>
    [Fact]
    public async Task ReadsAndReplayAlwaysRequireTheMatchingLiveGrant()
    {
        var host = await Create();
        var client = Client(host);
        var receipt = await client.StartAsync(Request);
        host.Allowed = [AdmissionAction.ReadCase];
        Assert.NotNull(await client.InspectCaseAsync("42", "review"));
        await Deny(() => client.InspectAsync(receipt.RunId));
        await Deny(() => client.StartAsync(Request));
        host.Allowed = [AdmissionAction.ReadRun];
        Assert.NotNull(await client.InspectAsync(receipt.RunId));
        await Deny(() => client.InspectCaseAsync("42", "review"));
        host.GrantActor = "other";
        await Deny(() => client.InspectAsync(receipt.RunId));
        host.GrantActor = null;
        host.Pause = stage =>
        {
            host.Revoked = stage == "run";
            return Task.CompletedTask;
        };
        await Deny(() => client.InspectAsync(receipt.RunId));
    }

    /// <summary>Reauthenticates the scope per call and conceals runs from a sibling allocation.</summary>
    /// <returns>Completion after the same request produces two isolated public identifiers.</returns>
    [Fact]
    public async Task TheSameKeysRemainIndependentAcrossTenants()
    {
        var host = await Create();
        var client = Client(host);
        var east = await client.StartAsync(Request);
        host.Identity = host.Identity with
        {
            Tenant = "tenantB"
        };
        await Deny(() => client.StartAsync(Request));
        await Deny(() => client.InspectAsync(east.RunId));
        host.Identity = host.Identity with
        {
            Scope = new("test", "west")
        };
        await host.Activate();
        Assert.Null(await client.InspectAsync(east.RunId));
        Assert.Null(await client.InspectCaseAsync("42", "review"));
        var west = await client.StartAsync(Request);
        Assert.NotEqual(east.RunId, west.RunId);
        Assert.Equal(west.RunId, (await client.InspectCaseAsync("42", "review"))!.RunId);
    }

    /// <summary>Rejects invalid UTF-16, excessive controls, malformed typed data and a wrong installed Start role.</summary>
    /// <returns>Completion without consulting a case, route or permission service.</returns>
    [Fact]
    public async Task InvalidStartControlsAndInputFailBeforeEffects()
    {
        var host = new IngressFixtures();
        var client = Client(host);
        Assert.Throws<ArgumentException>(() =>
            new WorkflowClient<string>(host.Open(), WorkflowCaseTests.Input(WorkflowDataRole.Signal).Contract));
        foreach (var invalid in new[]
        {
            Request with { Subject = "prefix\ud800" }, Request with { Subject = new string('é', 65) },
            Request with { Key = "bad\udfff" }, Request with { Key = new string('k', 4097) },
            Request with { Purpose = "review\ud800" }, Request with { Purpose = "finance/reserve" },
            Request with { Correlation = "bad value" }, Request with { Correlation = new string('c', 65) },
            Request with { Input = "\ud800" }, Request with { Input = new string('x', 4097) }
        })
        {
            await Deny(() => client.StartAsync(invalid), "invalid-ingress");
        }
        await Deny(() => client.InspectCaseAsync("\udfff", "review"), "invalid-ingress");
        await Deny(() => client.InspectCaseAsync("42", "review\n"), "invalid-ingress");
        host.AllowCorrelation = false;
        await Deny(() => client.StartAsync(Request));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.StartAsync(Request, new(true)));
        Assert.Empty(host.Calls);
    }

    private static WorkflowDataContract<string> Schema(int version = 1) => new("answer", version, WorkflowDataRole.OperationResult,
        [new WorkflowField("value", WorkflowFieldType.String)], value => new Dictionary<string, object?> { ["value"] = value },
        fields => (string)fields["value"]!);

    private static WorkflowSignal<string> Reply(IngressFixtures host)
    {
        var id = host.Identity;
        var schema = Schema();
        var target = new ReplyTarget(Guid.NewGuid(), $"start/{Guid.NewGuid():N}", "op", "key", new string('a', 64),
            new("group", 1), new("article", 1, new string('b', 64)), 1);
        host.History = [new("protected", id.Scope, id.Tenant, id.Owner, id.Producer, target, "original", null,
            "submit", new(schema.Id, schema.Version, schema.Digest), schema)];
        return new("protected", "m1", new("submit", schema, "private"), "original");
    }

    /// <summary>Accepts the exact terminal envelope and preserves prior acceptance and conflict semantics.</summary>
    /// <returns>Completion after checking the canonical body and absence of provider actions.</returns>
    [Fact]
    public async Task SignalsShareAuthenticatedAdmissionAndDoNotWakeTheProvider()
    {
        var host = new IngressFixtures();
        var store = new SignalProbe();
        var ingress = new DurableSignalIngress<string>(host, Scopes, host, store);
        var client = new WorkflowSignalClient<string>(ingress);
        var request = Reply(host);
        var receipt = await client.SignalAsync(request);
        Assert.Equal("parked", receipt.Disposition);
        var accepted = Assert.Single(store.Inputs);
        Assert.Equal("m1", accepted.MessageId);
        Assert.Equal(request.Result.Payload.ToArray(), Encoding.UTF8.GetBytes(accepted.CanonicalResult));
        Assert.Equal(receipt, await ingress.ReceiveAsync("""{"reference":"protected","messageId":"m1"}"""u8.ToArray(),
            request.Result.Payload.ToArray()));
        Assert.Equal(receipt, await client.SignalAsync(request with
        {
            MessageId = "alias"
        }));
        await Deny(() => client.SignalAsync(request with { Result = new("submit", Schema(), "changed") }), "signal-conflict");
        var count = store.Inputs.Count;
        host.Revoked = true;
        await Deny(() => client.SignalAsync(request));
        Assert.Equal(count, store.Inputs.Count);
        Assert.Empty(store.Calls);
        Assert.Equal(nameof(WorkflowSignal<string>), request.ToString());
    }

    /// <summary>Rejects invalid controls and substitution of the historic result, correlation or producer.</summary>
    /// <returns>Completion without storing a result or waking a provider.</returns>
    [Fact]
    public async Task SignalsRequireTheInstalledReaderAndProtectedAssociation()
    {
        var host = new IngressFixtures();
        var store = new SignalProbe();
        var client = new WorkflowSignalClient<string>(new(host, Scopes, host, store));
        var request = Reply(host);
        foreach (var invalid in new[]
        {
            request with { MessageId = "invalid id" }, request with { MessageId = new string('m', 65) },
            request with { Reference = "\ud800" }, request with { Reference = new string('é', 65) },
            request with { Correlation = "bad\ud800" }, request with { Result = null! }
        })
        {
            await Deny(() => client.SignalAsync(invalid), "invalid-ingress");
        }
        Assert.Empty(host.Calls);
        await Deny(() => client.SignalAsync(request with { Result = new("submit", Schema(2), "private") }), "invalid-ingress");
        await Deny(() => client.SignalAsync(request with { Result = new("revise", Schema(), "private") }));
        await Deny(() => client.SignalAsync(request with { Correlation = "unrelated" }));
        await Deny(() => client.SignalAsync(request with { Reference = "foreign" }));
        host.Identity = host.Identity with
        {
            Producer = "outsider"
        };
        await Deny(() => client.SignalAsync(request));
        Assert.Empty(store.Inputs);
        Assert.Empty(store.Calls);
    }
}

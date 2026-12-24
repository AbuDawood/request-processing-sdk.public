using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Releases;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Ingress.IngressFixtures;

namespace RequestProcessing.Core.Workflow.UnitTests.Ingress;

/// <summary>Checks callback authority and historical binding without mutating the operation.</summary>
public sealed class ReplyAuthorizationTests
{
    private static byte[] Control => """{"reference":"protected"}"""u8.ToArray();

    private static WorkflowDataContract<string> Reader(string id = "answer") => new(id, 1, WorkflowDataRole.OperationResult,
        [], _ => new Dictionary<string, object?>(), _ => "ok");

    private static ReplyAssociation<string> Original(IngressFixtures host)
    {
        var reader = Reader();
        var target = new ReplyTarget(Guid.NewGuid(), "visit1", "operation", "key", new string('a', 64),
            new("group", 1), new("service", 2, new string('b', 64)), 5);
        return new("protected", host.Identity.Scope, "tenantA", "editor", "source", target, "shared",
            null, "done", new(reader.Id, reader.Version, reader.Digest), reader);
    }

    private static byte[] Payload(string outcome = "done") => new OperationResult<string>(outcome, Reader(), "ok").Payload.ToArray();

    /// <summary>Matches a late callback to its prior visit without requiring trace or invoking any other port.</summary>
    /// <returns>Completion after checking the observed effects.</returns>
    [Fact]
    public async Task HistoricalMatchOnly()
    {
        var host = new IngressFixtures { Allowed = [AdmissionAction.Reply] };
        var original = Original(host);
        host.History = [original];
        var client = new ReplyAuthorization<string>(host, Scopes, host);
        var result = await client.VerifyAsync(Control, original.Target, Payload());
        Assert.Equal(new ReplyMatch(original.Target.Run, "visit1", "operation", "shared"), result);
        Assert.Equal(new[] { "Reply", "history", "Reply" }, host.Calls);
        await Deny(() => client.VerifyAsync(Control, original.Target with { Visit = "visit2" }, Payload()));
        await Deny(() => client.VerifyAsync(Control, Original(host).Target, Payload()));
        await Deny(() => client.VerifyAsync(Control, original.Target, Payload(), [new("correlation", "other")]));
        host.History = [original with { Cause = "sent" }];
        await Deny(() => client.VerifyAsync(Control, original.Target, Payload()));
        host.Identity = host.Identity with
        {
            Cause = "sent",
            CauseScope = original.Scope
        };
        Assert.Equal(result, await client.VerifyAsync(Control, original.Target, Payload(), [new("correlation", "shared")]));
        Assert.Empty(host.Winners);
        Assert.DoesNotContain("route", host.Calls);
    }

    /// <summary>Vary each claim and historical authority while keeping correlation identical.</summary>
    /// <returns>Completion after checking the observed effects.</returns>
    [Fact]
    public async Task EveryProtectedPinMustMatch()
    {
        var host = new IngressFixtures();
        var row = Original(host);
        var target = row.Target;
        host.History = [row];
        var client = new ReplyAuthorization<string>(host, Scopes, host);
        foreach (var altered in new[] { target with { Run = Guid.NewGuid() }, target with { Visit = "another" },
            target with { Operation = "other" }, target with { InputDigest = new string('d', 64) },
            target with { Key = "other" }, target with { OwnerRevision = 6 },
            target with { Placement = new("group", 2) }, target with { Placement = new("another", 1) },
            target with { Contract = new("service", 3, target.Contract.Digest) } })
        {
            await Deny(() => client.VerifyAsync(Control, altered, Payload()));
        }
        foreach (var malformed in new[] { row with { Reference = "wrong" }, row with { Scope = new("test", "west") },
            row with { Owner = "other" }, row with { Producer = "other" }, row with { Tenant = "different" },
            row with { Outcome = "" }, row with { Outcome = null! }, row with { Outcome = "rejected" },
            row with { Correlation = "" }, row with { Reader = null! }, row with { Reader = Reader("changed") },
            row with { ResultSchema = new("answer", 2, row.Reader.Digest) },
            row with { ResultSchema = new("answer", 1, new string('e', 64)) } })
        {
            host.History = [malformed];
            await Deny(() => client.VerifyAsync(Control, target, Payload()));
        }
        host.History = [row];
        await Deny(() => client.VerifyAsync(Control, target, Payload("stale")));
        await Deny(() => client.VerifyAsync(Control, target, "{}"u8.ToArray()), "invalid-ingress");
        var changed = new OperationResult<string>("done", Reader("changed"), "ok").Payload.ToArray();
        await Deny(() => client.VerifyAsync(Control, target, changed), "invalid-ingress");
        host.History = [row with { Reader = Reader("changed") }];
        await Deny(() => client.VerifyAsync(Control, target, changed));
        Assert.Empty(host.Winners);
    }

    /// <summary>Fails on ambiguity, unavailability and revoked reply permission before and after the lookup.</summary>
    /// <returns>Completion after checking the observed effects.</returns>
    [Fact]
    public async Task UnavailableOrStaleAuthority()
    {
        var host = new IngressFixtures();
        var row = Original(host);
        var client = new ReplyAuthorization<string>(host, Scopes, host);
        Task<ReplyMatch> Verify() => client.VerifyAsync(Control, row.Target, Payload());
        host.Swap = AdmissionAction.Submit;
        await Deny(Verify);
        Assert.DoesNotContain("history", host.Calls);
        host.Swap = null;
        await Deny(Verify);
        host.History = [row, row];
        await Deny(Verify);
        host.History = [row];
        host.Pause = _ => throw new IOException("secret");
        await Deny(Verify, "ingress-unavailable");
        host.Pause = async _ =>
        {
            await Task.Yield();
            host.Revoked = true;
        };
        await Deny(Verify);
        host.Calls.Clear();
        await Deny(Verify);
        Assert.DoesNotContain("history", host.Calls);
    }
}

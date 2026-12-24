using System.Text;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.UnitTests.Admissions;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Ingress.IngressFixtures;

namespace RequestProcessing.Core.Workflow.UnitTests.Ingress;

/// <summary>Exercises the strict control envelope before any business lookup.</summary>
public sealed class WorkflowIngressTests
{
    /// <summary>Rejects forged and ambiguous fields, including escaped duplicates and merged sources.</summary>
    /// <returns>Completion after checking the observed effects.</returns>
    [Fact]
    public async Task MalformedControlNeverReachesTheHost()
    {
        var host = new IngressFixtures();
        var ingress = host.Open();
        var input = WorkflowCaseTests.Input();
        var prefix = """{"subject":"42","purpose":"review","key":"k",""";
        foreach (var field in new[] { "subject", "Subject", "subjec\\u0074", "scope", "tenant", "owner", "producer",
            "actor", "permissionRevision", "destination", "route", "placement", "provider", "release", "node", "cause",
            "authority", "workload", "coordinate", "unknown", "trace", "baggage" })
        {
            var bytes = Encoding.UTF8.GetBytes(prefix + "\"" + field + "\":\"42\"}");
            await Deny(() => ingress.SubmitAsync(bytes, input), "invalid-ingress");
        }
        foreach (var raw in new[] { "[]", "null", "{}", "{", prefix + "\"correlation\":{\"scope\":\"x\"}}",
            prefix + "\"correlation\":[\"x\"]}", prefix + "\"correlation\":\"A\",\"correlation\":\"A\"}",
            prefix + "\"correlation\":\"\\u0000\"}", prefix + "\"traceparent\":\"bad\"}" })
        {
            await Deny(() => ingress.SubmitAsync(Encoding.UTF8.GetBytes(raw), input), "invalid-ingress");
        }
        await Deny(() => ingress.SubmitAsync(Case, input), "invalid-ingress");
        await Deny(() => ingress.SubmitAsync(new byte[] { 0xff }, input), "invalid-ingress");
        await Deny(() => ingress.SubmitAsync(Start, input, [new("correlation", "A"), new("correlation", "A")]), "invalid-ingress");
        var mixed = Encoding.UTF8.GetBytes(prefix + "\"correlation\":\"A\"}");
        await Deny(() => ingress.SubmitAsync(mixed, input, [new("correlation", "A")]), "invalid-ingress");
        await Deny(() => ingress.SubmitAsync(Start, input, [new("Correlation", "A")]), "invalid-ingress");
        await Deny(() => ingress.ReadCaseAsync(Start), "invalid-ingress");
        await Deny(() => ingress.ReadRunAsync(Case), "invalid-ingress");
        Assert.Empty(host.Calls);
    }

    /// <summary>Checks the 4 KiB control limit, opaque identity bounds and approved diagnostic syntax.</summary>
    /// <returns>Completion after checking the observed effects.</returns>
    [Fact]
    public async Task BoundsAndTrust()
    {
        var host = await Create();
        var input = WorkflowCaseTests.Input();
        var client = host.Open();
        var padded = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Start).PadRight(4096));
        await Deny(() => client.SubmitAsync(padded.Append((byte)32).ToArray(), input), "invalid-ingress");
        await Deny(() => client.SubmitAsync(padded, input, [new("correlation", "A")]), "invalid-ingress");
        foreach (var value in new[] { "", "id,other", "x\n", "_test", "é", new string('x', 65) })
        {
            await Deny(() => host.Submit(value), "invalid-ingress");
        }
        host.AllowCorrelation = false;
        await Deny(() => host.Submit("ok"));
        host.AllowCorrelation = true;
        Assert.Empty(host.Calls);
        var first = await client.SubmitAsync(padded, input);
        var valid = new string('x', 64);
        Assert.Equal(first, await client.SubmitAsync(Start, input, [new("correlation", valid),
            new("traceparent", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01")]));
        byte[] Key(int size) => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Start).Replace("\"k\"", "\"" + new string('x', size) + "\""));
        Assert.Equal(first, await client.SubmitAsync(Key(128), input));
        await Deny(() => client.SubmitAsync(Key(129), input), "invalid-ingress");
    }

    /// <summary>Fails closed for ambiguous allocations, missing credentials, wrong scope or unverified cause.</summary>
    /// <returns>Completion after checking the observed effects.</returns>
    [Fact]
    public async Task OnlyAuthenticatedCoordinates()
    {
        var host = new IngressFixtures();
        var id = host.Identity;
        Assert.Throws<ArgumentException>(() => new IngressScopes([(id.Scope, "a"), (id.Scope, "b")]));
        Assert.Throws<ArgumentException>(() => new IngressScopes([]));
        foreach (var invalid in new[] { null, id with { Scope = new("test", "unknown") }, id with { Tenant = "tenantB" },
            id with { Revision = 0 }, id with { Cause = "parent" }, id with { CauseScope = id.Scope },
            id with { Cause = "P", CauseScope = new("test", "west") } })
        {
            host.Identity = invalid!;
            await Deny(() => host.Submit());
        }
        foreach (var invalid in new[] { id with { Actor = "" }, id with { Owner = "two owners" },
            id with { Producer = "A,B" }, id with { SubjectNamespace = " " } })
        {
            host.Identity = invalid;
            await Deny(() => host.Submit(), "invalid-ingress");
        }
        Assert.Empty(host.Calls);
    }

    /// <summary>Keeps two tenants independent in one directory with identical producer keys.</summary>
    /// <returns>Completion after checking the observed effects.</returns>
    [Fact]
    public async Task SameKeysInTwoScopes()
    {
        var host = await Create();
        var east = host.Identity;
        var a = await host.Submit();
        var input = WorkflowCaseTests.Input().Contract.Capture("west");
        host.Identity = east with
        {
            Scope = new("test", "west"),
            Tenant = "tenantB"
        };
        await host.Activate();
        var b = await host.Open().SubmitAsync(Start, input);
        Assert.NotEqual(a.RunId, b.RunId);
        Assert.Equal("west", (await host.Open().ReadCaseAsync(Case))!.ReadInput(input.Contract).Read());
        Assert.Null(await host.Open().ReadRunAsync(Run(a.RunId)));
        host.Identity = east;
        Assert.Equal("one", (await host.Open().ReadCaseAsync(Case))!.ReadInput(input.Contract).Read());
        Assert.Null(await host.Open().ReadRunAsync(Run(b.RunId)));
        Assert.Equal(a, await host.Submit());
        Assert.Equal(2, host.Winners.Count);
    }
}

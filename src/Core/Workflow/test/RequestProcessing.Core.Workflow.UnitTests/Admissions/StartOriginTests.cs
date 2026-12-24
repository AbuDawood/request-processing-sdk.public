using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.UnitTests.Ingress;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Ingress.IngressFixtures;

namespace RequestProcessing.Core.Workflow.UnitTests.Admissions;

/// <summary>Checks provenance independently of admission identity and durable recovery.</summary>
public sealed class StartOriginTests
{
    /// <summary>Verifies the candidate at the real commit port before and after stale selection.</summary>
    /// <returns>Completion after checking the observed effects.</returns>
    [Fact]
    public async Task OriginSurvivesInternalRetry()
    {
        var host = await Create();
        host.Identity = host.Identity with
        {
            Cause = "upstream",
            CauseScope = host.Identity.Scope
        };
        host.Pause = phase => phase == "commit" && host.Candidates.Count == 1
            ? throw new ReleaseFailure("stale-selection") : Task.CompletedTask;
        var receipt = await host.Submit("approved");
        var origin = host.Winners[receipt.RunId];
        Assert.Equal(2, host.Candidates.Count);
        Assert.All(host.Candidates, proposal =>
        {
            Assert.Same(origin, proposal.Origin);
            Assert.Equal(host.Candidates.First().Selection.Guard, proposal.Selection.Guard);
        });
        Assert.Equal("approved", origin.Correlation);
        Assert.Equal("upstream", origin.Cause);
        Assert.NotEqual(Guid.Empty, origin.Occurrence);
        Assert.NotEqual(receipt.RunId, origin.Occurrence);
        Assert.Equal(new AdmissionAccess(host.Identity.Scope, "editor", "alice", "source", 7,
            AdmissionAction.Submit, "tenantA", "articles"), origin.Submitter);
        Assert.Equal(receipt, await host.Submit("later"));
        var alias = """{"subject":"42","purpose":"review","key":"alias","correlation":"later"}"""u8.ToArray();
        Assert.Equal(receipt, await host.Open().SubmitAsync(alias, WorkflowCaseTests.Input()));
        Assert.Contains("alias", host.Calls);
        var changed = WorkflowCaseTests.Input().Contract.Capture("changed");
        await Deny(() => host.Open().SubmitAsync(Start, changed), "command-conflict");
        Assert.Same(origin, Assert.Single(host.Winners).Value);
        var second = """{"subject":"43","purpose":"review","key":"other","correlation":"approved"}"""u8.ToArray();
        var next = await host.Open().SubmitAsync(second, WorkflowCaseTests.Input());
        Assert.Equal(origin.Correlation, host.Winners[next.RunId].Correlation);
        Assert.NotEqual(origin.Occurrence, host.Winners[next.RunId].Occurrence);
        Assert.Equal(host.Candidates.First().Selection.Guard, host.Candidates.Last().Selection.Guard);
    }

    /// <summary>Forces competing candidates to arrive before allowing one to commit and drop its acknowledgement.</summary>
    /// <returns>Completion after checking the observed effects.</returns>
    [Fact]
    public async Task WinnerNeverReplaced()
    {
        var host = await Create();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Pause = async phase =>
        {
            if (phase == "commit" && host.Candidates.Count == 1)
            {
                arrived.SetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            if (phase == "committed")
            {
                throw new ReleaseFailure("commit-uncertain");
            }
        };
        var loser = host.Submit("delayed");
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var winner = await host.Submit("first");
        release.SetResult();
        Assert.Equal(winner, await loser);
        Assert.Equal(2, host.Candidates.Count);
        Assert.Equal("first", Assert.Single(host.Winners).Value.Correlation);
        Assert.Equal(2, host.Candidates.Select(x => x.Origin.Occurrence).Distinct().Count());
    }

    /// <summary>Revocation stops retries even when a directory reports stale placement.</summary>
    /// <returns>Completion after checking the observed effects.</returns>
    [Fact]
    public async Task ReauthorizeBeforeReconciliation()
    {
        var host = await Create();
        host.Pause = phase =>
        {
            if (phase == "commit")
            {
                host.Revoked = true;
                throw new ReleaseFailure("stale-placement");
            }
            return Task.CompletedTask;
        };
        await Deny(() => host.Submit());
        var proposal = Assert.Single(host.Candidates);
        Assert.True(Guid.TryParseExact(proposal.Origin.Correlation, "N", out var generated));
        Assert.NotEqual(proposal.Origin.Occurrence, generated);
        Assert.Null(proposal.Origin.Cause);
        Assert.Empty(host.Winners);
        Assert.Single(host.Calls, c => c == "lookup");
    }
}

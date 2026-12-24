using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.IntegrationTests.Embedded;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using Xunit;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Recovery;

/// <summary>Exercises the public provider boundary with independently installed typed graphs and no live SQL.</summary>
public sealed class WorkflowCoreProviderTests
{
    /// <summary>Checks deployment reproducibility across hosts and rejects a substituted executable on both ports.</summary>
    /// <returns>Completion after every rejected path remains offline.</returns>
    [Fact]
    public async Task DeploymentMismatchNeverReachesPersistence()
    {
        var hosted = ClientHost.Create(true);
        var plan = hosted.Plan;
        var pin = WorkflowCoreProvider.DeploymentFor(plan);
        Assert.Equal(pin, WorkflowCoreProvider.DeploymentFor(ClientHost.Create(false).Plan));
        Assert.Equal(plan.Manifest.Reference, pin.Manifest);
        Assert.Equal(plan.Graph.Digest, pin.ReleaseDigest);
        Assert.Equal("workflow-core", pin.Provider);
        Assert.Equal(1, pin.ProviderVersion);
        int opens = 0;
        var provider = new WorkflowCoreProvider(plan, "isolated", () =>
        {
            Interlocked.Increment(ref opens);
            throw new InvalidOperationException("Unexpected storage request.");
        }, (_, _) => { });
        var start = Start(hosted);
        var executable = pin.Executable;
        foreach (var other in new[]
        {
            pin with { Provider = "other" }, pin with { ProviderVersion = pin.ProviderVersion + 1 },
            pin with { Target = new(pin.Target.Id, pin.Target.Version + 1) },
            pin with { ReleaseDigest = new string('b', 64) },
            pin with { Executable = new(executable.Id, "0" + executable.Version, executable.Digest) },
            pin with { Executable = new("foreign", executable.Version, executable.Digest) },
            pin with { Executable = new(executable.Id, executable.Version, new string('a', 64)) }
        })
        {
            var changed = start with
            {
                Deployment = other
            };
            var delivery = Signal(hosted) with
            {
                Deployment = other
            };
            await RejectAsync("executable-mismatch", () => provider.PrepareAsync(changed, default));
            await RejectAsync("executable-mismatch", () => provider.StartAsync(changed, default));
            await RejectAsync("executable-mismatch", () => provider.ObserveAsync(changed, default));
            await RejectAsync("executable-mismatch", () => provider.ObserveAsync(delivery, default));
            await RejectAsync("executable-mismatch", () => provider.WakeAsync(delivery, default));
        }
        Assert.Equal(0, opens);
    }

    /// <summary>Requires the exact historical run, visit and authorized operation before every signal access.</summary>
    /// <returns>Completion when crossed identities and an unsupported transition have failed.</returns>
    [Fact]
    public async Task CrossedEvidenceCannotPumpTheHost()
    {
        var hosted = ClientHost.Create(false);
        var provider = Offline(hosted);
        var start = Start(hosted);
        await RejectAsync("invalid-reference", () => provider.StartAsync(start with { Reference = "wrong" }, default));
        await RejectAsync("invalid-reference", () => provider.PrepareAsync(start with { RunId = Guid.Empty }, default));
        var signal = Signal(hosted);
        foreach (var changed in new[]
        {
            signal with { RunId = Guid.NewGuid() }, signal with { VisitId = new string('d', 64) },
            signal with { Operation = new string('f', 64) }, signal with { InputDigest = "invalid" },
            signal with { Signal = "other" }, signal with { State = "other" }, signal with { Ordinal = 2 }
        })
        {
            await RejectAsync("invalid-checkpoint", () => provider.ObserveAsync(changed, default));
            await RejectAsync("invalid-checkpoint", () => provider.WakeAsync(changed, default));
        }
    }

    /// <summary>Distinguishes caller cancellation from unavailable persistence while redacting provider details.</summary>
    /// <returns>Completion after both ports report only their public failure contracts.</returns>
    [Fact]
    public async Task CancellationAndUnavailableStorageRemainDistinct()
    {
        var hosted = ClientHost.Create(false);
        var provider = Offline(hosted);
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.PrepareAsync(Start(hosted), cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.WakeAsync(Signal(hosted), cancelled));
        await RejectAsync("provider-unavailable", () => provider.PrepareAsync(Start(hosted), default));
        await RejectAsync("provider-unavailable", () => provider.ObserveAsync(Signal(hosted), default));
    }

    private static WorkflowCoreProvider Offline(ClientHost hosted) =>
        new(hosted.Plan, "isolated", () => throw new InvalidOperationException("sensitive"), (_, _) => { });

    private static StartRequest Start(ClientHost hosted) =>
        new(Guid.NewGuid(), new string('a', 32), WorkflowCoreProvider.DeploymentFor(hosted.Plan), hosted.Plan.Graph,
            new string('b', 64), new StartContext("first", Guid.NewGuid(), null, null, null), Guid.NewGuid());

    private static SignalRequest Signal(ClientHost hosted)
    {
        var start = Start(hosted);
        var visit = new string('c', 64);
        var plan = hosted.Plan;
        var operation = LocalEntryIntent.OperationId(plan.Manifest.Reference.Scope, start.RunId, visit,
            plan.RequestState, plan.Descriptor);
        return new(start.RunId, start.Reference, start.Deployment, 1, visit, plan.RequestState, plan.Outcome,
            operation, "first", "result", Guid.NewGuid(), new string('e', 64));
    }

    private static async Task RejectAsync(string code, Func<Task> action)
    {
        var failure = await Assert.ThrowsAsync<ReleaseFailure>(action);
        Assert.Equal(code, failure.Code);
        Assert.DoesNotContain("sensitive", failure.ToString());
    }
}

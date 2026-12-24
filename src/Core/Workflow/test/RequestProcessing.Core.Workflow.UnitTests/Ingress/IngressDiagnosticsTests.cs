using System.Collections.Concurrent;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.UnitTests.Admissions;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Ingress.IngressFixtures;

namespace RequestProcessing.Core.Workflow.UnitTests.Ingress;

/// <summary>Inspects real ingress observations across overlapping asynchronous calls.</summary>
public sealed class IngressDiagnosticsTests
{
    /// <summary>Holds both hosts at the same asynchronous checkpoint and releases them with different callers.</summary>
    /// <returns>Completion after checking the observed effects.</returns>
    [Fact]
    public async Task InterleavedScopesAreIndependent()
    {
        var east = await Create();
        var west = await Create(true);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        async Task Pause(string phase)
        {
            if (phase == "policy")
            {
                if (Interlocked.Increment(ref count) == 2)
                {
                    ready.SetResult();
                }
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await Task.Yield();
            }
        }
        east.Pause = west.Pause = Pause;
        var log = new ConcurrentQueue<IngressObservation>();
        var receipts = await Task.WhenAll(east.Open(log.Enqueue).SubmitAsync(Start, WorkflowCaseTests.Input(),
            [new("correlation", "red")]), west.Open(log.Enqueue).SubmitAsync(Start, WorkflowCaseTests.Input(),
            [new("correlation", "blue")]));
        Assert.NotEqual(receipts[0], receipts[1]);
        Assert.Equal("red", east.Winners[receipts[0].RunId].Correlation);
        Assert.Equal("blue", west.Winners[receipts[1].RunId].Correlation);
        Assert.Equal("tenantA", east.Winners[receipts[0].RunId].Submitter.Tenant);
        Assert.Equal("tenantB", west.Winners[receipts[1].RunId].Submitter.Tenant);
        Assert.Equal(2, log.GroupBy(e => e.ObservationId).Count());
        Assert.All(log.GroupBy(e => e.ObservationId), call =>
            Assert.Equal(new[] { "entry", "exit" }, call.Select(e => e.Stage)));
        var fresh = await Create();
        var next = await fresh.Submit();
        Assert.True(Guid.TryParseExact(fresh.Winners[next.RunId].Correlation, "N", out _));
    }

    /// <summary>Verifies rendered and structured fields, sanitized errors and terminal events after cancellation and fault.</summary>
    /// <returns>Completion after checking the observed effects.</returns>
    [Fact]
    public async Task SafeEvenWhenObserverFails()
    {
        var host = await Create();
        var log = new List<IngressObservation>();
        var client = host.Open(log.Add);
        var secret = "sensitive-data";
        var input = WorkflowCaseTests.Input().Contract.Capture(secret);
        var receipt = await client.SubmitAsync(Start, input, [new("correlation", secret)]);
        host.Revoked = true;
        await Deny(() => client.ReadCaseAsync(Case));
        host.Revoked = false;
        await Deny(() => client.SubmitAsync(Start, input, [new("baggage", secret)]), "invalid-ingress");
        host.Pause = _ => throw new IOException(secret);
        var error = await Assert.ThrowsAsync<ReleaseFailure>(() => client.ReadRunAsync(Run(receipt.RunId)));
        Assert.Equal("ingress-unavailable", error.Code);
        Assert.Null(error.InnerException);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReadCaseAsync(Case, cancellationToken: cancel.Token));
        host.Pause = _ => Task.CompletedTask;
        Assert.Equal(receipt, (await client.ReadCaseAsync(Case))!.Receipt);
        Assert.Equal(6, log.Select(x => x.ObservationId).Distinct().Count());
        Assert.Equal(new[] { "completed", "admission-forbidden", "invalid-ingress", "ingress-unavailable", "cancelled", "completed" },
            log.Where(x => x.Stage == "exit").Select(x => x.Code));
        var text = JsonSerializer.Serialize(log) + string.Join(" ", log.Select(x => x.ToString())) + error;
        foreach (var denied in new[] { secret, "tenantA", "alice", "editor", "source", "articles", "baggage",
            receipt.RunId.ToString(), "IOException" })
        {
            Assert.DoesNotContain(denied, text);
        }
        var throwing = host.Open(_ => throw new IOException(secret));
        Assert.Equal(receipt, await throwing.SubmitAsync(Start, input));
        Assert.Single(host.Candidates);
        Assert.Single(host.Winners);
    }

    /// <summary>Interleaves a healthy run read with three different exits from independent host bindings.</summary>
    /// <returns>Completion after checking isolation and cleanup of all four calls.</returns>
    [Fact]
    public async Task SiblingExitsCannotChangeHealthyRead()
    {
        var hosts = await Task.WhenAll(Create(), Create(true), Create(), Create(true));
        var accepted = await Task.WhenAll(hosts.Select(h => h.Submit("same")));
        using var cancellation = new CancellationTokenSource();
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observations = new ConcurrentQueue<IngressObservation>();
        int calls = 0;
        async Task<AdmissionRecord?> Read(int index)
        {
            var host = hosts[index];
            host.Pause = async _ =>
            {
                if (Interlocked.Increment(ref calls) == hosts.Length)
                {
                    barrier.SetResult();
                }
                await barrier.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await Task.Yield();
                switch (index)
                {
                    case 1:
                        host.Revoked = true;
                        break;
                    case 2:
                        cancellation.Cancel();
                        break;
                    case 3:
                        throw new IOException("sensitive-host");
                }
            };
            return await host.Open(observations.Enqueue).ReadRunAsync(Run(accepted[index].RunId),
                cancellationToken: index == 2 ? cancellation.Token : default);
        }
        var reads = Enumerable.Range(0, hosts.Length).Select(Read).ToArray();
        Assert.Equal(accepted[0], (await reads[0])!.Receipt);
        await Deny(() => reads[1]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reads[2]);
        await Deny(() => reads[3], "ingress-unavailable");
        Assert.Equal(4, observations.Select(e => e.ObservationId).Distinct().Count());
        Assert.All(observations.GroupBy(e => e.ObservationId), group => Assert.Equal(2, group.Count()));
        for (var i = 0; i < hosts.Length; i++)
        {
            hosts[i].Revoked = false;
            hosts[i].Pause = _ => Task.CompletedTask;
            Assert.Equal(accepted[i], (await hosts[i].Open().ReadCaseAsync(Case))!.Receipt);
        }
    }
}

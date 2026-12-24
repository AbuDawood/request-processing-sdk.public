using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using Xunit;
using static RequestProcessing.Core.Workflow.IntegrationTests.Simulation.EntryFixture;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Simulation;

/// <summary>Exercises replay through the real host and its session-local synthetic receipt recorder.</summary>
public sealed class EntryReplayTests
{
    /// <summary>Races repeated intent and typed reply delivery, including a withheld acknowledgement.</summary>
    /// <param name="lose">Whether the script records the first response but withholds its acknowledgement.</param>
    /// <returns>Completes after checking one service call, one application and one native successor.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompetingRequestsRecoverOneReplyAndOneApplication(bool lose)
    {
        var plan = Prepare();
        var scenario = Scenario(plan, Choose());
        var script = scenario.Scripts[0] with
        {
            LoseFirstAcknowledgement = lose
        };
        await using var run = await new WorkflowCoreEntrySimulator().OpenAsync(plan, scenario with
        {
            Scripts = [script]
        });
        var request = run.Pending!;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callers = Enumerable.Range(0, 16).Select(async _ =>
        {
            await start.Task;
            return await run.InvokeAsync(request.OperationId);
        }).ToArray();
        start.SetResult();
        var replies = await Task.WhenAll(callers);
        Assert.Equal(lose ? 1 : 0, replies.Count(r => r is null));
        var first = replies.First(r => r is not null)!;
        Assert.All(replies.Where(r => r is not null), r => Assert.Same(first, r));
        Assert.Equal((1, 1), (run.InvocationCount, run.DisposedServices));
        Assert.Empty(run.Receipts);
        Assert.Single(run.Current.Observations);
        var deliveries = Enumerable.Range(0, 16).Select(_ => run.DeliverAsync(first with { Result = Choose() })).ToArray();
        var receipts = await Task.WhenAll(deliveries);
        var receipt = Assert.Single(run.Receipts).Value;
        Assert.All(receipts, value => Assert.Same(receipt, value));
        Assert.Same(first, await run.InvokeAsync(request.OperationId));
        Assert.Same(receipt, await run.DeliverAsync(first));
        Assert.Equal(receipt.Successor, run.Current.Observations[1].VisitId);
        Assert.Equal((1, 1, 2), (run.InvocationCount, run.DisposedServices, run.Current.Observations.Count));
        Assert.Equal(SimulationStatus.Completed, run.Current.Status);
    }

    /// <summary>Refuses altered content and stale or foreign metadata before and after the accepted answer.</summary>
    /// <returns>Completes with unchanged pointers, input, first reply and receipt after all refusals.</returns>
    [Fact]
    public async Task InvalidDeliveriesNeverAdvanceOrReplaceTheRecordedResult()
    {
        var plan = Prepare();
        var scenario = Scenario(plan, Choose());
        await using var run = await new WorkflowCoreEntrySimulator().OpenAsync(plan, scenario);
        var intent = run.Pending!;
        var forged = new EntryReply(run.RunId, intent.VisitId, intent.OperationId, plan.Producer, scenario.Input.Digest, Choose());
        await Assert.ThrowsAsync<BindingFailure>(() => run.DeliverAsync(forged));
        var original = (await run.InvokeAsync(intent.OperationId))!;
        var invalid = new[]
        {
            original with { Result = Choose("R-43") },
            original with { Result = Absent() },
            original with { RunId = Guid.NewGuid() },
            original with { Producer = new CapabilityRef("other", 1, plan.Producer.Digest) },
            original with { OperationId = "unrelated" },
            original with { VisitId = "earlier" },
            original with { InputDigest = Input.Capture("changed").Digest }
        };
        Assert.Throws<WorkflowDataException>(() => Choose("too-long-for-schema"));
        foreach (var reply in invalid)
        {
            await Assert.ThrowsAsync<BindingFailure>(() => run.DeliverAsync(reply));
            Assert.Same(intent, run.Pending);
            Assert.Empty(run.Receipts);
            Assert.Single(run.Current.Observations);
        }

        var accepted = await run.DeliverAsync(original);
        var final = run.Current;
        foreach (var reply in invalid)
        {
            await Assert.ThrowsAsync<BindingFailure>(() => run.DeliverAsync(reply));
            Assert.Same(accepted, Assert.Single(run.Receipts).Value);
            Assert.Same(final, run.Current);
        }

        Assert.Equal("R-42", accepted!.Reply.Result.Read(Chosen).Payload.Read());
        Assert.Equal(1, run.InvocationCount);
    }

    /// <summary>Checks a scripted service returning a valid value under a different schema revision.</summary>
    /// <returns>Completes with the original operation wait and no partial application.</returns>
    [Fact]
    public async Task AContradictoryScriptCannotBeRepairedByAnEditorSignal()
    {
        var plan = Prepare();
        var altered = new WorkflowDataContract<string>("choice", 2, WorkflowDataRole.OperationResult,
            Chosen.Fields.Values, value => new Dictionary<string, object?> { ["reviewer"] = value },
            fields => (string)fields["reviewer"]!);
        var wrong = EntryOperationResult.From(new OperationResult<string>("chosen", altered, "R-42"));
        await using var run = await new WorkflowCoreEntrySimulator().OpenAsync(plan, Scenario(plan, wrong));
        var intent = run.Pending!;
        var reply = (await run.InvokeAsync(intent.OperationId))!;
        await Assert.ThrowsAsync<WorkflowDataException>(() => run.DeliverAsync(reply));
        await Assert.ThrowsAsync<WorkflowDataException>(() => run.DeliverAsync(reply with { Result = Choose() }));
        Assert.Equal(SimulationStatus.Failed, (await run.SignalAsync(intent.VisitId, "chosen")).Status);
        Assert.Single(run.Current.Observations);
        Assert.Empty(run.Receipts);
        Assert.Equal(1, run.InvocationCount);
    }
}

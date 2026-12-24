using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Operations;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Definitions.EntryExample;

namespace RequestProcessing.Core.Workflow.UnitTests.Operations;

/// <summary>Checks the operation boundary independently of provider availability.</summary>
public sealed class EntryOperationTests
{
    private static EntryOperation<string> Create(Guid run, string visit)
    {
        var registry = new ServiceRegistry(Route.Scope, [Binding()]);
        Assert.Empty(EntrySimulationPlan.Prepare(JsonSource, "json", Plan(), registry, out var plan));
        return new(plan!, run, visit, ((WorkflowDataContract<string>)plan!.Contract.Input).Capture(""));
    }

    private static EntryReply Reply(EntryOperation<string> operation, string outcome = "chosen")
    {
        var context = operation.Context;
        var reader = (WorkflowDataContract<string>)operation.Plan.Contract.Outcomes["chosen"];
        return new(context.RunId, context.VisitId, context.OperationId, Service, operation.Input.Digest,
            EntryOperationResult.From(new OperationResult<string>(outcome, reader, "")));
    }

    /// <summary>Distinguishes a replay from a later occurrence and races simultaneous reservations.</summary>
    /// <returns>Completes when all attempted reservations are accounted for.</returns>
    [Fact]
    public async Task OnlyOneClaimPerVisit()
    {
        var run = Guid.NewGuid();
        var operation = Create(run, "v1");
        var context = operation.Context;
        Assert.Equal(context.OperationId, Create(run, "v1").Context.OperationId);
        Assert.NotEqual(context.OperationId, Create(run, "v2").Context.OperationId);
        Assert.NotEqual(context.OperationId, Create(Guid.NewGuid(), "v1").Context.OperationId);
        Assert.Equal(1, context.AttemptNumber);
        Assert.Equal("/machine/states/ask/request", context.RequestPath);
        Assert.Throws<BindingFailure>(() => operation.Stage(Reply(operation)));
        var attempts = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(operation.TryReserve)));
        Assert.Single(attempts, claimed => claimed);
    }

    /// <summary>Refuses conflicting correlation or checkpoint evidence while preserving one applied answer.</summary>
    [Fact]
    public void RejectionNeverReplacesAnAnswerOrItsSuccessor()
    {
        var operation = Create(Guid.NewGuid(), "source");
        var answer = Reply(operation);
        Assert.True(operation.TryReserve());
        Assert.Throws<BindingFailure>(() => operation.Confirm("source", "chosen", "next"));
        foreach (var invalid in new[]
        {
            answer with { RunId = Guid.NewGuid() }, answer with { VisitId = "other" },
            answer with { OperationId = "other" }, answer with { InputDigest = "other" },
            answer with { Producer = new CapabilityRef(Service.Id, 2, Service.Digest) }, Reply(operation, "unknown")
        })
        {
            Assert.Throws<BindingFailure>(() => operation.Stage(invalid));
        }

        Assert.Same(answer, operation.Stage(answer));
        Assert.Same(answer, operation.Stage(Reply(operation)));
        Assert.Throws<BindingFailure>(() => operation.Stage(Reply(operation, "missing")));
        Assert.Throws<BindingFailure>(() => operation.Confirm("source", "missing", "next"));
        Assert.Throws<BindingFailure>(() => operation.Confirm("source", "chosen", "source"));
        var receipt = operation.Confirm("source", "chosen", "next");
        Assert.Throws<BindingFailure>(() => operation.Confirm("source", "chosen", "different"));
        Assert.Same(receipt, operation.Confirm("source", "chosen", "next"));
        Assert.Same(answer, receipt.Reply);
    }

    /// <summary>Rejects missing readers, altered schema revisions and incompatible local bindings.</summary>
    [Fact]
    public void AnswerMustRoundTripThroughTheExactPinnedReader()
    {
        var operation = Create(Guid.NewGuid(), "original");
        Assert.True(operation.TryReserve());
        var answer = Reply(operation);
        Assert.Equal("missing-reader", Assert.Throws<WorkflowDataException>(() => answer.Result.Read<string>(null!)).Code);
        var altered = new WorkflowDataContract<string>("answer", 2, WorkflowDataRole.OperationResult, [],
            _ => new Dictionary<string, object?>(), _ => "");
        var incompatible = new WorkflowDataContract<int>("answer", 1, WorkflowDataRole.OperationResult, [],
            _ => new Dictionary<string, object?>(), _ => 0);
        Assert.Throws<BindingFailure>(() => answer.Result.Read(incompatible));
        Assert.Throws<WorkflowDataException>(() => operation.Stage(answer with
        {
            Result = EntryOperationResult.From(new OperationResult<string>("chosen", altered, ""))
        }));
        Assert.Throws<BindingFailure>(() => operation.Stage(answer with
        {
            Result = EntryOperationResult.From(new OperationResult<int>("chosen", incompatible, 0))
        }));
        Assert.Same(answer, operation.Stage(answer));
    }
}

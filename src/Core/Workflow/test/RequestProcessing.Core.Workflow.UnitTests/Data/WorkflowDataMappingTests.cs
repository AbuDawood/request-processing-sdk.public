using RequestProcessing.Core.Workflow.Data;
using Xunit;
using Fields = System.Collections.Generic.Dictionary<string, object?>;

namespace RequestProcessing.Core.Workflow.UnitTests.Data;

/// <summary>Checks field permissions and all-or-nothing proposals for a synthetic reviewer lookup.</summary>
public sealed class WorkflowDataMappingTests
{
    private sealed record Assignment(string ReviewerId);

    private readonly WorkflowDataContract<Fields> _input = DataFixture.Schema(WorkflowDataRole.Start,
        [new("channel", WorkflowFieldType.String)]);
    private readonly WorkflowDataContract<Fields> _working = DataFixture.Schema(WorkflowDataRole.Working,
        [new("round", WorkflowFieldType.Integer, Default: new(2)),
            new("reviewer", WorkflowFieldType.String, Required: false, Maximum: 6)]);
    private readonly WorkflowDataContract<Assignment> _assigned = new("reviewer.lookup", 1,
        WorkflowDataRole.OperationResult, [new("reviewerId", WorkflowFieldType.String, Minimum: 1)],
        x => new Fields { ["reviewerId"] = x.ReviewerId }, x => new Assignment((string)x["reviewerId"]!));

    private WorkflowDataSnapshot<Fields, Fields> Start() =>
        new(_input.Capture(new()
        {
            ["channel"] = "portal"
        }), _working.Capture(new()));

    private WorkflowDataMapping Assign() => new("lookup", 1, "Assigned", _input, _working, _assigned, _working,
        [new(WorkflowDataSource.Result, "reviewerId", "reviewer")]);

    /// <summary>Copies exactly one result field and exposes only the projected terminal channel.</summary>
    [Fact]
    public void AssignmentPreparesANewSnapshotAndSeparateOutput()
    {
        var original = Start();
        var result = new OperationResult<Assignment>("Assigned", _assigned, new("R-42"));
        var restored = new OperationResult<Assignment>(WorkflowDataCodec.Decode(result.Payload.ToArray(), _assigned));
        var candidate = original.Prepare(Assign(), restored);
        Assert.Same(original.Input, candidate.Input);
        Assert.False(original.Working.Read().ContainsKey("reviewer"));
        Assert.Equal(2L, candidate.Working.Read()["round"]);
        Assert.Equal("R-42", candidate.Working.Read()["reviewer"]);
        var output = DataFixture.Schema(WorkflowDataRole.Output, [new("channel", WorkflowFieldType.String)]);
        var projection = new WorkflowDataMapping("finish", 1, "Assigned", _input, _working, _assigned, output,
            [new(WorkflowDataSource.Input, "channel", "channel")]);
        var terminal = candidate.Project(projection, restored, output);
        Assert.Equal(new Fields { ["channel"] = "portal" }, terminal.Read());
        Assert.Throws<WorkflowDataException>(() => candidate.Prepare(projection, restored));
        Assert.Throws<WorkflowDataException>(() => candidate.Project(Assign(), restored, _working));
    }

    /// <summary>Rejects forbidden evidence, unknown outcomes and the wrong CLR binding even with identical bytes.</summary>
    [Fact]
    public void OnlyThePinnedOutcomeAndTypedSchemaCanProposeChanges()
    {
        var original = Start();
        var unavailable = DataFixture.Schema(WorkflowDataRole.OperationResult, []);
        Assert.Throws<WorkflowDataException>(() => new OperationResult<Fields>("Unavailable", unavailable,
            new()
            {
                ["reviewerId"] = "R-42"
            }));
        Assert.Throws<WorkflowDataException>(() => new OperationResult<Assignment>("Assigned", _assigned, new("")));
        var unknown = new OperationResult<Assignment>("Unknown", _assigned, new("R-42"));
        Assert.Throws<WorkflowDataException>(() => original.Prepare(Assign(), unknown));
        var other = new WorkflowDataContract<Fields>(_assigned.Id, 1, _assigned.Role, _assigned.Fields.Values,
            fields => fields, fields => new Fields(fields));
        Assert.Equal(_assigned.Digest, other.Digest);
        var wrong = new OperationResult<Fields>("Assigned", other, new()
        {
            ["reviewerId"] = "R-42"
        });
        Assert.Throws<WorkflowDataException>(() => original.Prepare(Assign(), wrong));
        Assert.False(original.Working.Read().ContainsKey("reviewer"));
    }

    /// <summary>Refuses writes to inputs, unknown targets, duplicate writes and incompatible field types.</summary>
    [Fact]
    public void RejectsInvalidCopiesBeforeReadingAResult()
    {
        WorkflowDataMapping Create(WorkflowDataContract target, params WorkflowFieldCopy[] copies) =>
            new("lookup", 1, "Assigned", _input, _working, _assigned, target, copies);
        var valid = new WorkflowFieldCopy(WorkflowDataSource.Result, "reviewerId", "reviewer");
        Assert.Throws<WorkflowDataException>(() => Create(_input, valid));
        Assert.Throws<WorkflowDataException>(() => Create(_working, valid, valid));
        Assert.Throws<WorkflowDataException>(() => Create(_working, valid with { Destination = "unknown" }));
        Assert.Throws<WorkflowDataException>(() => Create(_working, valid with { Destination = "round" }));
        Assert.Throws<WorkflowDataException>(() => Create(_working, valid with { Field = "unknown" }));
    }

    /// <summary>Preserves the entire prior state when the second copy fails or a source is absent.</summary>
    [Fact]
    public void FailedProposalHasNoPartialEffect()
    {
        var original = Start();
        var before = original.Working.ToArray();
        var result = new OperationResult<Assignment>("Assigned", _assigned, new("too-long"));
        var state = DataFixture.Schema(WorkflowDataRole.Working,
            [new("first", WorkflowFieldType.String, Required: false),
                new("second", WorkflowFieldType.String, Required: false, Maximum: 4)]);
        var snapshot = new WorkflowDataSnapshot<Fields, Fields>(original.Input, state.Capture(new()));
        var map = new WorkflowDataMapping("both", 1, "Assigned", _input, state, _assigned, state,
            [new(WorkflowDataSource.Input, "channel", "first"),
                new(WorkflowDataSource.Result, "reviewerId", "second")]);
        Assert.Equal("outside-bounds", Assert.Throws<WorkflowDataException>(() => snapshot.Prepare(map, result)).Code);
        Assert.Empty(snapshot.Working.Read());
        var missing = new WorkflowDataMapping("copy", 1, "Assigned", _input, _working, _assigned, _working,
            [new(WorkflowDataSource.Working, "reviewer", "reviewer")]);
        Assert.Equal("missing-source", Assert.Throws<WorkflowDataException>(() => original.Prepare(missing, result)).Code);
        Assert.Equal(before, original.Working.ToArray());
    }

    /// <summary>Proves that copies use the same prior values and remain pinned across a mapping revision.</summary>
    [Fact]
    public void MappingIdentityAndSourceValuesAreIndependentOfDeclarationOrder()
    {
        var fields = new[] { new WorkflowField("a", WorkflowFieldType.Integer),
            new WorkflowField("b", WorkflowFieldType.Integer) };
        var working = DataFixture.Schema(WorkflowDataRole.Working, fields);
        var original = new WorkflowDataSnapshot<Fields, Fields>(Start().Input,
            working.Capture(new()
            {
                ["a"] = 1,
                ["b"] = 2
            }));
        var result = new OperationResult<Assignment>("Assigned", _assigned, new("R-42"));
        var swap = new[] { new WorkflowFieldCopy(WorkflowDataSource.Working, "a", "b"),
            new WorkflowFieldCopy(WorkflowDataSource.Working, "b", "a") };
        WorkflowDataMapping Map(int version, IEnumerable<WorkflowFieldCopy> copies) =>
            new("swap", version, "Assigned", _input, working, _assigned, working, copies);
        var pinned = Map(1, swap);
        var reverse = Map(1, swap.Reverse());
        var next = Map(2, []);
        Array.Clear(swap);
        Assert.Equal(pinned.Digest, reverse.Digest);
        Assert.NotEqual(pinned.Digest, next.Digest);
        Assert.NotEqual(pinned.Digest, Map(1, []).Digest);
        Assert.Equal(original.Working.Digest, original.Prepare(next, result).Working.Digest);
        var changed = original.Prepare(pinned, result).Working;
        Assert.Equal(changed.Digest, original.Prepare(reverse, result).Working.Digest);
        Assert.Equal(2L, changed.Read()["a"]);
        Assert.Equal(1L, changed.Read()["b"]);
    }

    /// <summary>Accepts 64 copies and stops at the first excess declaration.</summary>
    [Fact]
    public void CopyCountHasAnInclusiveUpperBound()
    {
        var fields = Enumerable.Range(0, 64).Select(i => new WorkflowField("field" + i, WorkflowFieldType.String));
        var output = DataFixture.Schema(WorkflowDataRole.Output, fields);
        var copies = fields.Select(field => new WorkflowFieldCopy(WorkflowDataSource.Input, "channel", field.Name));
        var accepted = new WorkflowDataMapping("publish", 1, "Assigned", _input, _working, _assigned, output, copies);
        var result = new OperationResult<Assignment>("Assigned", _assigned, new("R-42"));
        Assert.Equal(64, Start().Project(accepted, result, output).Read().Count);
        var error = Assert.Throws<WorkflowDataException>(() =>
            new WorkflowDataMapping("publish", 1, "Assigned", _input, _working, _assigned, output,
                copies.Append(copies.First())));
        Assert.Equal("invalid-copies", error.Code);
    }
}

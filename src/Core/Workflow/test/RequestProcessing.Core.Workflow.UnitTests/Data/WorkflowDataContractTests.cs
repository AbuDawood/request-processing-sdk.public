using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Data;
using Xunit;
using Fields = System.Collections.Generic.Dictionary<string, object?>;

namespace RequestProcessing.Core.Workflow.UnitTests.Data;

/// <summary>Provides a lossless mutable test binding so tests can distinguish null from absence.</summary>
internal static class DataFixture
{
    /// <summary>Creates a test schema with detached dictionary reads.</summary>
    /// <param name="role">Permitted use of the test data.</param>
    /// <param name="fields">Scalar declarations under test.</param>
    /// <param name="version">Schema revision for historical checks.</param>
    /// <returns>An explicitly bound schema for the selected role.</returns>
    internal static WorkflowDataContract<Fields> Schema(WorkflowDataRole role, IEnumerable<WorkflowField> fields,
        int version = 1) => new("sample", version, role, fields, values => values, values => new Fields(values));
}

/// <summary>Verifies the value boundary independently of provider storage.</summary>
public sealed class WorkflowDataContractTests
{
    private sealed record Arguments(string Channel);
    private sealed record Context(int AttemptNumber) : IOperationContext
    {
        /// <summary>Identifies the original admission.</summary>
        public Guid RunId => Guid.Parse("57d908b7-d9ba-497a-b44c-9fac92e08400");
        /// <summary>Identifies the selected article release.</summary>
        public ReleaseKey Release => new("editorial.article", 1);
        /// <summary>Preserves the original article release digest.</summary>
        public string ReleaseDigest => "e61850e5d100a1001e137f3c96c0540d52dd134e08f5914eede43d21188c4f68";
        /// <summary>Identifies the same review occurrence across attempts.</summary>
        public string VisitId => "review-1";
        /// <summary>Correlates the logical lookup.</summary>
        public string OperationId => "lookup-1";
        /// <summary>Correlates diagnostic records.</summary>
        public string CorrelationId => "trace-1";
    }

    /// <summary>Protects every role from later mutation of the original or exported values.</summary>
    [Fact]
    public void SnapshotsAreDetachedForEveryRole()
    {
        foreach (var role in Enum.GetValues<WorkflowDataRole>())
        {
            var fields = new[] { new WorkflowField("name", WorkflowFieldType.String) };
            var schema = DataFixture.Schema(role, fields);
            var original = new Fields { ["name"] = "original" };
            var captured = role == WorkflowDataRole.OperationResult
                ? new OperationResult<Fields>("Assigned", schema, original).Payload
                : schema.Capture(original);
            var bytes = captured.ToArray();
            var restored = WorkflowDataCodec.Decode(bytes, schema);
            original.Clear();
            fields[0] = new WorkflowField("other", WorkflowFieldType.Integer);
            captured.Read().Clear();
            Array.Clear(bytes);
            Assert.Equal("original", captured.Read()["name"]);
            Assert.Equal("original", restored.Read()["name"]);
            Assert.Equal(role, restored.Contract.Role);
            Assert.Equal("name", schema.Fields["name"].Name);
            Assert.Equal(captured.ToArray(), restored.ToArray());
            Assert.Equal(captured.Digest, restored.Digest);
        }
    }

    /// <summary>Preserves absent and explicit null fields, including a null default.</summary>
    [Fact]
    public void DefaultsOnlyInitializeAbsentValues()
    {
        var schema = DataFixture.Schema(WorkflowDataRole.Start,
        [
            new("optional", WorkflowFieldType.Boolean, Required: false, Nullable: true),
            new("round", WorkflowFieldType.Integer, Nullable: true, Default: new(2)),
            new("empty", WorkflowFieldType.String, Nullable: true, Default: new(null))
        ]);
        var value = schema.Capture(new());
        Assert.Equal(2L, value.Read()["round"]);
        Assert.Null(value.Read()["empty"]);
        Assert.False(value.Read().ContainsKey("optional"));
        var explicitNull = schema.Capture(new()
        {
            ["round"] = null,
            ["optional"] = null
        });
        var restored = WorkflowDataCodec.Decode(explicitNull.ToArray(), schema);
        Assert.Null(restored.Read()["round"]);
        Assert.Null(restored.Read()["optional"]);
        Assert.NotEqual(value.Digest, restored.Digest);
    }

    /// <summary>Rejects unsupported names, versions, scalar coercions and defaults.</summary>
    [Fact]
    public void InvalidDeclarationsAndInputsHaveSafeDeterministicDiagnostics()
    {
        var field = new WorkflowField("a", WorkflowFieldType.Integer);
        var schema = DataFixture.Schema(WorkflowDataRole.Working, [field, field with { Name = "b" }]);
        Assert.Throws<WorkflowDataException>(() => DataFixture.Schema(WorkflowDataRole.Start, [field, field]));
        Assert.Throws<WorkflowDataException>(() => DataFixture.Schema(WorkflowDataRole.Start, [field], 0));
        Assert.Throws<WorkflowDataException>(() => DataFixture.Schema(WorkflowDataRole.Start, [field], 1000000000));
        foreach (var invalid in new[] { field with { Name = "a\n" }, field with { Name = new string('a', 81) },
            field with { Default = new("2") }, field with { Minimum = 9, Maximum = 4 } })
        {
            Assert.Throws<WorkflowDataException>(() => DataFixture.Schema(WorkflowDataRole.Start, [invalid]));
        }

        foreach (var bad in new object?[] { null, 2.0, 9007199254740992L, -9007199254740992L, "secret", new Fields() })
        {
            var error = Assert.Throws<WorkflowDataException>(() =>
                schema.Capture(new()
                {
                    ["b"] = false,
                    ["a"] = bad
                }));
            Assert.Equal("/value/a", error.Path);
            Assert.DoesNotContain("secret", error.ToString());
        }
        var unknown = Assert.Throws<WorkflowDataException>(() => schema.Capture(new() { ["secret"] = 1 }));
        Assert.DoesNotContain("secret", unknown.ToString());
        Assert.Equal("missing-field", Assert.Throws<WorkflowDataException>(() => schema.Capture(new())).Code);
        var bounds = schema.Capture(new()
        {
            ["a"] = -9007199254740991L,
            ["b"] = 9007199254740991L
        });
        Assert.Equal(bounds.Digest, WorkflowDataCodec.Decode(bounds.ToArray(), schema).Digest);
    }

    /// <summary>Checks field count and UTF-8 limits independently of character count.</summary>
    [Fact]
    public void EnforcesExactFieldAndStringLimits()
    {
        var declarations = Enumerable.Range(0, 65).Select(i =>
            new WorkflowField("v" + i, WorkflowFieldType.String, Required: false)).ToArray();
        var schema = DataFixture.Schema(WorkflowDataRole.Signal, declarations.Take(64));
        Assert.Throws<WorkflowDataException>(() => DataFixture.Schema(WorkflowDataRole.Signal, declarations));
        var text = new string('é', 2048);
        Assert.Equal(text, schema.Capture(new()
        {
            ["v0"] = text
        }).Read()["v0"]);
        foreach (var invalid in new[] { text + "a", "\ud800" })
        {
            Assert.Throws<WorkflowDataException>(() => schema.Capture(new() { ["v0"] = invalid }));
        }
    }

    /// <summary>Prevents an optional field's initialization default from repairing a retained snapshot.</summary>
    [Fact]
    public void DecodingNeverSuppliesAnAbsentOptionalDefault()
    {
        var field = new WorkflowField("pending", WorkflowFieldType.Boolean, Required: false, Default: new(true));
        var contract = DataFixture.Schema(WorkflowDataRole.Working, [field]);
        var fresh = contract.Capture(new());
        Assert.True((bool)fresh.Read()["pending"]!);
        var empty = System.Text.Encoding.UTF8.GetString(fresh.ToArray()).Replace("\"pending\":true", "");
        var read = WorkflowDataCodec.Decode(System.Text.Encoding.UTF8.GetBytes(empty), contract);
        Assert.Empty(read.Read());
        Assert.NotEqual(fresh.Digest, read.Digest);
    }

    /// <summary>Detects a lossy DTO conversion before exposing a snapshot.</summary>
    [Fact]
    public void LossyTypedReaderCannotDropAField()
    {
        var schema = new WorkflowDataContract<Arguments>("args", 1, WorkflowDataRole.OperationInput,
            [new("channel", WorkflowFieldType.String)], x => new Fields { ["channel"] = x.Channel },
            _ => new Arguments("different"));
        Assert.Equal("lossy-binding", Assert.Throws<WorkflowDataException>(() => schema.Capture(new("portal"))).Code);
    }

    /// <summary>Checks the complete get-only surface and stable arguments across attempts.</summary>
    [Fact]
    public void RetryChangesOnlyTheInvocationNumber()
    {
        var context = typeof(IOperationContext);
        Assert.Equal(new[] { "AttemptNumber", "CorrelationId", "OperationId", "Release", "ReleaseDigest",
            "RunId", "VisitId" }, context.GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.All(context.GetMethods(), method => Assert.StartsWith("get_", method.Name));
        var schema = new WorkflowDataContract<Arguments>("args", 1, WorkflowDataRole.OperationInput,
            [new("channel", WorkflowFieldType.String)], x => new Fields { ["channel"] = x.Channel },
            values => new Arguments((string)values["channel"]!));
        var args = schema.Capture(new("portal"));
        static object Observe(IOperationContext invocation, WorkflowPayload<Arguments> input) =>
            new
            {
                invocation.RunId,
                invocation.Release,
                invocation.ReleaseDigest,
                invocation.OperationId,
                invocation.CorrelationId,
                invocation.VisitId,
                input.Digest,
                Value = input.Read()
            };
        IOperationContext first = new Context(1);
        IOperationContext retry = new Context(2);
        Assert.NotEqual(first.AttemptNumber, retry.AttemptNumber);
        Assert.Equal(Observe(first, args), Observe(retry, WorkflowDataCodec.Decode(args.ToArray(), schema)));
    }
}

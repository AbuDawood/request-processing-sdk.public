using System.Text;
using RequestProcessing.Core.Workflow.Data;
using Xunit;
using Fields = System.Collections.Generic.Dictionary<string, object?>;

namespace RequestProcessing.Core.Workflow.UnitTests.Data;

/// <summary>Checks canonical byte compatibility and rejection of malformed or incompatible snapshots.</summary>
public sealed class WorkflowDataCodecTests
{
    private const string Retained = """
        {"codec":"workflow-data/1","role":"Working","schemaDigest":"d5cf7ed35bf02e918e6243a3a14942c369c13fe8ad5486f42698efc51fb07607","schemaId":"sample","schemaVersion":1,"value":{"round":2}}
        """;

    private static WorkflowDataContract<Fields> Working(int version = 1, int initial = 2) =>
        DataFixture.Schema(WorkflowDataRole.Working,
            [new("round", WorkflowFieldType.Integer, Default: new(initial))], version);

    /// <summary>Checks independently computed schema, payload and Unicode bytes.</summary>
    [Fact]
    public void EquivalentRepresentationsMatchIndependentCanonicalVector()
    {
        // Independently computed with sorted compact JSON, literal Unicode and explicit control escapes.
        const string canonical = """
            {"codec":"workflow-data/1","role":"Signal","schemaDigest":"c0730fef0209cbbdf5c3c989c5d47c6602c9b28ff5ceffdb08aa00e9af6b7850","schemaId":"sample","schemaVersion":1,"value":{"n":0,"s":"é🙂<&\"\\\u000a\u0001","yes":true}}
            """;
        const string alternate = """
            {"value":{"yes":true,"s":"\u00e9\ud83d\ude42<&\"\\\n\u0001","n":-0},"role":"Signal","schemaId":"sample","schemaVersion":1,"codec":"workflow-data/1","schemaDigest":"c0730fef0209cbbdf5c3c989c5d47c6602c9b28ff5ceffdb08aa00e9af6b7850"}
            """;
        WorkflowField[] fields = [new("s", WorkflowFieldType.String), new("yes", WorkflowFieldType.Boolean),
            new("n", WorkflowFieldType.Integer)];
        var signal = DataFixture.Schema(WorkflowDataRole.Signal, fields);
        var value = signal.Capture(new()
        {
            ["yes"] = true,
            ["n"] = 0,
            ["s"] = "é🙂<&\"\\\n\u0001"
        });
        Assert.Equal(Encoding.UTF8.GetBytes(canonical), value.ToArray());
        Assert.Equal("99eb08db48576fcfad8b0b35a884b0c62af84c4a2d19c0ef240bf4da926a6de1", value.Digest);
        var reordered = DataFixture.Schema(WorkflowDataRole.Signal, fields.Reverse());
        var decoded = WorkflowDataCodec.Decode(Encoding.UTF8.GetBytes(alternate), reordered);
        Assert.Equal(value.ToArray(), decoded.ToArray());
        var changed = decoded.Read();
        changed["s"] = "e\u0301🙂<&\"\\\n\u0001";
        Assert.NotEqual(value.Digest, signal.Capture(changed).Digest);
        Assert.NotEqual(value.Digest, DataFixture.Schema(WorkflowDataRole.Signal, fields, 2).Capture(value.Read()).Digest);
    }

    /// <summary>Preserves original defaults, refuses missing or incompatible readers and never repairs retained data.</summary>
    [Fact]
    public void HistoricalSnapshotRequiresExactReader()
    {
        var bytes = Encoding.UTF8.GetBytes(Retained);
        var original = Working();
        var current = Working(2, 5);
        Assert.Equal(5L, current.Capture(new()).Read()["round"]);
        var value = WorkflowDataCodec.Decode(bytes, original);
        Assert.Equal(2L, value.Read()["round"]);
        Assert.Equal(original.Capture(new()).ToArray(), value.ToArray());
        Assert.Equal("701b7effd783a08245813312dcb1b132a5b4ab66b377c77f06c7f7a761fe6e6b", value.Digest);
        Assert.Throws<WorkflowDataException>(() => WorkflowDataCodec.Decode(bytes, current));
        Assert.Throws<WorkflowDataException>(() => WorkflowDataCodec.Decode(bytes, Working(1, 5)));
        Assert.Throws<WorkflowDataException>(() => WorkflowDataCodec.Decode<Fields>(bytes, null));
        Assert.Throws<WorkflowDataException>(() => WorkflowDataCodec.Decode([], original));
        Assert.Throws<WorkflowDataException>(() => WorkflowDataCodec.Decode(
            Encoding.UTF8.GetBytes(Retained.Replace("data/1", "data/2")), original));
        var missing = Encoding.UTF8.GetBytes(Retained.Replace("\"round\":2", ""));
        Assert.Equal("missing-field", Assert.Throws<WorkflowDataException>(() =>
            WorkflowDataCodec.Decode(missing, original)).Code);
    }

    /// <summary>Checks strict JSON ingestion without returning the rejected values.</summary>
    /// <param name="fragment">An invalid replacement for one valid working field.</param>
    [Theory]
    [InlineData("\"round\":2,\"\\u0072ound\":2")]
    [InlineData("\"round\":1.0")]
    [InlineData("\"round\":1e0")]
    [InlineData("\"round\":9007199254740992")]
    [InlineData("\"round\":\"\\ud800\"")]
    [InlineData("\"round\":true")]
    [InlineData("\"round\":{}")]
    [InlineData("\"round\":[]")]
    [InlineData("\"round\":\"secret\"")]
    [InlineData("\"secret\":1")]
    public void RejectsMalformedValuesWithoutDisclosure(string fragment)
    {
        var invalid = Encoding.UTF8.GetBytes(Retained.Replace("\"round\":2", fragment));
        var error = Assert.Throws<WorkflowDataException>(() => WorkflowDataCodec.Decode(invalid, Working()));
        Assert.DoesNotContain("secret", error.ToString());
    }

    /// <summary>Rejects duplicate decoded keys, invalid UTF-8 and outcome injection.</summary>
    [Fact]
    public void RejectsAmbiguousEnvelopes()
    {
        foreach (var prefix in new[] { "\"\\u0063odec\":\"workflow-data/1\",", "\"outcome\":\"unexpected\",",
            "\"unknown\":\"secret\"," })
        {
            var invalid = Encoding.UTF8.GetBytes(Retained.Insert(1, prefix));
            Assert.Throws<WorkflowDataException>(() => WorkflowDataCodec.Decode(invalid, Working()));
        }
        var bytes = Encoding.UTF8.GetBytes(Retained);
        bytes[Retained.IndexOf("sample", StringComparison.Ordinal)] = 0xff;
        Assert.Throws<WorkflowDataException>(() => WorkflowDataCodec.Decode(bytes, Working()));
    }

    /// <summary>Measures the whole envelope on input and after normalization, including expanded escapes.</summary>
    [Fact]
    public void ByteLimitIncludesMetadataAndEscaping()
    {
        var fields = Enumerable.Range(0, 16).Select(i => new WorkflowField($"s{i}", WorkflowFieldType.String));
        var contract = DataFixture.Schema(WorkflowDataRole.Start, fields);
        var values = fields.ToDictionary(f => f.Name, _ => (object?)new string('a', 4096));
        values["s0"] = "";
        int remaining = 65536 - contract.Capture(values).ToArray().Length;
        values["s0"] = new string('a', remaining);
        var bytes = contract.Capture(values).ToArray();
        Assert.Equal(65536, bytes.Length);
        Assert.Equal(bytes, WorkflowDataCodec.Decode(bytes, contract).ToArray());
        Assert.Throws<WorkflowDataException>(() => WorkflowDataCodec.Decode([.. bytes, 32], contract));
        values["s0"] = new string('a', remaining + 1);
        Assert.Throws<WorkflowDataException>(() => contract.Capture(values));
        var escaped = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes)
            .Replace("\"s0\":\"aa", "\"s0\":\"\\n"));
        Assert.Equal(65536, escaped.Length);
        Assert.Equal("payload-too-large", Assert.Throws<WorkflowDataException>(() =>
            WorkflowDataCodec.Decode(escaped, contract)).Code);
    }
}

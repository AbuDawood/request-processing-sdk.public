using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Admissions;

/// <summary>Exercises opaque identity equality and the case's original intent invariant.</summary>
public sealed class WorkflowCaseTests
{
    private static readonly ReleaseScope Scope = new("test", "tenant");
    private static readonly CaseIdentity Subject = new(Scope, "editor", "case");

    /// <summary>Creates detached input without any deployment dependencies.</summary>
    /// <param name="role">Role under test.</param>
    /// <returns>Captured portable input.</returns>
    internal static WorkflowPayload<string> Input(WorkflowDataRole role = WorkflowDataRole.Start) =>
        new WorkflowDataContract<string>("entry", 1, role, [new WorkflowField("value", WorkflowFieldType.String)],
            text => new Dictionary<string, object?> { ["value"] = text }, fields => (string)fields["value"]!).Capture("one");

    /// <summary>Requires exact strict UTF-8 with a one to 128 byte bound for both producer and subject.</summary>
    [Fact]
    public void IdentityIsOpaqueAndScoped()
    {
        var input = Input();
        foreach (var key in new[] { "", " ", " key", "key\t", new string('é', 65), "\ud800" })
        {
            Assert.ThrowsAny<ArgumentException>(() => new CaseIdentity(Scope, "editor", key));
            Assert.ThrowsAny<ArgumentException>(() => AdmissionCommand.Create(Subject, "review", key, input));
        }
        var keys = new[] { "é", "e\u0301", "A", "a", "a\0", new string('é', 64) };
        Assert.Equal(keys.Length, keys.Select(k => new CaseIdentity(Scope, "editor", k)).Distinct().Count());
        Assert.NotEqual(Subject, new CaseIdentity(Scope, "editor", "case", "space"));
        Assert.NotEqual(Subject, new CaseIdentity(new("test", "other"), "editor", "case"));
        Assert.Throws<ArgumentException>(() => new CaseIdentity(Scope, "editor", "case", ""));
    }

    /// <summary>Rejects non-start data, mutations and conflicting command or binding evidence.</summary>
    [Fact]
    public void OnlyEquivalentIntentCanRecover()
    {
        var input = Input();
        Assert.Equal("invalid-start-input", Assert.Throws<ReleaseFailure>(() =>
            AdmissionCommand.Create(Subject, "review", "key", Input(WorkflowDataRole.Signal))).Code);
        var command = AdmissionCommand.Create(Subject, "review", "key", input);
        var altered = command.Input();
        altered[0] ^= 1;
        Assert.Equal(input.ToArray(), command.Input());
        Assert.Throws<WorkflowDataException>(() => WorkflowDataCodec.Decode(altered, input.Contract));
        var wrongCodec = System.Text.Encoding.UTF8.GetString(input.ToArray()).Replace("workflow-data/1", "workflow-data/2");
        Assert.Throws<WorkflowDataException>(() => WorkflowDataCodec.Decode(System.Text.Encoding.UTF8.GetBytes(wrongCodec), input.Contract));
        var placement = new PlacementDecision(new("pg_A", 7), 1);
        var receipt = new AdmissionReceipt(Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        AdmissionRecord Row(byte[] bytes) => new(Subject, "review", receipt, placement, null!, new(1, 1), 1, bytes);
        var root = new WorkflowCase(command, placement, Row(command.Input()));
        Assert.Equal(receipt, root.Recover(null));
        Assert.Equal(receipt, root.Recover(receipt.RunId));
        Assert.Equal("reconciliation-required", Assert.Throws<ReleaseFailure>(() => root.Recover(Guid.NewGuid())).Code);
        Assert.Equal("command-conflict", Assert.Throws<ReleaseFailure>(() => new WorkflowCase(command, null, null).Recover(receipt.RunId)).Code);
        Assert.Equal("command-conflict", Assert.Throws<ReleaseFailure>(() => new WorkflowCase(command, placement, Row(altered)).Recover(null)).Code);
        Assert.Throws<WorkflowDataException>(() => Row([]).ReadInput(input.Contract));
        Assert.Equal("corrupt-admission", Assert.Throws<ReleaseFailure>(() => new WorkflowCase(command,
            new(new("pg_B", 7), 1), Row(command.Input()))).Code);
    }
}

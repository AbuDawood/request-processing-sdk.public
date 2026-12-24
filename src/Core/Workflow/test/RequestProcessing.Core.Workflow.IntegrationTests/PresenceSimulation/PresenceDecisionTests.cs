using System.Text.Json;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using Xunit;

namespace RequestProcessing.Core.Workflow.IntegrationTests.PresenceSimulation;

/// <summary>Compares committed presence decisions and their recovery with the tracked P10 and R-17 examples.</summary>
public sealed class PresenceDecisionTests
{
    private static JsonDocument ReadCases(string file) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cases", file)));

    private static void VerifyCompletion(TaskInspection result, string outcome)
    {
        Assert.Equal(SimulationStatus.Completed, result.Status);
        Assert.Equal((1, 1, 1, 2), (result.ResolverCalls, result.OwnerCalls, result.Effects, result.Applications));
        var visits = result.Trace.Where(x => x.Event == "visit").ToArray();
        Assert.Equal(new[] { 1, 2, 3 }, visits.Select(x => x.Visit));
        Assert.Equal(new[] { 1, 1, 0 }, visits.Select(x => x.Activation));
        Assert.Equal(new[] { "waiting", "waiting", "completed" }, visits.Select(x => x.Status));
        Assert.Equal(new long[] { 9, 9, 10 }, visits.Select(x => x.Owner));
        Assert.Equal("applied", Assert.Single(result.Trace, x => x.Event == outcome).Status);
    }

    /// <summary>Checks that the manager can approve after an inactive deadline leaves the primary wait intact.</summary>
    /// <returns>Completes after matching every P10 state and the verified approval.</returns>
    [Fact]
    public async Task ManagerApprovalFollowsP10()
    {
        using var paths = ReadCases("paths.json");
        var path = paths.RootElement.EnumerateArray().Single(x => x.GetProperty("id").GetString() == "P10");
        var steps = path.GetProperty("steps");
        var profile = PresenceProfile.Load();
        var target = profile.Plan.Manifest.Target;
        Assert.Equal(path.GetProperty("release").GetString(), $"{target.Id}@{target.Version}");
        var scenario = PresenceScenario.Create(profile, ManagerStatus.Present);
        await using var session = await WorkflowCoreTaskSimulator.OpenAsync(profile.Plan, scenario);
        var routing = session.Inspection.Trace[^1];
        Assert.Equal(Assert.Single(steps[0].GetProperty("issue").EnumerateArray()).GetString(), profile.Plan.Resolver);
        Assert.Equal(steps[1].GetProperty("signal").GetString(), session.Answer!.Outcome);
        Assert.Equal(steps[1].GetProperty("disposition").GetString(), await session.DeliverAsync(session.Answer!));
        var assigned = session.Inspection;

        // An inactive timer has no native delivery, even when offered as an external fact.
        Assert.Equal(steps[2].GetProperty("timer").GetString(), scenario.Facts[0].Name);
        Assert.Equal("disabled", steps[2].GetProperty("disposition").GetString());
        Assert.Equal("denied", await session.FactAsync(0));
        Assert.Equal(assigned, session.Inspection);
        var afterProbe = session.Inspection.Trace[^1];
        var approval = PresenceScenario.Attempt(session, "manager-17", "approve");
        Assert.Equal("reserved", await session.ReserveAsync(approval));
        Assert.Equal(steps[3].GetProperty("disposition").GetString(), await session.CommitAsync(approval));
        VerifyCompletion(session.Inspection, steps[3].GetProperty("signal").GetString()!);

        var observed = new[] { routing, assigned.Trace[^1], afterProbe, session.Inspection.Trace[^1] };
        Assert.Equal(steps.EnumerateArray().Select(x => x.GetProperty("state").GetString()), observed.Select(x => x.State));
        Assert.Equal(steps.EnumerateArray().Select(x => x.GetProperty("openTask").GetString()),
            observed.Select(x => x.Activation == 0 ? null : $"T{x.Activation}"));
        Assert.Equal(steps.EnumerateArray().Select(x => x.GetProperty("assignment").GetString()),
            observed.Select(x => x.Assignment == 0 ? null : x.State));
    }

    /// <summary>Forces both pool reservation orders and recovers the single lost rejection reply.</summary>
    /// <param name="winner">First eligible administrator to reserve D-17.</param>
    /// <param name="other">Colleague competing for the same assignment.</param>
    /// <param name="hidden">When true only the original notification can resolve the hold.</param>
    /// <returns>Completes after checking R-17 and replaying the confirmation without another effect.</returns>
    [Theory]
    [InlineData("admin-a", "admin-b", false)]
    [InlineData("admin-b", "admin-a", true)]
    public async Task FallbackRejectionFollowsR17(string winner, string other, bool hidden)
    {
        using var inspection = ReadCases("inspection.json");
        var run = inspection.RootElement.GetProperty("runs").EnumerateArray().Single(x => x.GetProperty("runId").GetString() == "R-17");
        var expected = run.GetProperty("observations");
        var profile = PresenceProfile.Load();
        var scenario = PresenceScenario.Create(profile, ManagerStatus.Absent, new OwnerBehavior(LoseReply: true, HideReceipt: hidden));
        await using var session = await WorkflowCoreTaskSimulator.OpenAsync(profile.Plan, scenario);
        var routing = session.Inspection;
        Assert.Equal("fallbackAssigned", session.Answer!.Outcome);
        Assert.Equal("applied", await session.DeliverAsync(session.Answer!));
        var human = session.Inspection;
        foreach (var actor in new[] { winner, other })
        {
            Assert.Equal(new[] { "approve", "reject" }, (await session.ViewAsync(actor)).Order());
        }
        Assert.Equal(human, session.Inspection);

        var decision = PresenceScenario.Attempt(session, winner);
        var competing = PresenceScenario.Attempt(session, other, "approve", id: "D-18");
        Assert.Equal(expected[3].GetProperty("operationId").GetString(), decision.Id);
        Assert.Equal("reserved", await session.ReserveAsync(decision));
        var reserved = session.Inspection;
        Assert.Equal("conflict", await session.ReserveAsync(competing));
        Assert.Equal("uncertain", await session.CommitAsync(decision));
        var blocked = session.Inspection;
        var snapshot = JsonSerializer.Serialize(blocked);
        Assert.Equal((1, 1, 1), (blocked.OwnerCalls, blocked.Effects, blocked.Applications));
        Assert.Equal(SimulationStatus.Waiting, blocked.Status);
        Assert.Equal(9, blocked.Trace[^1].Owner);
        Assert.Empty(await session.ViewAsync(other));
        Assert.Equal("denied", await session.CommitAsync(competing));
        Assert.Equal("uncertain", await session.LookupAsync(winner, decision.Id));
        Assert.Equal("conflict", await session.ReserveAsync(competing));
        Assert.Equal("denied", await session.ReconcileAsync(other, decision.Id));
        if (hidden)
        {
            Assert.Equal("uncertain", await session.ReconcileAsync(winner, decision.Id));
        }
        Assert.Equal("applied", await session.ReconcileAsync(winner, decision.Id, notification: hidden));
        var completed = session.Inspection;
        VerifyCompletion(completed, "ownerRejected");
        Assert.Equal(expected[5].GetProperty("ownerRevision").GetInt64(), completed.Trace[^1].Owner);
        Assert.Equal(winner, (await session.AuditAsync(winner, decision.Id))!.Actor);
        Assert.Null(await session.AuditAsync(other, decision.Id));
        Assert.Equal("applied", await session.ReconcileAsync(winner, decision.Id, notification: true));
        Assert.Equal("applied", await session.ReconcileAsync(winner, decision.Id));
        Assert.Equal(completed, session.Inspection);
        Assert.Equal(snapshot, JsonSerializer.Serialize(blocked));
        Assert.DoesNotContain(winner, snapshot);
        Assert.DoesNotContain(decision.Input, snapshot);

        // Queued and running describe one routing checkpoint. Reservation and uncertainty retain the same fallback visit.
        var observed = new[] { routing, routing, human, reserved, blocked, completed }.Select(x => x.Trace[^1]).ToArray();
        Assert.Equal(expected[2].GetProperty("waitKind").GetString(), human.Trace[^1].Assignment > 0 ? "human" : null);
        Assert.Equal(expected[3].GetProperty("waitKind").GetString(), reserved.Trace[^1].Status == "reserved" ? "operation" : null);
        Assert.Equal(expected[4].GetProperty("status").GetString(), blocked.Trace[^1].Status == "uncertain" ? "blocked" : null);
        Assert.Equal(expected.EnumerateArray().Select(x => x.GetProperty("visit").GetInt32()), observed.Select(x => x.Visit));
        Assert.Equal(expected.EnumerateArray().Select(x => x.GetProperty("node").GetString()), observed.Select(x => x.State));
        Assert.Equal(expected.EnumerateArray().Select(x => x.GetProperty("taskId").GetString()),
            observed.Select(x => x.Activation == 0 ? null : $"T{x.Activation}"));
    }

    /// <summary>Reconciles D-17 after its scripted window without repeating the owner's decision.</summary>
    /// <returns>Completion after the original receipt advances the waiting visit exactly once.</returns>
    [Fact]
    public async Task D17RecoversOnlyFromTheOriginalOwnerReceipt()
    {
        using var cases = ReadCases("retries.json");
        var data = cases.RootElement;
        var operation = data.GetProperty("operations").EnumerateArray().Single(x => x.GetProperty("operationId").GetString() == "D-17");
        var policyId = operation.GetProperty("policy").GetString()!;
        var policy = data.GetProperty("policies").GetProperty(policyId);
        var attempt = Assert.Single(operation.GetProperty("attempts").EnumerateArray());
        var receipt = operation.GetProperty("resolution");
        var expected = operation.GetProperty("expected");
        var profile = PresenceProfile.Load();
        var target = profile.Plan.Manifest.Target;
        Assert.Equal(data.GetProperty("release").GetString(), $"{target.Id}@{target.Version}");
        Assert.Equal(profile.Plan.Command, operation.GetProperty("slot").GetString());
        Assert.Equal(data.GetProperty("operationPolicies").GetProperty(profile.Plan.Command).GetString(), policyId);
        Assert.Empty(policy.GetProperty("eligibleCodes").EnumerateArray());

        // The fixture supplies business instants. The synthetic owner drops the reply without sleeping.
        var start = attempt.GetProperty("startedAt").GetDateTimeOffset();
        var timeout = attempt.GetProperty("endedAt").GetDateTimeOffset();
        Assert.Equal(start.AddSeconds(policy.GetProperty("attemptTimeoutSeconds").GetInt32()), timeout);
        Assert.True(receipt.GetProperty("at").GetDateTimeOffset() > start.AddSeconds(policy.GetProperty("windowSeconds").GetInt32()));
        var scenario = PresenceScenario.Create(profile, ManagerStatus.Absent, new OwnerBehavior(LoseReply: true));
        await using var session = await WorkflowCoreTaskSimulator.OpenAsync(profile.Plan, scenario);
        Assert.Equal("applied", await session.DeliverAsync(session.Answer!));
        var decision = PresenceScenario.Attempt(session, id: operation.GetProperty("operationId").GetString()!);
        Assert.Equal(operation.GetProperty("visit").GetInt32(), session.Inspection.Trace[^1].Visit);
        Assert.Equal("reserved", await session.ReserveAsync(decision));
        var status = await session.CommitAsync(decision);
        Assert.Equal(attempt.GetProperty("outcome").GetString(), "decision." + status);
        Assert.Equal("reconcile", attempt.GetProperty("decision").GetString());
        var held = session.Inspection;
        Assert.Equal(SimulationStatus.Waiting, held.Status);
        Assert.Equal(attempt.GetProperty("number").GetInt32(), held.OwnerCalls);
        Assert.Equal("uncertain", await session.CommitAsync(decision));
        Assert.Equal(held, session.Inspection);

        Assert.Equal("owner-receipt", receipt.GetProperty("evidence").GetString());
        Assert.Equal("applied", await session.ReconcileAsync(decision.Actor, decision.Id));
        var settled = session.Inspection;
        VerifyCompletion(settled, "ownerRejected");
        Assert.Equal(receipt.GetProperty("ownerRevision").GetInt64(), settled.Trace[^1].Owner);
        Assert.Equal(expected.GetProperty("retries").GetInt32(), settled.OwnerCalls - held.OwnerCalls);
        Assert.Equal(policy.GetProperty("maxAttempts").GetInt32(), settled.OwnerCalls);
        Assert.Equal(expected.GetProperty("issueOpen").GetBoolean(), settled.Issue != null);
        var final = await session.LookupAsync(decision.Actor, decision.Id);
        Assert.Equal(expected.GetProperty("disposition").GetString(), final == "applied" ? "confirmed" : final);
        Assert.Equal("applied", await session.CommitAsync(decision));
        Assert.Equal(settled, session.Inspection);
    }

    /// <summary>Rejects an old revision or a contradictory fact before and after the original receipt closes the task.</summary>
    /// <param name="revision">Owner revision in the delayed notice.</param>
    /// <param name="outcome">Named fact offered for the rejection.</param>
    /// <returns>Completes once the receipt alone has confirmed the rejection.</returns>
    [Theory]
    [InlineData(9, "ownerRejected")]
    [InlineData(10, "ownerApproved")]
    public async Task InvalidNoticeCannotSettleOrReopenRejection(long revision, string outcome)
    {
        var profile = PresenceProfile.Load();
        var producer = profile.Plan.Bindings.Links[profile.Plan.Command].Binding;
        var scenario = PresenceScenario.Create(profile, ManagerStatus.Absent, new OwnerBehavior(LoseReply: true)
        {
            Notification = new TaskFact("notice-17", outcome, producer, 2, 1, revision, "employee-17")
        });
        await using var session = await WorkflowCoreTaskSimulator.OpenAsync(profile.Plan, scenario);
        Assert.Equal("applied", await session.DeliverAsync(session.Answer!));
        var decision = PresenceScenario.Attempt(session);
        Assert.Equal("reserved", await session.ReserveAsync(decision));
        Assert.Equal("uncertain", await session.CommitAsync(decision));
        var held = session.Inspection;
        Assert.Equal("conflict", await session.ReconcileAsync(decision.Actor, decision.Id, notification: true));
        Assert.Equal(held, session.Inspection);
        Assert.Equal("uncertain", await session.LookupAsync(decision.Actor, decision.Id));
        Assert.Equal("applied", await session.ReconcileAsync(decision.Actor, decision.Id));
        var completed = session.Inspection;
        Assert.Equal("conflict", await session.ReconcileAsync(decision.Actor, decision.Id, notification: true));
        Assert.Equal(completed, session.Inspection);
        VerifyCompletion(completed, "ownerRejected");
    }
}

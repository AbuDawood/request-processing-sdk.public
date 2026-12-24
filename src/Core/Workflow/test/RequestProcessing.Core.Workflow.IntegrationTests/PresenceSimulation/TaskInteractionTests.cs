using System.Text.Json;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using Xunit;

namespace RequestProcessing.Core.Workflow.IntegrationTests.PresenceSimulation;

/// <summary>Exercises the authenticated embedded client over a real scripted presence task.</summary>
public sealed class TaskInteractionTests
{
    private sealed class Caller(Func<IngressIdentity> identity) : IIngressAuthority
    {
        /// <summary>Supplies only the trusted test host's current principal.</summary>
        /// <returns>Live caller and allocation.</returns>
        public IngressIdentity Authenticate() => identity();

        /// <summary>Disallows caller-selected diagnostic context.</summary>
        /// <param name="identity">Authenticated actor.</param>
        /// <param name="correlation">Untrusted correlation candidate.</param>
        /// <returns>False for this task-only fixture.</returns>
        public bool AcceptCorrelation(IngressIdentity identity, string correlation) => false;
    }

    private static IngressIdentity Reviewer(string actor) => new(new("test", "portal"), "attendance", actor, "host", 1, "north");

    private static WorkflowInteraction Client(TaskInteractionAdapter adapter, string actor) =>
        new(new Caller(() => Reviewer(actor)), adapter);

    private static async Task Refuse(string code, Func<Task> operation) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<ReleaseFailure>(operation)).Code);

    /// <summary>Refuses fabricated observations, exchanged principals and mismatched session installations.</summary>
    /// <returns>Completion with no owner call from either session.</returns>
    [Fact]
    public async Task ObservationsStayBoundToTheLiveReviewerAndOriginalSession()
    {
        var profile = PresenceProfile.Load();
        var scenario = PresenceScenario.Create(profile, ManagerStatus.Absent);
        await using var session = await WorkflowCoreTaskSimulator.OpenAsync(profile.Plan, scenario);
        var adapter = new TaskInteractionAdapter(session, "north", "attendance", profile.RejectReasonMax);
        var current = Reviewer("admin-a");
        var client = new WorkflowInteraction(new Caller(() => current), adapter);
        Assert.Null(await client.ViewAsync());
        Assert.Equal("applied", await session.DeliverAsync(session.Answer!));
        var view = Assert.IsType<InteractionView>(await client.ViewAsync());
        Assert.Equal((session.Run, profile.Plan.Key, 2, 1, 3L, 9L),
            (view.Run, view.TaskKey, view.Visit, view.Activation, view.Assignment, view.OwnerRevision));
        Assert.Equal(new[] { "approve", "reject" }, view.Actions.Order());
        var decision = new InteractionDecision(view, "D-17", "reject", "private-reason");
        var original = current;
        foreach (var invalid in new[]
        {
            original with { Tenant = "south" }, original with { Owner = "foreign" },
            original with { Scope = new ReleaseScope("test", "other") }
        })
        {
            current = invalid;
            await Refuse("admission-forbidden", () => client.ViewAsync());
            await Refuse("admission-forbidden", () => client.DecideAsync(decision));
            await Refuse("admission-forbidden", () => client.LookupAsync(decision.AttemptId));
        }
        current = Reviewer("admin-b");
        Assert.NotNull(await client.ViewAsync());
        await Refuse("admission-forbidden", () => client.DecideAsync(decision));
        current = original with
        {
            Revision = 2
        };
        await Refuse("admission-forbidden", () => client.DecideAsync(decision));
        current = original;
        var forged = new InteractionView(session.Run, view.TaskKey, 2, 1, 2, 8, ["approve", "reject"]);
        await Refuse("admission-forbidden", () => client.DecideAsync(decision with { View = forged }));
        await Refuse("admission-forbidden", () => client.DecideAsync(decision with { Action = "return" }));
        Assert.Throws<ReleaseFailure>(() => new TaskInteractionAdapter(session, "south", "attendance", profile.RejectReasonMax));
        Assert.Throws<ReleaseFailure>(() => new TaskInteractionAdapter(session, "north", "foreign", profile.RejectReasonMax));
        Assert.Throws<ReleaseFailure>(() => new TaskInteractionAdapter(session, "north", "attendance", 4096));
        Assert.Null(await Client(adapter, "visitor").ViewAsync());

        await using var other = await WorkflowCoreTaskSimulator.OpenAsync(profile.Plan, scenario);
        Assert.Equal("applied", await other.DeliverAsync(other.Answer!));
        var second = Client(new TaskInteractionAdapter(other, "north", "attendance", profile.RejectReasonMax), original.Actor);
        await Refuse("admission-forbidden", () => second.DecideAsync(decision));
        await session.AdvanceAccessAsync();
        Assert.Null(await client.ViewAsync());
        Assert.Equal("denied", (await client.DecideAsync(decision)).Status);
        Assert.Equal((0, 0), (session.Inspection.OwnerCalls, other.Inspection.OwnerCalls));
        var visible = JsonSerializer.Serialize(view);
        Assert.DoesNotContain(original.Actor, visible);
        Assert.DoesNotContain("example.presence-admins", visible);
        Assert.DoesNotContain(decision.Input, decision.ToString());
    }

    /// <summary>Rejects an identity change at dispatch without stranding an unissued choice.</summary>
    /// <returns>Completion after a different authorized reviewer can act with no prior owner effect.</returns>
    [Fact]
    public async Task AuthorityLostAfterReservationCannotDispatchOrBlockTheNextReviewer()
    {
        var profile = PresenceProfile.Load();
        await using var session = await WorkflowCoreTaskSimulator.OpenAsync(profile.Plan, PresenceScenario.Create(profile, ManagerStatus.Absent));
        Assert.Equal("applied", await session.DeliverAsync(session.Answer!));
        var adapter = new TaskInteractionAdapter(session, "north", "attendance", profile.RejectReasonMax);
        var client = new WorkflowInteraction(new Caller(() =>
            Reviewer(session.Inspection.Trace[^1].Status == "reserved" ? "admin-b" : "admin-a")), adapter);
        var view = Assert.IsType<InteractionView>(await client.ViewAsync());
        var decision = new InteractionDecision(view, "D-17", "reject", "private-reason");
        await Refuse("admission-forbidden", () => client.DecideAsync(decision));
        Assert.Equal((0, 0), (session.Inspection.OwnerCalls, session.Inspection.Effects));
        Assert.NotNull(await Client(adapter, "admin-b").ViewAsync());
        Assert.Equal("refused", (await Client(adapter, "admin-a").LookupAsync("D-17"))!.Status);
    }

    /// <summary>Enforces the trusted scalar limit and the independent pinned UTF-8 byte limit.</summary>
    /// <param name="relaxed">Whether a more generous host bound leaves only the contract byte check.</param>
    /// <returns>Completion after one decision at the multibyte boundary.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothInputBudgetsApplyBeforeReservation(bool relaxed)
    {
        var profile = PresenceProfile.Load();
        await using var session = await WorkflowCoreTaskSimulator.OpenAsync(profile.Plan, PresenceScenario.Create(profile, ManagerStatus.Absent));
        Assert.Equal("applied", await session.DeliverAsync(session.Answer!));
        var limit = relaxed ? profile.RejectReasonMax + 1 : profile.RejectReasonMax;
        var client = Client(new TaskInteractionAdapter(session, "north", "attendance", limit), "admin-a");
        var view = Assert.IsType<InteractionView>(await client.ViewAsync());
        var boundary = string.Concat(Enumerable.Repeat("\U0001F4CB", profile.RejectReasonMax));
        var choice = new InteractionDecision(view, "D-17", "reject", boundary);
        var excess = relaxed ? boundary + "x" : new string('x', profile.RejectReasonMax + 1);
        foreach (var invalid in new[] { "", "  ", "\uD800", excess, new string('x', 4097) })
        {
            await Refuse("invalid-ingress", () => client.DecideAsync(choice with { Input = invalid }));
        }
        await Refuse("invalid-ingress", () => client.DecideAsync(choice with { AttemptId = new string('x', 65) }));
        await Refuse("invalid-ingress", () => client.LookupAsync(""));
        Assert.Equal(0, session.Inspection.OwnerCalls);
        Assert.Equal("applied", (await client.DecideAsync(choice)).Status);
        Assert.Equal(1, session.Inspection.Effects);
    }

    /// <summary>Keeps a committed owner decision recoverable if the caller cancels during native confirmation.</summary>
    /// <returns>Completion after the original receipt and sole terminal transition have been verified.</returns>
    [Fact]
    public async Task CancellingConfirmationAfterOwnerCommitCannotStrandTheDecision()
    {
        var profile = PresenceProfile.Load();
        var scenario = PresenceScenario.Create(profile, ManagerStatus.Absent, new OwnerBehavior(LoseReply: true));
        await using var session = await WorkflowCoreTaskSimulator.OpenAsync(profile.Plan, scenario);
        Assert.Equal("applied", await session.DeliverAsync(session.Answer!));
        var adapter = new TaskInteractionAdapter(session, "north", "attendance", profile.RejectReasonMax);
        var client = Client(adapter, "admin-a");
        var view = Assert.IsType<InteractionView>(await client.ViewAsync());
        var decision = new InteractionDecision(view, "D-17", "reject", "private-reason");
        using var cancelled = new CancellationTokenSource();
        var beforeSend = new WorkflowInteraction(new Caller(() =>
        {
            if (session.Inspection.Trace[^1].Status == "reserved")
            {
                cancelled.Cancel();
            }
            return Reviewer("admin-a");
        }), adapter);
        var unsent = decision with
        {
            AttemptId = "D-before"
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => beforeSend.DecideAsync(unsent, cancelled.Token));
        Assert.Equal("refused", (await client.LookupAsync(unsent.AttemptId))!.Status);
        Assert.Equal((0, 0), (session.Inspection.OwnerCalls, session.Inspection.Effects));

        Assert.Equal("uncertain", (await client.DecideAsync(decision)).Status);
        Assert.Equal((1, 1), (session.Inspection.OwnerCalls, session.Inspection.Effects));
        using var interrupted = new CancellationTokenSource();
        var checks = 0;
        var reader = new WorkflowInteraction(new Caller(() =>
        {
            // Authentication, boundary check, then live reviewer verification under the session gate.
            if (++checks == 3)
            {
                interrupted.Cancel();
            }
            return Reviewer("admin-a");
        }), adapter);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReconcileAsync(decision.AttemptId, interrupted.Token));
        var receipt = new InteractionReceipt(decision.AttemptId, "applied");
        Assert.Equal(receipt, await client.LookupAsync(decision.AttemptId));
        Assert.Equal(receipt, await client.ReconcileAsync(decision.AttemptId));
        Assert.Equal(receipt, await client.DecideAsync(decision));
        Assert.Equal(SimulationStatus.Completed, session.Inspection.Status);
        Assert.Equal((1, 1, 2), (session.Inspection.OwnerCalls, session.Inspection.Effects, session.Inspection.Applications));
    }

    /// <summary>Competes for one decision and recovers its lost acknowledgement without replaying the owner call.</summary>
    /// <param name="hidden">Withhold the receipt until the original authenticated owner notification arrives.</param>
    /// <returns>Completion with one effect, one confirmation and permission-checked replay.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveryOnlyChecksTheWinningHumanDecision(bool hidden)
    {
        var profile = PresenceProfile.Load();
        var scenario = PresenceScenario.Create(profile, ManagerStatus.Absent, new OwnerBehavior(LoseReply: true, HideReceipt: hidden));
        await using var session = await WorkflowCoreTaskSimulator.OpenAsync(profile.Plan, scenario);
        Assert.Equal("applied", await session.DeliverAsync(session.Answer!));
        var adapter = new TaskInteractionAdapter(session, "north", "attendance", profile.RejectReasonMax);
        var clients = new[] { Client(adapter, "admin-a"), Client(adapter, "admin-b") };
        var choices = new[]
        {
            new InteractionDecision((await clients[0].ViewAsync())!, "D-17", "reject", "private-reason"),
            new InteractionDecision((await clients[1].ViewAsync())!, "D-18", "approve", "approve")
        };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<InteractionReceipt> Submit(int index)
        {
            await start.Task;
            return await clients[index].DecideAsync(choices[index]);
        }
        var race = Task.WhenAll(Submit(0), Submit(1));
        start.SetResult();
        var receipts = await race;
        var winner = Array.FindIndex(receipts, r => r.Status == "uncertain");
        Assert.InRange(winner, 0, 1);
        Assert.Equal("conflict", receipts[1 - winner].Status);
        var client = clients[winner];
        var choice = choices[winner];
        var id = choice.AttemptId;
        Assert.Equal((1, 1, 1), (session.Inspection.OwnerCalls, session.Inspection.Effects, session.Inspection.Applications));
        Assert.Null(await clients[1 - winner].ViewAsync());
        Assert.Null(await clients[1 - winner].LookupAsync(id));
        Assert.Equal("denied", (await clients[1 - winner].ReconcileAsync(id)).Status);
        Assert.Equal(receipts[winner], await client.LookupAsync(id));
        Assert.Equal(receipts[winner], await client.DecideAsync(choice));
        Assert.Equal("conflict", (await client.DecideAsync(choice with
        {
            Input = "changed"
        })).Status);
        if (hidden)
        {
            Assert.Equal("uncertain", (await client.ReconcileAsync(id)).Status);
            Assert.Equal(SimulationStatus.Waiting, session.Inspection.Status);
            Assert.Equal("applied", await session.ReconcileAsync(winner == 0 ? "admin-a" : "admin-b", id, notification: true));
        }
        var settled = new InteractionReceipt(id, "applied");
        Assert.Equal(settled, await client.ReconcileAsync(id));
        Assert.Equal(settled, await client.DecideAsync(choice));
        Assert.Equal(settled, await client.LookupAsync(id));
        Assert.Equal(SimulationStatus.Completed, session.Inspection.Status);
        Assert.Equal((1, 1, 2), (session.Inspection.OwnerCalls, session.Inspection.Effects, session.Inspection.Applications));
        await session.AdvanceAccessAsync();
        await session.AdvanceAccessAsync();
        Assert.Null(await client.LookupAsync(id));
        Assert.Equal("denied", (await client.ReconcileAsync(id)).Status);
        Assert.Equal("denied", (await client.DecideAsync(choice)).Status);
    }
}

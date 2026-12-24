using System.Diagnostics;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Simulation;
using Xunit;
using Xunit.Abstractions;

namespace RequestProcessing.Core.Workflow.IntegrationTests.PresenceSimulation;

/// <summary>Exercises synthetic referral identity, routing and host isolation through native tasks.</summary>
/// <param name="output">Records local observation times without publishing a latency target.</param>
public sealed class PresenceReferralTests(ITestOutputHelper output)
{
    private static readonly MovementAssessment Referral = new("M-17", "request-17", 9, ManagerStatus.Absent, Detection.Referred);

    /// <summary>Leaves clear, recorded-only and unavailable assessments with the owner.</summary>
    /// <returns>Completes after checking that no native session was admitted.</returns>
    [Fact]
    public async Task OnlyReferralsOpenTasks()
    {
        await using var host = new PresenceHost(PresenceProfile.Load());
        foreach (var result in new[] { Detection.Clear, Detection.Recorded, Detection.Unavailable })
        {
            Assert.Null(await host.DeliverAsync(result.ToString(), Referral with
            {
                Result = result
            }));
        }
        Assert.Equal(0, host.Count);
    }

    /// <summary>Requires a verified first wait before a referral can return a reusable receipt.</summary>
    /// <returns>Completes once the same delivery succeeds after the initial fault.</returns>
    [Fact]
    public async Task MissingSubscriptionCannotPoisonARetry()
    {
        await using var host = new PresenceHost(PresenceProfile.Load());
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.DeliverAsync("event-1", Referral, missingSubscription: true));
        Assert.Equal(0, host.Count);
        var accepted = Assert.IsType<PresenceReview>(await host.DeliverAsync("event-1", Referral));
        Assert.NotNull(accepted.Appearance);
        Assert.Same(accepted, await host.DeliverAsync("alias", Referral));
        Assert.Equal(1, host.Count);
    }

    /// <summary>Recovers a single fallback receipt during concurrent delivery and after settlement.</summary>
    /// <returns>Completes after verifying the original binding, timing and terminal checkpoint.</returns>
    [Fact]
    public async Task ReplacementDeliveriesPreserveTheOriginalReview()
    {
        await using var host = new PresenceHost(PresenceProfile.Load());
        var start = Stopwatch.GetTimestamp();
        var deliveries = await Task.WhenAll(host.DeliverAsync("event-1", Referral),
            host.DeliverAsync("event-1", Referral), host.DeliverAsync("event-2", Referral));
        var review = Assert.IsType<PresenceReview>(deliveries[0]);
        Assert.All(deliveries, item => Assert.Same(review, item));
        Assert.Equal(1, host.Count);
        Assert.Equal("request-17", review.Referral.Request);
        Assert.Equal(9, review.Referral.Revision);
        Assert.Equal("presence", review.Workload);
        Assert.Equal(new PlacementRef("pg_A", 6), review.Group);
        Assert.Equal(new ReleaseKey("attendance.presence", 2), review.Release);
        Assert.True(review.Appearance.HasValue);
        var elapsed = review.Appearance.Value;
        Assert.InRange(elapsed, TimeSpan.Zero, Stopwatch.GetElapsedTime(start));
        output.WriteLine($"Referral to first authorized fallback view took {elapsed.TotalMilliseconds:F2} ms.");

        var session = review.Session;
        Assert.Equal(session.Run, review.Receipt.RunId);
        Assert.Equal("fallback", session.Inspection.Trace[^1].State);
        Assert.Equal(9, session.Inspection.Trace[^1].Owner);
        Assert.Contains("reject", await session.ViewAsync("admin-a"));
        var attempt = PresenceScenario.Attempt(session);
        Assert.Equal("reserved", await session.ReserveAsync(attempt));
        Assert.Equal("applied", await session.CommitAsync(attempt));
        var terminal = session.Inspection;
        Assert.Equal(SimulationStatus.Completed, terminal.Status);
        Assert.Equal((1, 1, 1, 2), (terminal.ResolverCalls, terminal.OwnerCalls, terminal.Effects, terminal.Applications));
        var delayed = Assert.IsType<PresenceReview>(await host.DeliverAsync("event-3", Referral));
        Assert.Same(review.Receipt, delayed.Receipt);
        Assert.Equal(terminal, delayed.Session.Inspection);
    }

    /// <summary>Rejects conflicting identities and prevents later appointment from moving the original task.</summary>
    /// <returns>Completes after checking both the original fallback and an independent manager review.</returns>
    [Fact]
    public async Task ConflictsCannotReassignOrMergeMovements()
    {
        await using var host = new PresenceHost(PresenceProfile.Load());
        var original = Assert.IsType<PresenceReview>(await host.DeliverAsync("event-1", Referral));
        Assert.Same(original, await host.DeliverAsync("alias", Referral));
        var newer = Referral with
        {
            Movement = "M-18",
            Request = "request-18",
            Manager = ManagerStatus.Present
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.DeliverAsync("alias", newer));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.DeliverAsync("other", newer with
        {
            Request = Referral.Request
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.DeliverAsync("new-key", Referral with
        {
            Request = newer.Request
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.DeliverAsync("revision", Referral with
        {
            Revision = 10
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.DeliverAsync("appointment", Referral with
        {
            Manager = ManagerStatus.Present
        }));
        Assert.Equal(1, host.Count);
        var second = Assert.IsType<PresenceReview>(await host.DeliverAsync("event-2", newer));
        Assert.Equal(2, host.Count);
        Assert.NotEqual(original.Receipt.RunId, second.Receipt.RunId);
        Assert.Equal("primary", second.Session.Inspection.Trace[^1].State);
        Assert.Contains("approve", await second.Session.ViewAsync("manager-17"));
        Assert.Empty(await second.Session.ViewAsync("admin-a"));
        await original.Session.AdvanceAccessAsync();
        Assert.Empty(await original.Session.ViewAsync("manager-17"));
        Assert.Contains("approve", await original.Session.ViewAsync("admin-b"));
        Assert.Equal("fallback", original.Session.Inspection.Trace[^1].State);
        Assert.Equal(1, original.Session.Inspection.ResolverCalls);
    }

    /// <summary>Runs identical keys in parallel without letting a failed lookup inherit another host's grant.</summary>
    /// <returns>Completes after verifying both native sessions have been disposed.</returns>
    [Fact]
    public async Task FailedLookupStaysRestrictedBesideAnIndependentHost()
    {
        var profile = PresenceProfile.Load();
        PresenceReview pending;
        PresenceReview assigned;
        await using (var left = new PresenceHost(profile))
        await using (var right = new PresenceHost(profile))
        {
            var pair = await Task.WhenAll(left.DeliverAsync("event-1", Referral with
            {
                Manager = ManagerStatus.Unknown
            }),
                right.DeliverAsync("event-1", Referral));
            pending = Assert.IsType<PresenceReview>(pair[0]);
            assigned = Assert.IsType<PresenceReview>(pair[1]);
            Assert.NotEqual(pending.Receipt.RunId, assigned.Receipt.RunId);
            Assert.Equal(pending.Session.Inspection.Pins, assigned.Session.Inspection.Pins);
            Assert.Null(pending.Appearance);
            Assert.NotNull(assigned.Appearance);
            Assert.Empty(await pending.Session.ViewAsync("manager-17"));
            Assert.Empty(await pending.Session.ViewAsync("admin-a"));
            Assert.Contains("reject", await assigned.Session.ViewAsync("admin-a"));
            Assert.Equal("denied", await pending.Session.ReserveAsync(PresenceScenario.Attempt(pending.Session)));
            var view = pending.Session.Inspection;
            Assert.Equal("routing", view.Trace[^1].State);
            Assert.Equal("awaiting-resolver", view.Issue);
            Assert.Equal((1, 0, 0, 0), (view.ResolverCalls, view.OwnerCalls, view.Effects, view.Applications));
        }
        Assert.True(pending.Session.Inspection.Disposed);
        Assert.True(assigned.Session.Inspection.Disposed);
    }
}

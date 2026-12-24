using System.Diagnostics;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

namespace RequestProcessing.Core.Workflow.IntegrationTests.PresenceSimulation;

/// <summary>Distinguishes referrals from results that stay with the scripted owner.</summary>
internal enum Detection
{
    /// <summary>No indicator was present.</summary>
    Clear,
    /// <summary>Evidence was recorded without referral.</summary>
    Recorded,
    /// <summary>Detection failed and the owner must retry.</summary>
    Unavailable,
    /// <summary>The owner requested a human decision.</summary>
    Referred
}

/// <summary>Captures immutable synthetic facts independently of transport delivery.</summary>
/// <param name="Movement">Opaque subject within the scripted owner.</param>
/// <param name="Request">Stable referral key across message replacements.</param>
/// <param name="Revision">Original owner revision.</param>
/// <param name="Manager">Lookup result at referral.</param>
/// <param name="Result">Owner's assessment without restricted evidence.</param>
internal sealed record MovementAssessment(string Movement, string Request, long Revision, ManagerStatus Manager, Detection Result);

/// <summary>Retains the first simulated binding and its private native task for retries.</summary>
/// <param name="Referral">Original routing facts.</param>
/// <param name="Receipt">Private run and first acceptance time.</param>
/// <param name="Workload">Trusted route coordinate.</param>
/// <param name="Group">Logical placement label only.</param>
/// <param name="Release">Release selected by the verified manifest.</param>
/// <param name="Appearance">Time until the first actionable view, absent while restricted.</param>
/// <param name="Session">Native host owned by the fixture.</param>
internal sealed record PresenceReview(MovementAssessment Referral, AdmissionReceipt Receipt, string Workload,
    PlacementRef Group, ReleaseKey Release, TimeSpan? Appearance, HumanTaskSession Session);

/// <summary>Admits referrals from one scripted producer for a single purpose in memory.</summary>
/// <param name="profile">Pinned presence release shared by independent sessions.</param>
internal sealed class PresenceHost(PresenceProfile profile) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, MovementAssessment> _messages = new(StringComparer.Ordinal);
    private readonly Dictionary<CaseIdentity, PresenceReview> _reviews = [];

    /// <summary>Counts distinct movements with an admitted task, including completed ones.</summary>
    internal int Count => _reviews.Count;

    /// <summary>Admits a movement once or recovers its original review on equivalent delivery.</summary>
    /// <param name="message">Identity of this transport delivery.</param>
    /// <param name="assessment">Facts supplied by the scripted owner.</param>
    /// <param name="missingSubscription">Remove the initial native subscription for a failed-start control.</param>
    /// <returns>The original review or null when no referral was made.</returns>
    /// <exception cref="InvalidOperationException">A key conflicts, the revision is unsupported or a required wait is unconfirmed.</exception>
    internal async Task<PresenceReview?> DeliverAsync(string message, MovementAssessment assessment, bool missingSubscription = false)
    {
        var start = Stopwatch.GetTimestamp();
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        ArgumentException.ThrowIfNullOrWhiteSpace(assessment.Request);
        await _gate.WaitAsync();
        try
        {
            if (_messages.TryGetValue(message, out var previous) && previous != assessment)
            {
                throw new InvalidOperationException("Conflicting delivery.");
            }
            if (assessment.Result != Detection.Referred)
            {
                _messages[message] = assessment;
                return null;
            }

            var identity = new CaseIdentity(profile.Plan.Manifest.Route.Scope, "attendance", assessment.Movement, "movement");
            if (_reviews.TryGetValue(identity, out var review))
            {
                if (review.Referral != assessment)
                {
                    throw new InvalidOperationException("Conflicting referral for this movement.");
                }
            }
            else
            {
                if (_reviews.Values.Any(item => item.Referral.Request == assessment.Request))
                {
                    throw new InvalidOperationException("Request already belongs to another movement.");
                }
                review = await OpenAsync(assessment, start, missingSubscription);
                _reviews.Add(identity, review);
            }
            _messages[message] = assessment;
            return review;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<PresenceReview> OpenAsync(MovementAssessment assessment, long start, bool missingSubscription)
    {
        var scenario = PresenceScenario.Create(profile, assessment.Manager) with
        {
            MissingSubscription = missingSubscription
        };
        if (assessment.Revision != scenario.OwnerRevision)
        {
            throw new InvalidOperationException("Unexpected owner revision.");
        }
        var session = await WorkflowCoreTaskSimulator.OpenAsync(profile.Plan, scenario);
        try
        {
            if (session.Inspection.Status != SimulationStatus.Waiting ||
                session.Inspection.Trace[^1] is not { State: "routing", Visit: 1, Activation: 1 })
            {
                throw new InvalidOperationException("The initial task was not confirmed.");
            }
            var receipt = new AdmissionReceipt(session.Run, DateTimeOffset.UtcNow);
            TimeSpan? appearance = null;
            if (session.Answer is { } answer)
            {
                var reviewer = assessment.Manager == ManagerStatus.Present ? "manager-17" : "admin-a";
                if (await session.DeliverAsync(answer) != "applied")
                {
                    throw new InvalidOperationException("The assigned task was not confirmed.");
                }
                if (!(await session.ViewAsync(reviewer)).IsEmpty)
                {
                    appearance = Stopwatch.GetElapsedTime(start);
                }
            }
            var manifest = profile.Plan.Manifest;
            return new(assessment, receipt, manifest.Route.Coordinate, new("pg_A", 6), manifest.Target, appearance, session);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>Shuts down each distinct private host after all scripted deliveries have finished.</summary>
    /// <returns>Completes after the native hosts release their resources.</returns>
    public async ValueTask DisposeAsync()
    {
        _gate.Dispose();
        await Task.WhenAll(_reviews.Values.Select(review => review.Session.DisposeAsync().AsTask()));
    }
}

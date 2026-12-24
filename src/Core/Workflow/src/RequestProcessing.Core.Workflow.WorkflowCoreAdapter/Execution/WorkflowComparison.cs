using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Simulation;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>Supplies a synthetic reply at a specified instant, or advances the clock when the reply fields are absent.</summary>
/// <param name="AtUtc">Inclusive clock target for this step.</param>
/// <param name="Slot">Expected outstanding request slot.</param>
/// <param name="Fact">Scripted outcome of that request.</param>
/// <param name="Assignment">Assignment returned by the scripted producer.</param>
public sealed record TimedPreviewStep(DateTimeOffset AtUtc, string? Slot = null, string? Fact = null,
    AssignmentEvidence? Assignment = null);

/// <summary>Freezes one synthetic review scenario without any expected states or live service implementations.</summary>
/// <param name="RoundStartedAt">Trusted UTC start of the first round.</param>
/// <param name="Steps">Chronological replies and sample instants.</param>
/// <param name="Grants">Synthetic authorization answers for detached approval probes.</param>
public sealed record TimedPreviewScript(DateTimeOffset RoundStartedAt, ImmutableArray<TimedPreviewStep> Steps,
    ImmutableArray<TaskGrant> Grants);

/// <summary>Associates an observed checkpoint with the input or elapsed instant that exposed it.</summary>
/// <param name="Step">One-based input index, zero for startup. Intervening timer firings share the next input index.</param>
/// <param name="AtUtc">Scenario clock instant when applicable.</param>
/// <param name="State">Observed authored state.</param>
/// <param name="Visit">Ordinal of the observed native occurrence, unchanged while sampling a wait.</param>
/// <param name="VisitId">Opaque occurrence from the native trace.</param>
/// <param name="FromState">Previous state for an observed transition.</param>
/// <param name="Signal">Applied edge label, absent for an unchanged visit.</param>
/// <param name="SourcePath">Authored JSON Pointer of the applied edge or sampled state.</param>
/// <param name="Checkpoint">Observed waiting or completed checkpoint.</param>
/// <param name="Disposition">Applied input, unchanged sample or unhandled input.</param>
/// <param name="AnchorUtc">Original anchor of the review deadline, retained after firing.</param>
/// <param name="DueUtc">Original computed due instant, retained after firing.</param>
/// <param name="TransferIntents">Cumulative unique transfer requests issued at committed transitions.</param>
/// <param name="Actionable">Current state if a synthetic grant permits an approval probe.</param>
/// <param name="PendingSlot">Outstanding scripted request, if any.</param>
/// <param name="AssignmentRevision">Assignment revision confirmed at this visit, if any.</param>
public sealed record ComparisonSample(int Step, DateTimeOffset? AtUtc, string State, int Visit, string VisitId,
    string? FromState, string? Signal, string SourcePath, string Checkpoint, string Disposition,
    DateTimeOffset? AnchorUtc, DateTimeOffset? DueUtc, int TransferIntents, string? Actionable,
    string? PendingSlot, long? AssignmentRevision);

/// <summary>Reports a single private host's evidence at the end of its script.</summary>
/// <param name="Native">Status, trace and exact compiler, adapter and engine identity.</param>
/// <param name="Samples">Observed checkpoints and intervening timer firings.</param>
/// <param name="Deployment">Independent executable pin of a verified timed profile.</param>
public sealed record ComparedExecution(SimulationResult Native, ImmutableArray<ComparisonSample> Samples, DeploymentPin? Deployment);

/// <summary>Compares observed behavior independently of each host's private visit identifiers.</summary>
/// <param name="Before">First private execution.</param>
/// <param name="After">Second private execution.</param>
/// <param name="FirstDifference">Zero-based sample index, absent when equivalent or either execution was incomplete.</param>
/// <param name="ScenarioDigest">Digest of the frozen script shared by both hosts.</param>
public sealed record ExecutionComparison(ComparedExecution Before, ComparedExecution After, int? FirstDifference, string ScenarioDigest);

/// <summary>Rehearses two checked releases on separate in-memory Workflow Core hosts with no live business services.</summary>
public static class WorkflowComparison
{
    /// <summary>Offers the same editor signals to two service-free compilations.</summary>
    /// <param name="before">First successful service-free compilation.</param>
    /// <param name="after">Second successful service-free compilation.</param>
    /// <param name="signals">Ordered inputs without expected destinations.</param>
    /// <param name="timeout">Wall-clock observation limit per checkpoint.</param>
    /// <param name="cancellationToken">Cancels observation and closes private hosts.</param>
    /// <returns>Both execution traces and their first observable difference.</returns>
    public static async Task<ExecutionComparison> CompareAsync(CompilationResult before, CompilationResult after,
        IReadOnlyList<string> signals, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signals);
        var first = before?.Plan ?? throw new ArgumentException("A valid compilation is required.", nameof(before));
        var second = after?.Plan ?? throw new ArgumentException("A valid compilation is required.", nameof(after));
        var inputs = signals.ToImmutableArray();
        if (inputs.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("A signal name is required.", nameof(signals));
        }
        var simulator = new WorkflowCoreSimulator(timeout);
        async Task<ComparedExecution> RunAsync(WorkflowPlan plan)
        {
            var native = await simulator.SimulateAsync(plan, inputs, cancellationToken);
            var samples = ImmutableArray.CreateBuilder<ComparisonSample>();
            int visit = 0;
            for (var index = 0; index < native.Observations.Count; index++)
            {
                var previous = index == 0 ? null : native.Observations[index - 1];
                var current = native.Observations[index];
                if (previous?.VisitId != current.VisitId)
                {
                    visit++;
                }
                var moved = previous != null && previous.VisitId != current.VisitId;
                var signal = moved ? inputs[index - 1] : null;
                var path = moved ? previous!.SourcePath + "/when/" + signal : current.SourcePath;
                samples.Add(new(index, null, current.State, visit, current.VisitId, moved ? previous!.State : null,
                    signal, path, current.Checkpoint, current.Disposition, null, null, 0, null, null, null));
            }
            return new(native, samples.ToImmutable(), null);
        }
        return Compare(await RunAsync(first), await RunAsync(second), Digest(new
        {
            format = "signals/1",
            inputs
        }));
    }

    /// <summary>Runs a scripted resolver and deadline-driven transfer with a separate UTC clock per host.</summary>
    /// <param name="before">First verified timed installation.</param>
    /// <param name="after">Second verified timed installation.</param>
    /// <param name="script">Synthetic clock, producer replies and approval grants.</param>
    /// <param name="timeout">Wall-clock observation limit per checkpoint.</param>
    /// <param name="cancellationToken">Cancels observation and closes private hosts.</param>
    /// <returns>Both traces including verified transfer intent counts and actionability observations.</returns>
    public static async Task<ExecutionComparison> CompareAsync(VerifiedTimedPlan before, VerifiedTimedPlan after,
        TimedPreviewScript script, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        TimedPreviewSession.Validate(script);
        var limit = timeout ?? TimeSpan.FromSeconds(5);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, TimeSpan.FromMilliseconds(uint.MaxValue - 1));
        var first = new TimedPreviewSession(before, script);
        var second = new TimedPreviewSession(after, script);
        var digest = Digest(new
        {
            format = "timed-review/1",
            script
        });
        return Compare(await first.RunAsync(limit, cancellationToken), await second.RunAsync(limit, cancellationToken), digest);
    }

    private static ExecutionComparison Compare(ComparedExecution before, ComparedExecution after, string digest)
    {
        int? difference = null;
        if (before.Native.Status is SimulationStatus.Waiting or SimulationStatus.Completed
            && after.Native.Status is SimulationStatus.Waiting or SimulationStatus.Completed)
        {
            var count = Math.Min(before.Samples.Length, after.Samples.Length);
            for (int i = 0; i < count; i++)
            {
                var sample = before.Samples[i] with
                {
                    VisitId = after.Samples[i].VisitId
                };
                if (sample != after.Samples[i])
                {
                    difference = i;
                    break;
                }
            }
            if (before.Samples.Length != after.Samples.Length)
            {
                difference ??= count;
            }
        }
        return new(before, after, difference, digest);
    }

    /// <summary>Hashes a fixed-format script or private native checkpoint.</summary>
    /// <typeparam name="T">Closed evidence shape.</typeparam>
    /// <param name="value">Evidence to bind.</param>
    /// <returns>Lowercase SHA-256 over its UTF-8 representation.</returns>
    internal static string Digest<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}

using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Simulation;
using static RequestProcessing.Host.Simulation.SimulationConsole;

namespace RequestProcessing.Host.Simulation;

/// <summary>Exercises cutover, retry and rollback against three live, independently pinned executions.</summary>
/// <param name="compiler">Validates each local source for the scoped catalog.</param>
/// <param name="createFactory">Supplies isolated executions with the chosen checkpoint deadline.</param>
internal sealed class RehearsalCommand(WorkflowCompiler compiler, Func<TimeSpan?, IWorkflowSessionFactory> createFactory)
{
    private const string Actor = "local-author";

    /// <summary>Publishes two revisions and continues the original sessions after rollback.</summary>
    /// <param name="limit">Optional observation deadline per checkpoint.</param>
    /// <param name="arguments">Two source paths, a signal opening a wait and continuation signals.</param>
    /// <param name="cancellationToken">Requests cancellation of reading, startup and delivery.</param>
    /// <returns>Zero if all runs complete, two for invalid input, three for incomplete execution or 130 on cancellation.</returns>
    internal async Task<int> RunAsync(TimeSpan? limit, string[] arguments, CancellationToken cancellationToken)
    {
        if (arguments is not [var original, var replacement, var firstSignal, .. var remaining])
        {
            return Invalid("Usage: rehearse [--timeout-ms N] original replacement first-signal [signal ...]");
        }

        var catalog = new ReleaseCatalog(compiler);
        var route = new ReleaseRoute(catalog);
        var first = await PublishAsync(original);
        if (first.Release is not { } baseline)
        {
            return Write(new
            {
                status = "invalid",
                first.Diagnostics
            }, 2);
        }

        var initial = route.Activate(baseline.Key, route.Current, Actor, "Initial selection");
        var second = await PublishAsync(replacement);
        if (second.Release is not { } candidate)
        {
            return Write(new
            {
                status = "invalid",
                second.Diagnostics
            }, 2);
        }

        if (candidate.Key.Id != baseline.Key.Id || candidate.Key.Version == baseline.Key.Version)
        {
            return Invalid("Supply two distinct revisions of the same release family.");
        }

        await using var rehearsal = new ReleaseRehearsal(route, createFactory(limit));
        var runs = new List<RehearsalRun>();
        var waits = new Dictionary<Guid, string>();
        bool? retryPreserved = null;
        bool? staleRejected = null;

        try
        {
            if (await StartAtWaitAsync("A") is { } stoppedA)
            {
                return Stop(stoppedA);
            }

            var cutover = route.Activate(candidate.Key, initial, Actor, "Cutover");
            var retry = await rehearsal.StartAsync("A", "input-A", cancellationToken);
            retryPreserved = ReferenceEquals(runs[0], retry)
                && retry.Session.Current.Observations[^1].VisitId == waits[retry.Admission.RunId];
            if (retryPreserved != true)
            {
                return Report(SimulationStatus.Failed, "Retry lost the original wait.");
            }

            if (await StartAtWaitAsync("B") is { } stoppedB)
            {
                return Stop(stoppedB);
            }

            var rollback = route.Activate(baseline.Key, cutover, Actor, "Rollback");
            staleRejected = RejectsStaleEdit(route, initial, candidate.Key) && route.Current == rollback;
            if (staleRejected != true)
            {
                return Report(SimulationStatus.Failed, "A stale edit changed the route.");
            }

            if (await StartAtWaitAsync("C") is { } stoppedC)
            {
                return Stop(stoppedC);
            }

            foreach (var signal in remaining)
            {
                foreach (var run in runs)
                {
                    var result = await DeliverAsync(run.Session, signal, cancellationToken);
                    if (result.Status is not (SimulationStatus.Waiting or SimulationStatus.Completed)
                        || result.Observations[^1].Disposition != "applied")
                    {
                        return Stop(result);
                    }
                }
            }

            return runs.All(run => run.Session.Current.Status == SimulationStatus.Completed)
                ? Report(SimulationStatus.Completed)
                : Report(SimulationStatus.Waiting, "The script ended with open waits.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Report(SimulationStatus.Cancelled, "Rehearsal cancelled by caller.");
        }

        async Task<PublicationResult> PublishAsync(string path)
        {
            var source = await WorkflowSource.ReadAsync(path, cancellationToken);
            return catalog.Publish(source.Text, source.Format);
        }

        async Task<SimulationResult?> StartAtWaitAsync(string key)
        {
            var run = await rehearsal.StartAsync(key, $"input-{key}", cancellationToken);
            runs.Add(run);
            var result = run.Session.Current;
            if (result.Status == SimulationStatus.Waiting)
            {
                result = await DeliverAsync(run.Session, firstSignal, cancellationToken);
                if (result.Status == SimulationStatus.Waiting && result.Observations[^1].Disposition == "applied")
                {
                    waits.Add(run.Admission.RunId, result.Observations[^1].VisitId);
                    return null;
                }
            }

            return result;
        }

        int Stop(SimulationResult result) => result.Status is SimulationStatus.Waiting or SimulationStatus.Completed
            ? Report(SimulationStatus.Failed, "A signal was unhandled or did not establish the required wait.")
            : Report(result.Status, result.Message);

        int Report(SimulationStatus status, string? message = null) => Write(new
        {
            status,
            message,
            retryPreserved,
            staleRejected,
            route.History,
            runs = runs.Select(run => new
            {
                run.Admission.StartKey,
                run.Admission.RunId,
                run.Admission.Release,
                run.Admission.ReleaseDigest,
                run.Admission.Generation,
                run.Session.InstanceId,
                waitingVisitId = waits.GetValueOrDefault(run.Admission.RunId),
                result = run.Session.Current
            })
        }, status switch
        {
            SimulationStatus.Completed => 0,
            SimulationStatus.Cancelled => 130,
            _ => 3
        });
    }

    private static Task<SimulationResult> DeliverAsync(
        IWorkflowSession session, string signal, CancellationToken cancellationToken) =>
        session.SignalAsync(session.Current.Observations[^1].VisitId, signal, cancellationToken);

    private static bool RejectsStaleEdit(ReleaseRoute route, RouteSelection expected, ReleaseKey target)
    {
        try
        {
            route.Activate(target, expected, Actor, "Stale edit");
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }
}

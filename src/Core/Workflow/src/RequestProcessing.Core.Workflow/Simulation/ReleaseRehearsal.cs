using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Simulation;

/// <summary>Pairs an immutable admission with the one live session owned by its rehearsal.</summary>
/// <param name="Admission">The original route and release decision.</param>
/// <param name="Session">Borrowed execution. Its lifetime ends with the rehearsal.</param>
public sealed record RehearsalRun(WorkflowAdmission Admission, IWorkflowSession Session);

/// <summary>Owns all starts and sessions for a single in-memory route, including uncertain launches.</summary>
public sealed class ReleaseRehearsal : IAsyncDisposable
{
    private readonly ReleaseRoute _route;
    private readonly IWorkflowSessionFactory _factory;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Task<RehearsalRun>> _starts = [];
    private readonly CancellationTokenSource _shutdown = new();
    private TaskCompletionSource? _closing;

    /// <summary>Claims the route for one rehearsal lifetime.</summary>
    /// <param name="route">An isolated route that has never been bound to another rehearsal.</param>
    /// <param name="factory">Creates an execution from the plan pinned at admission.</param>
    public ReleaseRehearsal(ReleaseRoute route, IWorkflowSessionFactory factory)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(factory);
        route.BindRehearsal();
        _route = route;
        _factory = factory;
    }

    /// <summary>Admits a new start or rejoins its original attempt, including a failed attempt.</summary>
    /// <param name="startKey">The route-scoped key reused by a retry.</param>
    /// <param name="inputIdentity">Stable identity of the input associated with this key.</param>
    /// <param name="cancellationToken">Cancels this caller's wait. An admitted start belongs to the rehearsal.</param>
    /// <returns>The original receipt and its shared live session.</returns>
    /// <exception cref="OperationCanceledException">The caller cancelled or the rehearsal closed during startup.</exception>
    /// <exception cref="ObjectDisposedException">Shutdown had started before the call.</exception>
    public async Task<RehearsalRun> StartAsync(
        string startKey, string inputIdentity, CancellationToken cancellationToken = default)
    {
        WorkflowAdmission admission;
        TaskCompletionSource<RehearsalRun>? owner = null;
        Task<RehearsalRun> attempt;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing is not null, this);
            cancellationToken.ThrowIfCancellationRequested();
            admission = _route.Admit(startKey, inputIdentity);
            if (!_starts.TryGetValue(admission.RunId, out attempt!))
            {
                owner = new(TaskCreationOptions.RunContinuationsAsynchronously);
                attempt = owner.Task;
                _starts.Add(admission.RunId, attempt);
            }
        }

        if (owner is not null)
        {
            _ = OpenAsync(admission, owner);
        }

        var run = await attempt.WaitAsync(cancellationToken);
        lock (_gate)
        {
            // Some providers finish opening even after shutdown has requested cancellation.
            if (_closing is not null)
            {
                throw new OperationCanceledException("The rehearsal closed during startup.");
            }

            return run;
        }
    }

    private async Task OpenAsync(WorkflowAdmission admission, TaskCompletionSource<RehearsalRun> owner)
    {
        try
        {
            var session = await _factory.OpenAsync(admission.Plan, _shutdown.Token);
            owner.SetResult(new RehearsalRun(admission, session));
        }
        catch (OperationCanceledException error)
        {
            owner.SetCanceled(error.CancellationToken);
        }
        catch (Exception error)
        {
            owner.SetException(error);
        }
    }

    /// <summary>Stops outstanding launches and closes all sessions exactly once.</summary>
    /// <returns>Completion of the shared shutdown, including any session disposal error.</returns>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_closing is not null)
            {
                return new ValueTask(_closing.Task);
            }

            _closing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        // No new starts can be inserted once closing is visible. Run provider code outside the lock.
        _ = CloseAllAsync(_closing);
        return new ValueTask(_closing.Task);
    }

    private async Task CloseAllAsync(TaskCompletionSource closing)
    {
        try
        {
            using (_shutdown)
            {
                try
                {
                    await _shutdown.CancelAsync();
                }
                finally
                {
                    await Task.WhenAll(_starts.Values.Select(CloseAsync));
                }
            }

            closing.SetResult();
        }
        catch (Exception error)
        {
            closing.SetException(error);
        }
    }

    private static async Task CloseAsync(Task<RehearsalRun> attempt)
    {
        RehearsalRun run;
        try
        {
            run = await attempt;
        }
        catch when (attempt.IsFaulted || attempt.IsCanceled)
        {
            // The start caller observes the original failure. No session was transferred.
            return;
        }

        await run.Session.DisposeAsync();
    }
}

using System.Threading.Channels;
using RequestProcessing.Core.Workflow.Simulation;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using WorkflowCore.Services;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>Observes committed waits and completions in the memory store for one scenario.</summary>
/// <param name="definition">Exact graph registered in this scenario's host.</param>
/// <param name="timeout">Maximum elapsed time allowed for each observation.</param>
internal sealed class CheckpointObserver(WorkflowDefinition definition, TimeSpan timeout)
    : MemoryPersistenceProvider, IPersistenceProvider
{
    /// <summary>Simulates failed subscription lookup on this isolated task host.</summary>
    internal bool MissingSubscription
    {
        get; init;
    }

    private readonly Channel<string> _commits = Channel.CreateUnbounded<string>();

    /// <summary>Publishes a wake-up only after the engine's workflow and subscription write succeeds.</summary>
    /// <param name="workflow">Instance updated by the engine.</param>
    /// <param name="subscriptions">Wait subscriptions created during this execution pass.</param>
    /// <param name="cancellationToken">Cancellation of the engine write.</param>
    /// <returns>A task that completes when the checkpoint has been persisted.</returns>
    async Task IWorkflowRepository.PersistWorkflow(WorkflowInstance workflow, List<EventSubscription> subscriptions,
        CancellationToken cancellationToken)
    {
        await base.PersistWorkflow(workflow, subscriptions, cancellationToken);
        if (subscriptions.Count > 0 || workflow.Status != WorkflowStatus.Runnable)
        {
            _commits.Writer.TryWrite(workflow.Id);
        }
    }

    /// <summary>Waits for persisted evidence of a new visit linked to the previous one.</summary>
    /// <param name="locks">The same private lock provider used by the engine's workers.</param>
    /// <param name="instanceId">Instance started for this scenario.</param>
    /// <param name="previousVisit">Last observed wait, or null for the start.</param>
    /// <param name="signal">Input offered at the previous wait, or null for the start.</param>
    /// <param name="cancellationToken">Caller cancellation of the scenario.</param>
    /// <param name="wake">Expected result evidence for an operation, absent on signal delivery and start.</param>
    /// <returns>The observed visit, or null if its evidence could not be verified.</returns>
    internal async Task<SimulationObservation?> ObserveAsync(IDistributedLockProvider locks, string instanceId,
        string? previousVisit, string? signal, CancellationToken cancellationToken, object? wake = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (timeout == TimeSpan.Zero)
        {
            return null;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        if (await _commits.Reader.ReadAsync(token) != instanceId)
        {
            return null;
        }

        return await InspectUnderLockAsync(locks, instanceId, token,
            instance => InspectAsync(instance, previousVisit, signal, token, wake));
    }

    /// <summary>Rechecks the exact persisted subscription before offering input to a live session.</summary>
    /// <param name="locks">Lock provider shared with this session's workers.</param>
    /// <param name="instanceId">Original instance started by the session.</param>
    /// <param name="wait">Last observed visit the caller is addressing.</param>
    /// <param name="cancellationToken">Requests cancellation before publication.</param>
    /// <returns>The registered step owning that wait, or null if the evidence no longer matches.</returns>
    internal async Task<WorkflowStep?> ReadWaitAsync(IDistributedLockProvider locks, string instanceId,
        SimulationObservation wait, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        return await InspectUnderLockAsync<WorkflowStep>(locks, instanceId, token, async instance =>
        {
            var visit = instance.ExecutionPointers.SingleOrDefault(pointer => pointer.Id == wait.VisitId);
            if (instance.Status != WorkflowStatus.Runnable || visit is null || visit.Active
                || !await HasOpenWaitAsync(instanceId, visit, token))
            {
                return null;
            }

            var step = definition.Steps.FindById(visit.StepId);
            return step is not null && step.Name == wait.State && step.ExternalId == wait.SourcePath ? step : null;
        });
    }

    private async Task<T?> InspectUnderLockAsync<T>(IDistributedLockProvider locks, string instanceId,
        CancellationToken token, Func<WorkflowInstance, Task<T?>> inspect) where T : class
    {
        // The memory provider returns live objects. Take the engine lock after the commit
        // so the snapshot cannot see edits from an in-flight worker.
        while (!await locks.AcquireLock(instanceId, token))
        {
            await Task.Delay(1, token);
        }

        try
        {
            var instance = await GetWorkflowInstance(instanceId, token);
            if (instance.Id != instanceId || instance.WorkflowDefinitionId != definition.Id || instance.Version != definition.Version)
            {
                return null;
            }

            if (instance.Status is WorkflowStatus.Suspended or WorkflowStatus.Terminated)
            {
                throw new InvalidOperationException("The engine stopped before reaching a checkpoint.");
            }

            var result = await inspect(instance);
            token.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            await locks.ReleaseLock(instanceId);
        }
    }

    private async Task<SimulationObservation?> InspectAsync(WorkflowInstance instance, string? previousVisit,
        string? signal, CancellationToken token, object? wake)
    {
        var pointers = instance.ExecutionPointers;
        if (previousVisit is not null)
        {
            var source = pointers.SingleOrDefault(pointer => pointer.Id == previousVisit);
            if (source is null || source.Active || source.Status != PointerStatus.Complete
                || source.EndTime is null || !Equals(source.Outcome, signal)
                || (wake is EntryWake entry && (source.EventName != EntryOperationStep.EventName || entry.VisitId != previousVisit))
                || (wake is TaskWake task && (source.EventName != HumanTaskStep.EventName || task.VisitId != previousVisit))
                || (wake is not null && (source.EventKey != SignalStep.Key(instance.Id, previousVisit)
                    || !Equals(source.EventData, wake))))
            {
                return null;
            }
        }

        var visit = pointers.SingleOrDefault(pointer => pointer.PredecessorId == previousVisit);
        if (visit is null || string.IsNullOrEmpty(visit.Id) || visit.Active || visit.Id == previousVisit)
        {
            return null;
        }

        var step = definition.Steps.FindById(visit.StepId);
        if (step is null || step.Name != visit.StepName || (previousVisit is null && step.Id != 0))
        {
            return null;
        }

        var completed = instance.Status == WorkflowStatus.Complete;
        if (completed)
        {
            if (instance.CompleteTime is null || visit.Status != PointerStatus.Complete
                || visit.EndTime is null || step.Outcomes.Count != 0)
            {
                return null;
            }
        }
        else if (!await HasOpenWaitAsync(instance.Id, visit, token))
        {
            return null;
        }

        return new SimulationObservation(step.Name, visit.Id, "applied", step.ExternalId,
            completed ? "completed" : "waiting", Array.Empty<string>());
    }

    private async Task<bool> HasOpenWaitAsync(string instanceId, ExecutionPointer visit, CancellationToken token)
    {
        var eventName = definition.Steps.FindById(visit.StepId) switch
        {
            WorkflowStep<EntryOperationStep> => EntryOperationStep.EventName,
            WorkflowStep<HumanTaskStep> => HumanTaskStep.EventName,
            _ => SignalStep.EventName
        };
        if (eventName == HumanTaskStep.EventName && MissingSubscription)
        {
            return false;
        }
        if (visit.Status != PointerStatus.WaitingForEvent || visit.EventPublished || visit.EndTime is not null
            || visit.EventName != eventName || visit.EventKey != SignalStep.Key(instanceId, visit.Id))
        {
            return false;
        }

        var subscription = await GetFirstOpenSubscription(visit.EventName, visit.EventKey, DateTime.MaxValue, token);
        return subscription is not null && !string.IsNullOrEmpty(subscription.Id)
            && subscription.WorkflowId == instanceId && subscription.ExecutionPointerId == visit.Id
            && subscription.StepId == visit.StepId
            && subscription.EventName == eventName && subscription.EventKey == visit.EventKey;
    }
}

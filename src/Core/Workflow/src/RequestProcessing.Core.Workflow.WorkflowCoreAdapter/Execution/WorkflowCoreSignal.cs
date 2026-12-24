using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>Names the committed run and logical owner operation independently of a technical delivery.</summary>
/// <param name="RunId">Original public admission.</param>
/// <param name="Operation">Scoped immutable identity of the selected owner operation.</param>
internal sealed record ReservedEntry(Guid RunId, string Operation);

/// <summary>Identifies one durable selection without carrying business payloads or a delivery identity.</summary>
/// <param name="Ordinal">Accepted order within the original run.</param>
/// <param name="VisitId">Public occurrence of the source wait.</param>
/// <param name="State">Authored source state.</param>
/// <param name="Signal">Approved event on that visit.</param>
/// <param name="InputDigest">Digest of the reserved terminal fact.</param>
/// <param name="Entry">Bound owner operation on a durable entry. Omitted for the original article profile.</param>
internal sealed record ReservedSignal(long Ordinal, string VisitId, string State, string Signal, string InputDigest,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReservedEntry? Entry = null);

/// <summary>Verifies one durable event and its exact committed edge on an exclusively owned native store.</summary>
/// <param name="host">Private provider host with its original definitions registered.</param>
/// <param name="start">Verified historical graph and scoped instance resolver.</param>
/// <param name="definition">The same installed graph used at admission.</param>
/// <param name="reference">Original scoped start reference.</param>
/// <param name="selection">Immutable input selected for this source occurrence.</param>
/// <param name="entry">Independently installed local entry plan, absent for ordinary article signals.</param>
internal sealed class WorkflowCoreSignal(IWorkflowHost host, WorkflowCoreStart start, WorkflowDefinition definition,
    string reference, ReservedSignal selection, VerifiedEntryPlan? entry = null)
{
    private static readonly DateTime Horizon = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
    private readonly string _eventName = CommittedMilestoneReader.EventFor(definition);
    private readonly string _frame = selection.Entry is { } local
        ? $"entry-1/1/{local.Operation}/{selection.VisitId}/{selection.InputDigest}/{selection.Signal}"
        : $"signal-1/{Digest(new { reference, selection })}/{selection.Signal}";
    private string? _authorizedKey;
    private int _requiredVisits = 1;

    private sealed record Observation(string Key, Event? Stored, int Visits, SignalCheckpoint? Checkpoint);

    /// <summary>Checks the actual pointer and retained input again where the native outcome is produced.</summary>
    /// <param name="context">Executing private workflow step.</param>
    /// <returns>True only for the one event authorized before the pump started.</returns>
    internal bool Permits(IStepExecutionContext context) =>
        context.Workflow.Reference == reference && context.Step.Name == selection.State &&
        SignalStep.Key(context.Workflow.Id, context.ExecutionPointer.Id) == _authorizedKey &&
        Equals(context.ExecutionPointer.EventData, _frame);

    /// <summary>Returns the single verified event for the original source key.</summary>
    /// <returns>Null for no event. More than one event is a conflict.</returns>
    internal async Task<Event?> ReadEventAsync() => (await InspectAsync()).Stored;

    /// <summary>Inspects pending work across this private store without starting the provider.</summary>
    /// <param name="store">Exclusively owned native allocation.</param>
    /// <returns>Private pending event identities and runnable instance count.</returns>
    internal static async Task<(string[] Events, int Runnable)> QueueAsync(IPersistenceProvider store) =>
        ((await store.GetRunnableEvents(Horizon, default)).ToArray(),
            (await store.GetRunnableInstances(Horizon, default)).Count());

    /// <summary>Blocks the database-wide poller if it could pick up work outside this selection.</summary>
    /// <param name="store">Exclusively owned native allocation.</param>
    /// <param name="selected">Only permitted event, or null before a new start or publication.</param>
    /// <returns>Completion after an exact match against all pending work.</returns>
    internal static async Task DemandQueueAsync(IPersistenceProvider store, Event? selected = null)
    {
        var (events, runnable) = await QueueAsync(store);
        if (runnable != 0 || (selected is null ? events.Length != 0 : events.Length != 1 || events[0] != selected.Id))
        {
            throw new ReleaseFailure("foreign-pending-work");
        }
    }

    /// <summary>Checks stable native execution without starting a host or publishing an event.</summary>
    /// <returns>The original committed successor or null for a uniquely recoverable wait.</returns>
    internal async Task<SignalCheckpoint?> ObserveAsync() => (await InspectAsync()).Checkpoint;

    /// <summary>Persists one authorized event or reuses the matching event committed before a lost wake.</summary>
    /// <param name="verifyOwner">Rechecks exclusive allocation ownership immediately before any publication.</param>
    /// <returns>True if the selected durable input still requires a pump.</returns>
    internal async Task<bool> StageAsync(Func<Task> verifyOwner)
    {
        var observation = await InspectAsync();
        if (observation.Checkpoint is not null)
        {
            return false;
        }
        await DemandQueueAsync(host.PersistenceStore, observation.Stored);
        if (observation.Stored is null)
        {
            await verifyOwner();
            var id = await host.PersistenceStore.CreateEvent(new Event
            {
                EventName = _eventName,
                EventKey = observation.Key,
                EventData = _frame,
                EventTime = DateTime.UtcNow
            }, default);
            var retained = await EventAsync(observation.Key);
            if (retained is null || retained.Id != id)
            {
                throw Conflict();
            }
            await DemandQueueAsync(host.PersistenceStore, retained);
        }
        _authorizedKey = observation.Key;
        _requiredVisits = observation.Visits + 1;
        return true;
    }

    private async Task<Observation> InspectAsync()
    {
        if (selection.Ordinal <= 0 || selection.InputDigest is not { Length: 64 } ||
            !selection.InputDigest.All(char.IsAsciiHexDigitLower))
        {
            throw Conflict();
        }
        if (entry is not null)
        {
            if (_eventName != EntryOperationStep.EventName || selection.Entry is not { } local ||
                local.RunId == Guid.Empty || selection.Ordinal != 1 || selection.State != entry.RequestState ||
                local.Operation != LocalEntryIntent.OperationId(entry.Manifest.Reference.Scope, local.RunId,
                    selection.VisitId, entry.RequestState, entry.Descriptor))
            {
                throw Conflict();
            }
        }
        else if (_eventName != SignalStep.EventName || selection.Entry is not null)
        {
            throw Conflict();
        }
        var id = await start.FindAsync(reference) ?? throw Conflict();
        var chain = await start.Reader(id, reference).ObserveAsync(host.PersistenceStore, _requiredVisits,
            TimeSpan.FromSeconds(20), UniqueWaitAsync) ?? throw Conflict();
        var entries = chain.Facts.Where(item => item.Kind == "entry").ToArray();
        var source = entries.SingleOrDefault(item => WorkflowCoreStart.Visit(reference, item) == selection.VisitId);
        if (source is null || source.State != selection.State || await start.FindAsync(reference, id) != id)
        {
            throw Conflict();
        }

        var key = SignalStep.Key(id, source.Visit);
        var stored = await EventAsync(key);
        // Positions are one-based. The next zero-based index is the source position itself.
        var index = source.Position;
        if (index == chain.Facts.Count)
        {
            var subscription = await UniqueWaitAsync(key, default);
            if (subscription is null || subscription.Id != chain.Subscription || stored?.IsProcessed == true ||
                !SignalStep.Accepts(definition.Steps.FindById(subscription.StepId), selection.Signal))
            {
                throw Conflict();
            }
            return new(key, stored, entries.Length, null);
        }

        if (stored is null || index + 1 >= chain.Facts.Count)
        {
            throw Conflict();
        }
        var applied = chain.Facts[index];
        var next = chain.Facts[index + 1];
        if (applied.Kind != "applied" || applied.Visit != source.Visit || applied.Signal != selection.Signal ||
            applied.Frame != _frame || next.Kind != "entry" || next.Visit != applied.Destination)
        {
            throw Conflict();
        }
        var terminal = chain.Completed != null && chain.Facts[^1].Kind == "completed" && chain.Facts[^1].Visit == next.Visit;
        if (entry != null && (!terminal || index != 1 || !entry.Graph.States[entry.RequestState].Transitions.TryGetValue(
            selection.Signal, out var destination) || next.State != destination))
        {
            throw Conflict();
        }
        var successor = WorkflowCoreStart.Visit(reference, next);
        var evidence = Digest(new
        {
            reference,
            selection,
            stored.Id,
            applied.Identity,
            successor,
            next.State,
            terminal
        });
        return new(key, stored, entries.Length, new SignalCheckpoint(reference, selection.Ordinal, selection.VisitId,
            selection.Signal, successor, next.State, terminal, evidence, selection.InputDigest));
    }

    private async Task<Event?> EventAsync(string key)
    {
        var store = host.PersistenceStore;
        var since = DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
        var ids = (await store.GetEvents(_eventName, key, since, default)).Take(2).ToArray();
        if (ids.Length == 0)
        {
            return null;
        }
        if (ids.Length != 1 || !Guid.TryParseExact(ids[0], "D", out var id) || id == Guid.Empty)
        {
            throw Conflict();
        }
        var item = await store.GetEvent(ids[0], default);
        if (item is null || item.Id != ids[0] || item.EventName != _eventName ||
            item.EventKey != key || item.EventTime < DateTime.UnixEpoch || item.EventTime > DateTime.UtcNow ||
            !Equals(item.EventData, _frame))
        {
            throw Conflict();
        }
        return item;
    }

    private Task<EventSubscription?> UniqueWaitAsync(string key, CancellationToken token) =>
        CommittedMilestoneReader.UniqueWaitAsync(host.PersistenceStore, _eventName, key, token);

    private static string Digest(object evidence) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(evidence)));

    private static ReleaseFailure Conflict() => new("invalid-checkpoint");
}

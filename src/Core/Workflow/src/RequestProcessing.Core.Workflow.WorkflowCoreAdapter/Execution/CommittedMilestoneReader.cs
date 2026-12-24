using System.Diagnostics;
using System.Text.Json.Serialization;
using RequestProcessing.Core.Workflow.Releases;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>One immutable fact from a retained linear execution, ordered by causality within the instance.</summary>
/// <param name="Position">One-based position in the validated chain.</param>
/// <param name="Identity">Allocation, instance, graph, visit and fact kind, independent of delivery order.</param>
/// <param name="Visit">Private execution pointer identifying this occurrence.</param>
/// <param name="State">Step name verified against the pinned translation.</param>
/// <param name="Kind">Entry, applied signal or completed workflow.</param>
/// <param name="Signal">Verified outcome for an applied signal, otherwise null.</param>
/// <param name="Destination">Next visit for an applied signal, otherwise null.</param>
/// <param name="Frame">Exact selected event when the predecessor carries a durable input digest.</param>
internal sealed record CommittedMilestone(int Position, string Identity, string Visit, string State, string Kind,
    string? Signal, string? Destination, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Frame = null);

/// <summary>Holds an immutable sequence and the current checkpoint evidence, separate from historical entry identity.</summary>
/// <param name="Facts">Verified entries, outcomes and any terminal fact in causal order.</param>
/// <param name="Subscription">Open subscription at the tail or null on completion.</param>
/// <param name="Completed">Provider completion time or null while waiting.</param>
internal sealed record CommittedChain(IReadOnlyList<CommittedMilestone> Facts, string? Subscription, DateTime? Completed);

/// <summary>Reads only the linear signal profile. The caller owns registration and any execution.</summary>
/// <param name="definition">Exact private graph required by the original instance.</param>
/// <param name="allocation">Exclusive store identity for this stream.</param>
/// <param name="id">Instance found in that store by the caller.</param>
/// <param name="reference">Original pre-launch correlation key.</param>
/// <param name="isDeadlock">Optional provider classification for a deadlock victim on a read.</param>
internal sealed class CommittedMilestoneReader(WorkflowDefinition definition, string allocation, string id, string reference,
    Func<Exception, bool>? isDeadlock = null)
{
    /// <summary>Gets the number of provider snapshot attempts in the latest observation.</summary>
    internal int Attempts
    {
        get; private set;
    }

    /// <summary>Gets the last completed verification, retained across inconclusive reads.</summary>
    internal CommittedChain? LastVerified
    {
        get; private set;
    }

    /// <summary>Requires a stable pair of reads within one deadline. An identity conflict fails immediately.</summary>
    /// <param name="store">Native repository for this allocation, accessed without starting a worker.</param>
    /// <param name="minimumVisits">Earliest acceptable number of entries, independent of their names.</param>
    /// <param name="budget">Maximum elapsed observation time, including subscription checks.</param>
    /// <param name="lookup">Optional controlled subscription read for delayed-visibility checks.</param>
    /// <returns>The consistent chain, or null when the deadline expires without sufficient evidence.</returns>
    internal async Task<CommittedChain?> ObserveAsync(IPersistenceProvider store, int minimumVisits, TimeSpan budget,
        Func<string, CancellationToken, Task<EventSubscription?>>? lookup = null)
    {
        Attempts = 0;
        var retries = 0;
        using var deadline = new CancellationTokenSource(budget);
        var token = deadline.Token;
        var clock = Stopwatch.StartNew();
        CommittedChain? previous = null;
        try
        {
            while (clock.Elapsed < budget)
            {
                Attempts++;
                CommittedChain? current = null;
                try
                {
                    var instance = await store.GetWorkflowInstance(id, token).WaitAsync(token);
                    VerifyIdentity(instance);
                    if (instance.ExecutionPointers.Count >= minimumVisits)
                    {
                        async Task<EventSubscription?> ReadWait(string key, CancellationToken ct) =>
                            EventFor(definition) == EntryOperationStep.EventName
                                ? await UniqueWaitAsync(store, EntryOperationStep.EventName, key, ct)
                                : await store.GetFirstOpenSubscription(SignalStep.EventName, key, DateTime.UtcNow, ct);

                        current = await InspectAsync(instance, instance.ExecutionPointers, lookup ?? ReadWait, token)
                            .WaitAsync(token);
                    }
                }
                catch (Exception error) when (retries < 2 && isDeadlock?.Invoke(error) == true)
                {
                    // A failed read breaks the pair. The same deadline and delay govern both new observations.
                    retries++;
                    previous = null;
                }

                if (current is not null && previous is not null && current.Subscription == previous.Subscription
                    && current.Completed == previous.Completed && current.Facts.SequenceEqual(previous.Facts)
                    && clock.Elapsed < budget && !token.IsCancellationRequested)
                {
                    LastVerified = current;
                    return current;
                }

                previous = current;
                await Task.Delay(40, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The caller needs an inconclusive observation, never the prior chain as a new result.
        }

        return null;
    }

    /// <summary>Gets the event channel from the installed graph, independently of any incoming result.</summary>
    /// <param name="graph">One installed linear definition.</param>
    /// <returns>The private entry channel only for a durable initial request.</returns>
    internal static string EventFor(WorkflowDefinition graph) =>
        graph.Steps.FindById(0) is WorkflowStep<EntryOperationStep.Durable> ? EntryOperationStep.EventName : SignalStep.EventName;

    /// <summary>Requires a unique subscription under the exact visit key, including on cold entry confirmation.</summary>
    /// <param name="store">Original provider store.</param>
    /// <param name="eventName">Private channel for this installed graph.</param>
    /// <param name="key">Exact instance and visit key.</param>
    /// <param name="token">Observation deadline.</param>
    /// <returns>The one open subscription or null after consumption.</returns>
    internal static async Task<EventSubscription?> UniqueWaitAsync(IPersistenceProvider store,
        string eventName, string key, CancellationToken token)
    {
        var horizon = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
        var now = DateTime.UtcNow;
        var found = (await store.GetSubscriptions(eventName, key, horizon, token)).Take(2).ToArray();
        var open = await store.GetFirstOpenSubscription(eventName, key, now, token);
        if (found.Length > 1 || found.SingleOrDefault()?.Id != open?.Id ||
            open is not null && (open.SubscribeAsOf != DateTime.UnixEpoch || open.ExternalToken is not null ||
                !Guid.TryParseExact(open.Id, "D", out var id) || id == Guid.Empty))
        {
            throw new ReleaseFailure("invalid-checkpoint");
        }
        return open;
    }

    private void VerifyIdentity(WorkflowInstance instance)
    {
        if (instance.Id != id || instance.Reference != reference || instance.WorkflowDefinitionId != definition.Id
            || instance.Version != definition.Version || string.IsNullOrWhiteSpace(id)
            || string.IsNullOrWhiteSpace(reference) || string.IsNullOrWhiteSpace(allocation))
        {
            throw new InvalidDataException("Native identity conflict.");
        }

        if (instance.Status is not (WorkflowStatus.Runnable or WorkflowStatus.Complete))
        {
            throw new InvalidDataException("Unsupported workflow status.");
        }
    }

    /// <summary>Checks one provider read or detached test sample without issuing any commands.</summary>
    /// <param name="instance">Persisted instance header and status.</param>
    /// <param name="sample">Retained pointers, in arbitrary row order.</param>
    /// <param name="lookup">Read-only lookup of the open subscription by visit key.</param>
    /// <param name="token">Cancels subscription reads.</param>
    /// <returns>A validated chain or null if the supplied evidence cannot establish the entire checkpoint.</returns>
    internal async Task<CommittedChain?> InspectAsync(WorkflowInstance instance, IEnumerable<ExecutionPointer> sample,
        Func<string, CancellationToken, Task<EventSubscription?>> lookup, CancellationToken token)
    {
        VerifyIdentity(instance);
        var eventName = EventFor(definition);
        var pointers = sample.ToArray();
        if (pointers.Length == 0 || pointers.Length != instance.ExecutionPointers.Count
            || pointers.Any(p => string.IsNullOrWhiteSpace(p.Id) || p.Active || p.StartTime is null || p.RetryCount != 0)
            || pointers.DistinctBy(p => p.Id).Count() != pointers.Length)
        {
            return null;
        }

        var children = pointers.ToLookup(p => (string?)p.PredecessorId);
        if (children.Any(group => group.Count() != 1))
        {
            return null;
        }

        var facts = new List<CommittedMilestone>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? subscription = null;
        var current = children[null].SingleOrDefault();
        while (current is not null)
        {
            var step = definition.Steps.FindById(current.StepId);
            if (step is null || step.Name != current.StepName || step.ExternalId != $"/machine/states/{step.Name}"
                || (seen.Count == 0 && step.Id != 0) || !seen.Add(current.Id))
            {
                return null;
            }

            void Record(string kind, string? signal = null, string? destination = null, string? frame = null)
            {
                var identity = $"{allocation}/{id}/{definition.Id}/{definition.Version}/{current.Id}/{kind}";
                facts.Add(new CommittedMilestone(facts.Count + 1, identity, current.Id, step.Name, kind, signal, destination, frame));
            }

            var key = SignalStep.Key(id, current.Id);
            var open = await lookup(key, token);
            var next = children[current.Id].SingleOrDefault();
            // Neither an unconsumed wait nor this profile's terminal step carries an applied signal.
            if (next is null && (current.Outcome is not null || current.EventData is not null || current.EventPublished))
            {
                return null;
            }

            Record("entry");
            if (next is not null)
            {
                if (open is not null || current.Status != PointerStatus.Complete || current.EndTime is null
                    || current.Outcome is not string signal || current.EventData is not string data
                    || (step is WorkflowStep<EntryOperationStep.Durable>
                        ? EntryOperationStep.Durable.Decode(data) : SignalStep.Decode(data)) != signal
                    || !step.Outcomes.Any(edge => edge.Label == $"{step.ExternalId}/when/{signal}"
                        && edge.NextStep == next.StepId))
                {
                    return null;
                }

                Record("applied", signal, next.Id, data == signal ? null : data);
            }
            else if (instance.Status == WorkflowStatus.Complete)
            {
                if (open is not null || current.Status != PointerStatus.Complete || current.EndTime is null
                    || instance.CompleteTime is null || step.Outcomes.Count != 0
                    || current.EventName is not null || current.EventKey is not null)
                {
                    return null;
                }

                Record("completed");
            }
            else
            {
                if (step.Outcomes.Count == 0 || current.Status != PointerStatus.WaitingForEvent
                    || current.EndTime is not null || instance.CompleteTime is not null || current.EventKey != key
                    || current.EventName != eventName || open is null || string.IsNullOrEmpty(open.Id)
                    || open.WorkflowId != id || open.ExecutionPointerId != current.Id || open.StepId != step.Id
                    || open.EventName != eventName || open.EventKey != key)
                {
                    return null;
                }

                subscription = open.Id;
            }

            current = next;
        }

        return seen.Count == pointers.Length ? new CommittedChain(facts.AsReadOnly(), subscription, instance.CompleteTime) : null;
    }
}

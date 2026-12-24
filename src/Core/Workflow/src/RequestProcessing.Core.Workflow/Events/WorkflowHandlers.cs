using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Events;

/// <summary>Contains one bounded projection value. The event owns its identity and revision.</summary>
/// <param name="State">Public opaque state code without payload or error details.</param>
public sealed record WorkflowProjection(string State);

/// <summary>Binds an installed, deterministic projection function to a single approved fact type.</summary>
public sealed class WorkflowHandler
{
    private readonly Func<WorkflowEvent, WorkflowProjection> project;

    private WorkflowHandler(string type, Func<WorkflowEvent, WorkflowProjection> project)
    {
        Type = type;
        this.project = project;
    }

    /// <summary>Identifies this handler's exact event major version.</summary>
    public string Type
    {
        get;
    }

    /// <summary>Registers code that derives a projection without performing an external effect.</summary>
    /// <typeparam name="T">Installed fact contract.</typeparam>
    /// <param name="handler">Pure function suitable for recovery and projection rebuilds.</param>
    /// <returns>A typed projection binding.</returns>
    public static WorkflowHandler For<T>(Func<WorkflowEvent, T, WorkflowProjection> handler) where T : WorkflowFact
    {
        ArgumentNullException.ThrowIfNull(handler);
        return new(WorkflowEventCodec.TypeName(typeof(T)), message => handler(message, (T)message.Data));
    }

    /// <summary>Runs a handler after the event type and route have been verified.</summary>
    /// <param name="message">Verified event.</param>
    /// <returns>A detached projection.</returns>
    internal WorkflowProjection Invoke(WorkflowEvent message) => project(message);
}

/// <summary>Resolves named configuration only against the program's approved routes and handlers.</summary>
public sealed class WorkflowHandlers
{
    private readonly Dictionary<string, WorkflowHandler> handlers = new(StringComparer.Ordinal);

    /// <summary>Checks that all approved types have exactly one installed binding.</summary>
    /// <param name="subscription">Frozen registration selected by the host.</param>
    /// <param name="bindings">Typed handlers shared by replicas of this consumer.</param>
    public WorkflowHandlers(WorkflowSubscription subscription, params WorkflowHandler[] bindings)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        if (bindings == null || bindings.Length != subscription.Types.Count || bindings.Any(binding =>
                binding == null || !subscription.Types.Contains(binding.Type) || !handlers.TryAdd(binding.Type, binding)))
        {
            throw new ReleaseFailure("invalid-event-handlers");
        }
        Subscription = subscription;
    }

    /// <summary>Gets the precise allowlist and generation covered by these handlers.</summary>
    public WorkflowSubscription Subscription
    {
        get;
    }

    /// <summary>Resolves a configured destination without letting the configuration supply code or routing details.</summary>
    /// <param name="name">Approved consumer identifier selected by configuration.</param>
    /// <param name="installed">Active routes for a single host.</param>
    /// <returns>The unique selected installation.</returns>
    public static WorkflowHandlers Select(string name, params WorkflowHandlers[] installed)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var routes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        WorkflowHandlers? selected = null;
        foreach (var item in installed)
        {
            if (item == null || !ids.Add(item.Subscription.Id) || !routes.Add(item.Subscription.Destination))
            {
                throw new ReleaseFailure("event-route-conflict");
            }
            if (item.Subscription.Id == name)
            {
                selected = item;
            }
        }
        return selected ?? throw new ReleaseFailure("unknown-subscription");
    }

    /// <summary>Projects validated data using the installed function after the host checks access.</summary>
    /// <param name="message">Original event on this subscription.</param>
    /// <returns>Bounded public projection state for the subject and revision.</returns>
    public WorkflowProjection Project(WorkflowEvent message)
    {
        WorkflowEventCodec.Validate(message);
        if (!Subscription.Matches(message))
        {
            throw new ReleaseFailure("event-route-mismatch");
        }
        var result = handlers[message.Type].Invoke(message);
        return result != null && WorkflowEventCodec.Token(result.State)
            ? result : throw new ReleaseFailure("invalid-event-projection");
    }
}

using System.Collections.Immutable;
using System.Text;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

namespace RequestProcessing.Core.Workflow.IntegrationTests.PresenceSimulation;

/// <summary>Distinguishes confirmed absence from an unanswered directory query.</summary>
internal enum ManagerStatus
{
    /// <summary>A direct manager is known at referral.</summary>
    Present,
    /// <summary>The directory positively reports no manager.</summary>
    Absent,
    /// <summary>No reliable reply is available.</summary>
    Unknown
}

/// <summary>Supplies synthetic authority snapshots for a single presence review.</summary>
internal static class PresenceScenario
{
    /// <summary>Counts Unicode scalars in the example policy, independently of the wire byte limit.</summary>
    internal const int ReasonLimit = 300;

    private const string Employee = "employee-17";
    private const string Requester = "requester-17";
    private const string Manager = "manager-17";
    private const string Pool = "example.presence-admins";
    private const string Unit = "north";

    private static TaskGrant Administrator(string actor, string unit = Unit, string permission = "Presence.Decide")
    {
        bool eligible = unit == Unit && permission == "Presence.Decide"
            && actor != Employee && actor != Requester;
        return new(actor, Pool, eligible ? ["approve", "reject"] : [], ReadReceipt: eligible);
    }

    /// <summary>Models initial routing, then a manager appointment and revocation of one administrator.</summary>
    /// <param name="profile">Pinned scripts and graph.</param>
    /// <param name="manager">Directory status at the original referral.</param>
    /// <param name="behavior">Optional scripted response fault.</param>
    /// <returns>Private immutable inputs including unauthorized external messages.</returns>
    internal static TaskScenario Create(PresenceProfile profile, ManagerStatus manager, OwnerBehavior? behavior = null)
    {
        var plan = profile.Plan;
        var owner = plan.Bindings.Links[plan.Command].Binding;
        var resolver = plan.Bindings.Links[plan.Resolver].Binding;
        ImmutableArray<ResolverAnswer> answers = manager switch
        {
            ManagerStatus.Present => [new("primaryAssigned", new("A-17", 3, "User", Manager, DateTimeOffset.UnixEpoch, "direct"))],
            ManagerStatus.Absent => [new("fallbackAssigned", new("A-17", 3, "CandidatePool", Pool, DateTimeOffset.UnixEpoch, "absent"))],
            _ => []
        };
        var direct = new TaskGrant(Manager, Manager, ["approve", "reject"]);
        ImmutableArray<TaskGrant> grants = [
            Administrator("admin-a"), Administrator("admin-b"),
            Administrator("visitor", permission: "Presence.Read"), Administrator("outsider", "south"),
            Administrator(Employee), Administrator(Requester)
        ];
        if (manager == ManagerStatus.Present)
        {
            grants = grants.Add(direct);
        }
        string[] disabled = ["deadline", "reminder", "assignmentChanged", "ownerCancelled", "ownerReturned",
            "ownerResubmitted", "transferApplied", "escalate", "ownerApproved", "ownerRejected"];
        var messages = disabled.Select(name => new TaskFact("event-" + name, name,
            name == "assignmentChanged" ? resolver : owner, 2, 1, 10, Employee)).ToImmutableArray();
        return new(WorkflowCoreTaskSimulator.Preview(plan), Employee, 9, profile.Scripts, answers,
            [grants, [direct, Administrator("admin-b")], []], [behavior ?? new()], messages);
    }

    private static bool ValidReason(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        int length = 0;
        for (int i = 0; i < text.Length;)
        {
            if (++length > ReasonLimit || !Rune.TryGetRuneAt(text, i, out var rune))
            {
                return false;
            }
            i += rune.Utf16SequenceLength;
        }
        return true;
    }

    /// <summary>Validates the synthetic channel input before constructing the conditional command.</summary>
    /// <param name="session">Assigned native run.</param>
    /// <param name="actor">Synthetic principal.</param>
    /// <param name="action">Requested presence action.</param>
    /// <param name="reason">Private text for a rejection.</param>
    /// <param name="id">Stable attempt identifier.</param>
    /// <returns>Command scoped to the initial actionable visit and revision.</returns>
    internal static DecisionAttempt Attempt(HumanTaskSession session, string actor = "admin-a", string action = "reject",
        string reason = "private-reason", string id = "D-17")
    {
        if (action == "reject" && !ValidReason(reason))
        {
            throw new ArgumentException("A valid bounded rejection reason is required.", nameof(reason));
        }
        return new(id, actor, action, session.Run, 2, 1, 3, 9, action == "reject" ? reason : action);
    }
}

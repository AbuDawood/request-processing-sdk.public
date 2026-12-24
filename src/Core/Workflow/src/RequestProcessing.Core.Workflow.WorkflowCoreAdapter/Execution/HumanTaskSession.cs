using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Simulation;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>Serializes synthetic human operations against one verified native instance.</summary>
public sealed class HumanTaskSession : IAsyncDisposable
{
    private readonly WorkflowCoreSession _native;
    private readonly TaskSimulationPlan _plan;
    private readonly TaskScenario _scenario;
    private readonly ServiceRegistry _registry;
    private readonly OwnerLedger _owner;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, DecisionReceipt> _attempts = new(StringComparer.Ordinal);
    private readonly Dictionary<(CapabilityRef, string), (TaskFact Fact, DecisionReceipt? Decision)> _facts = [];
    private readonly Dictionary<string, AssignmentReply> _resolved = new(StringComparer.Ordinal);
    private readonly Dictionary<long, string> _ownerFacts = [];
    private Tuple<string?, string, int>? _interaction;
    private TaskActivation? _task;
    private int _ordinal;
    private int _access;
    private int _requests;
    private long _confirmed;
    private bool _disposed;
    private string? _issue;
    private volatile TaskInspection _view;
    private ImmutableList<TaskObservation> _trace = [];
    private volatile AssignmentReply? _answer;

    /// <summary>Connects a verified private graph to its script state.</summary>
    /// <param name="native">Sole execution authority.</param>
    /// <param name="plan">Reviewed task graph.</param>
    /// <param name="scenario">Trusted fixture.</param>
    /// <param name="registry">Host-scoped registrations.</param>
    /// <param name="owner">Private decision ledger.</param>
    internal HumanTaskSession(WorkflowCoreSession native, TaskSimulationPlan plan, TaskScenario scenario, ServiceRegistry registry, OwnerLedger owner)
    {
        _native = native;
        _plan = plan;
        _scenario = scenario;
        _registry = registry;
        _owner = owner;
        _confirmed = owner.Revision;
        _view = Snapshot();
    }

    /// <summary>Identifies the simulation independently of provider pointers.</summary>
    public Guid Run { get; } = Guid.NewGuid();

    /// <summary>Returns a detached diagnostic view without changing the session.</summary>
    public TaskInspection Inspection => _view;

    /// <summary>Supplies the current synthetic resolver answer for controlled delivery.</summary>
    public AssignmentReply? Answer => _answer;
    private int Visit => _native.Current.Observations.Count;
    private SimulationObservation Wait => _native.Current.Observations[^1];
    private bool Live => _native.Current.Status == SimulationStatus.Waiting;
    private ImmutableArray<TaskGrant> Grants => _access < _scenario.Access.Length ? _scenario.Access[_access] : [];

    private TaskInspection Snapshot() => new(_scenario.Expected, _native.Current.Status, _trace, _requests,
        _owner.Calls, _owner.Effects, Math.Max(0, Visit - 1), _issue, _disposed);

    private string Record(string name, string status)
    {
        _trace = _trace.Add(new TaskObservation(_trace.Count + 1, Visit, Visit > 0 ? Wait.State : "", _task?.Ordinal ?? 0,
            _task?.Current?.Revision ?? 0, _confirmed, name, status, _issue));
        _view = Snapshot();
        return status;
    }

    private async Task<T> Exclusive<T>(Func<Task<T>> work, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await work();
        }
        finally
        {
            _view = Snapshot();
            _gate.Release();
        }
    }

    private T Resolve<T>(IServiceScope scope, string slot) where T : class =>
        _registry.Resolve<T>(scope.ServiceProvider, _plan.Bindings, _plan.Manifest.Reference, slot);

    private async Task<IServiceScope> Scope(CancellationToken token) =>
        await _native.OpenInvocationAsync(Wait.VisitId, token, task: true)
            ?? throw new BindingFailure("unverified-subscription", "/task");

    /// <summary>Observes the new native wait before releasing a resolver invocation.</summary>
    /// <param name="token">Observation cancellation.</param>
    /// <returns>Completes after recording the visit and pending intent.</returns>
    internal async Task EnterAsync(CancellationToken token)
    {
        _answer = null;
        if (Visit == 0)
        {
            Record("start", "unavailable");
            return;
        }
        _issue = null;
        if (!_plan.Sites.TryGetValue(Wait.State, out var site))
        {
            _task?.Close();
            _task = null;
        }
        else
        {
            _task ??= new TaskActivation(Run, _plan.Key, ++_ordinal);
            if (site.Kind == null)
            {
                _task.Suspend(_task.MinimumRevision);
            }
            if (site.Resolve)
            {
                using var scope = await Scope(token);
                var service = Resolve<ScriptedTaskAuthority>(scope, _plan.Resolver);
                var input = service.Input(_plan.Resolver, _scenario.Subject);
                var operation = ScriptedTaskAuthority.Hash(_plan.Manifest.Reference, Run, Visit, Wait.SourcePath,
                    _plan.Resolver, 1, _task.Ordinal, _plan.Key, _task.MinimumRevision, input);
                var intent = new ResolutionIntent(Run, _task.Ordinal, Visit, _task.MinimumRevision,
                    _plan.Bindings.Links[_plan.Resolver].Binding, input, operation);
                _task.Begin(intent);
                _answer = service.Resolve(intent, _requests++);
                _issue = _answer == null ? "awaiting-resolver" : null;
            }
        }
        Record("visit", Wait.Checkpoint);
    }

    private async Task<bool> Apply(string name, string evidence, CancellationToken token)
    {
        var result = await _native.ApplyTaskAsync(new TaskWake(Wait.VisitId, name, evidence), token);
        if (result.Status is SimulationStatus.Completed or SimulationStatus.Waiting)
        {
            return true;
        }
        _issue = "unconfirmed-checkpoint";
        Record(name, "inconclusive");
        return false;
    }

    /// <summary>Offers the registered resolver response to its original visit.</summary>
    /// <param name="reply">Candidate correlated answer.</param>
    /// <param name="token">Cancels before publication or during checkpoint observation.</param>
    /// <returns>Applied, stale, conflict or previous disposition.</returns>
    public Task<string> DeliverAsync(AssignmentReply reply, CancellationToken token = default) => Exclusive(async () =>
    {
        if (reply?.Intent?.Operation is null || reply.Assignment is null)
        {
            return "stale";
        }
        if (_resolved.TryGetValue(reply.Intent.Operation, out var previous))
        {
            if (previous == reply)
            {
                return "applied";
            }
            if (_task?.Ordinal == reply.Intent.Activation && _task.Current?.Revision == reply.Assignment.Revision
                && reply.Intent == previous.Intent && Live)
            {
                _issue = "assignment-conflict";
            }
            return Record("resolver", "conflict");
        }
        if (!Live || _task == null || _answer != reply || _issue == "assignment-conflict")
        {
            return Record("resolver", "stale");
        }
        var kind = _plan.Policy.Assignments.Single(x => x.Name == reply.Outcome).Value;
        var status = _task.Check(reply, kind);
        if (status != "ready")
        {
            _issue = "assignment-" + status;
            return Record("resolver", status);
        }
        if (!await Apply(reply.Outcome, ScriptedTaskAuthority.Hash(reply), token))
        {
            return "inconclusive";
        }
        _task.Confirm(reply, kind);
        _resolved.Add(reply.Intent.Operation, reply);
        await EnterAsync(CancellationToken.None);
        await RefreshEligibility();
        return Record(reply.Outcome, "applied");
    }, token);

    private async Task RefreshEligibility()
    {
        if (!Live || _task?.Current == null || _issue is not (null or "no-eligible-actor"))
        {
            return;
        }
        using var scope = await Scope(CancellationToken.None);
        var authority = Resolve<ScriptedTaskAuthority>(scope, _plan.Authorization);
        _issue = !Grants.IsDefaultOrEmpty && Grants.Any(g => authority.Actions(g.Actor, _task.Current, Grants).Length > 0)
            ? null : "no-eligible-actor";
    }

    /// <summary>Advances only the scripted eligibility clock.</summary>
    /// <returns>Completes after refreshing the current fixture policy.</returns>
    public Task AdvanceAccessAsync() => Exclusive(async () =>
    {
        _access++;
        await RefreshEligibility();
        return Record("eligibility", "changed");
    }, CancellationToken.None);

    private async Task<ImmutableArray<string>> Allowed(string actor, CancellationToken token)
    {
        if (!Live || _task?.Current == null || _task.Blocked || _issue != null)
        {
            return [];
        }
        using var scope = await Scope(token);
        return Resolve<ScriptedTaskAuthority>(scope, _plan.Authorization).Actions(actor, _task.Current, Grants);
    }

    /// <summary>Reads available actions without reserving the task.</summary>
    /// <param name="actor">Opaque fixture handle.</param>
    /// <returns>Current actions or an empty list.</returns>
    public Task<ImmutableArray<string>> ViewAsync(string actor) => Exclusive(() =>
        _task?.Reservation != null ? Task.FromResult(ImmutableArray<string>.Empty) : Allowed(actor, CancellationToken.None), CancellationToken.None);

    /// <summary>Pins the first trusted allocation to this private session across client instances.</summary>
    /// <param name="tenant">Allowed tenant of the task.</param>
    /// <param name="owner">Allowed subject owner.</param>
    /// <param name="maximumInputScalars">Trusted text limit for this session.</param>
    internal void BindInteraction(string? tenant, string owner, int maximumInputScalars)
    {
        var binding = Tuple.Create(tenant, owner, maximumInputScalars);
        var previous = Interlocked.CompareExchange(ref _interaction, binding, null);
        if (previous != null && !previous.Equals(binding))
        {
            throw new ReleaseFailure("admission-forbidden");
        }
    }

    /// <summary>Observes eligible actions and revisions within a single exclusive read.</summary>
    /// <param name="actor">Revalidates the authenticated reviewer.</param>
    /// <param name="token">Cancels the read.</param>
    /// <returns>The current conditional view or no disclosure.</returns>
    internal Task<InteractionView?> ObserveAsync(Func<string> actor, CancellationToken token) =>
        Exclusive<InteractionView?>(async () =>
        {
            var actions = await Allowed(actor(), token);
            return actions.IsDefaultOrEmpty || _task?.Current == null || _task.Reservation != null
                ? null : new InteractionView(Run, _task.Key, Visit, _task.Ordinal, _task.Current.Revision, _confirmed, actions);
        }, token);

    /// <summary>Uses the same reservation and owner checks for a single embedded decision.</summary>
    /// <param name="actor">Live reviewer verification under the gate.</param>
    /// <param name="decision">Original authenticated view and choice.</param>
    /// <param name="token">Cancels the operation.</param>
    /// <returns>Original disposition for equivalent repeats and conflict for changed input.</returns>
    internal Task<string> InteractAsync(Func<string> actor, InteractionDecision decision, CancellationToken token) =>
        Exclusive(async () =>
        {
            var view = decision.View;
            if (view.Run != Run || view.TaskKey != _plan.Key)
            {
                throw new ReleaseFailure("admission-forbidden");
            }
            var request = new DecisionAttempt(decision.AttemptId, actor(), decision.Action, Run, view.Visit,
                view.Activation, view.Assignment, view.OwnerRevision, decision.Input);
            var status = await Reserve(request, token);
            if (status != "reserved")
            {
                return status;
            }
            try
            {
                return await Commit(request, token, actor);
            }
            catch (Exception) when (_task?.Reservation is { Status: "reserved" } unsent && unsent.Attempt == request)
            {
                Settle(unsent with
                {
                    Status = "refused"
                });
                throw;
            }
        }, token);

    /// <summary>Reads or reconciles the original authorized outcome without submitting another decision.</summary>
    /// <param name="actor">Live reviewer verification under the gate.</param>
    /// <param name="id">Original decision key.</param>
    /// <param name="reconcile">Consult the original owner when the status is uncertain.</param>
    /// <param name="token">Cancels the read.</param>
    /// <returns>The authorized status, or null when unavailable.</returns>
    internal Task<string?> ReceiptAsync(Func<string> actor, string id, bool reconcile, CancellationToken token) =>
        Exclusive<string?>(async () =>
        {
            var reviewer = actor();
            if (!_attempts.TryGetValue(id, out var receipt) || !CanRead(reviewer, receipt))
            {
                return null;
            }
            return reconcile ? await Reconcile(receipt) : receipt.Status;
        }, token);

    private bool CanRead(string actor, DecisionReceipt receipt)
    {
        if (actor != receipt.Attempt.Actor || Grants.IsDefaultOrEmpty)
        {
            return false;
        }
        var matches = Grants.Where(x => x.Actor == actor && x.Target == receipt.Target).Take(2).ToArray();
        return matches.Length == 1 && matches[0].ReadReceipt;
    }

    /// <summary>Returns the original target and actor only for an independently authorized receipt view.</summary>
    /// <param name="actor">Current fixture handle.</param>
    /// <param name="id">Original command key.</param>
    /// <returns>Redacted audit values or no disclosure.</returns>
    public Task<DecisionAudit?> AuditAsync(string actor, string id) => Exclusive(() => Task.FromResult(
        _attempts.TryGetValue(id, out var receipt) && CanRead(actor, receipt)
            ? new DecisionAudit(actor, receipt.Target, receipt.Attempt.Assignment, receipt.Attempt.Action, receipt.Status, receipt.Outcome)
            : null), CancellationToken.None);

    /// <summary>Looks up a decision only for its authorized original actor.</summary>
    /// <param name="actor">Current handle.</param>
    /// <param name="id">Attempt identity.</param>
    /// <returns>Safe disposition or no disclosure.</returns>
    public Task<string?> LookupAsync(string actor, string id) => Exclusive(() => Task.FromResult(
        _attempts.TryGetValue(id, out var receipt) && CanRead(actor, receipt) ? receipt.Status : null), CancellationToken.None);

    /// <summary>Reserves an eligible decision without invoking the owner.</summary>
    /// <param name="request">Exact conditional command.</param>
    /// <param name="token">Cancels before reservation.</param>
    /// <returns>Current disposition, including an authorized duplicate.</returns>
    public Task<string> ReserveAsync(DecisionAttempt request, CancellationToken token = default) =>
        Exclusive(() => Reserve(request, token), token);

    private async Task<string> Reserve(DecisionAttempt request, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(request.Id))
        {
            return "denied";
        }
        if (_attempts.TryGetValue(request.Id, out var previous))
        {
            return CanRead(request.Actor, previous) ? previous.Replay(request, previous.Digest) : "denied";
        }
        if (_task == null || !(await Allowed(request.Actor, token)).Contains(request.Action))
        {
            return "denied";
        }
        using var scope = await Scope(token);
        var authority = Resolve<ScriptedTaskAuthority>(scope, _plan.Authorization);
        var input = authority.Input(_plan.Command, request.Input);
        // Reject invalid evidence before acquiring a reservation, including the owner's receipt shape.
        authority.CheckResult(_plan.Command, _plan.Policy.Actions.Single(x => x.Name == request.Action).Value, request.Id);
        var digest = ScriptedTaskAuthority.Hash(_plan.Manifest.Reference, _scenario.Subject, _plan.Key, request, input);
        var status = _task.Reserve(request, digest, Visit, _confirmed, true);
        if (status == "reserved")
        {
            _attempts.Add(request.Id, _task.Reservation!);
        }
        return Record("decision", status);
    }

    /// <summary>Submits only a matching, still authorized reservation once.</summary>
    /// <param name="request">Previously reserved human action.</param>
    /// <param name="token">Cancels before dispatch or during observation.</param>
    /// <returns>Owner disposition or uncertainty.</returns>
    public Task<string> CommitAsync(DecisionAttempt request, CancellationToken token = default) =>
        Exclusive(() => Commit(request, token), token);

    private async Task<string> Commit(DecisionAttempt request, CancellationToken token, Func<string>? actor = null)
    {
        if (string.IsNullOrWhiteSpace(request.Id) || !_attempts.TryGetValue(request.Id, out var receipt) || receipt.Attempt.Actor != request.Actor)
        {
            return "denied";
        }
        if (receipt.Attempt != request || receipt.Status != "reserved")
        {
            return CanRead(request.Actor, receipt) ? receipt.Replay(request, receipt.Digest) : "denied";
        }
        if (!(await Allowed(request.Actor, token)).Contains(request.Action))
        {
            Settle(receipt with
            {
                Status = "refused"
            });
            return "denied";
        }
        DecisionReceipt? result;
        using (var scope = await Scope(token))
        {
            var owner = Resolve<ScriptedTaskOwner>(scope, _plan.Command);
            var outcome = _plan.Policy.Actions.Single(x => x.Name == request.Action).Value;
            _ = actor?.Invoke();
            token.ThrowIfCancellationRequested();
            // Once the owner may have received this call, only its evidence can release the reservation.
            Settle(receipt with
            {
                Status = "uncertain"
            });
            result = owner.Invoke(receipt, _plan.Command, outcome);
        }
        var status = result == null ? "uncertain" : await Confirm(result);
        token.ThrowIfCancellationRequested();
        return status;
    }

    private string Settle(DecisionReceipt receipt)
    {
        _task!.Settle(receipt);
        _attempts[receipt.Attempt.Id] = receipt;
        return Record("decision", receipt.Status);
    }

    /// <summary>Reconciles an original receipt or verifies a recorded owner notification without repeating the command.</summary>
    /// <param name="actor">Authorized original reviewer.</param>
    /// <param name="id">Original attempt.</param>
    /// <param name="notification">Deliver the fixture owner's original notification instead of lookup.</param>
    /// <param name="token">Observation cancellation.</param>
    /// <returns>Verified status, conflict for contradictory evidence, or uncertain while evidence is missing.</returns>
    public Task<string> ReconcileAsync(string actor, string id, bool notification = false, CancellationToken token = default) =>
        Exclusive(async () =>
        {
            if (!_attempts.TryGetValue(id, out var receipt) || !CanRead(actor, receipt))
            {
                return "denied";
            }
            var status = notification ? await ConfirmNotification(receipt) : await Reconcile(receipt);
            token.ThrowIfCancellationRequested();
            return status;
        }, token);

    private async Task<string> Reconcile(DecisionReceipt receipt)
    {
        if (receipt.Status != "uncertain" || !Live || _owner.Find(receipt.Attempt.Id) is not { } result)
        {
            return receipt.Status;
        }
        return await Confirm(result);
    }

    private async Task<string> ConfirmNotification(DecisionReceipt known)
    {
        var request = known.Attempt;
        if (_owner.Notification(request.Id) is not { } notice)
        {
            return known.Status;
        }
        var (fact, operation, result) = notice;
        var key = (fact.Producer, fact.Id);
        if (string.IsNullOrWhiteSpace(fact.Id) || operation != _plan.Command
            || fact.Producer != _plan.Bindings.Links[_plan.Command].Binding || fact.Subject != _scenario.Subject
            || fact.Visit != request.Visit || fact.Activation != request.Activation || fact.Revision != request.Owner + 1
            || result.Attempt != request || result.Target != known.Target || result.Digest != known.Digest
            || result.Status != "applied" || result.Outcome != fact.Name
            || fact.Name != _plan.Policy.Actions.Single(x => x.Name == request.Action).Value)
        {
            return "conflict";
        }
        if (_facts.TryGetValue(key, out var previous))
        {
            return previous.Fact == fact && previous.Decision == result ? "applied" : "conflict";
        }
        if (known.Status == "uncertain")
        {
            if (!Live)
            {
                return known.Status;
            }
            var status = await Confirm(result);
            if (status != "applied")
            {
                return status;
            }
        }
        // A late notification must match the settled attempt even after a later cancellation.
        if (_attempts[request.Id] != result || !_ownerFacts.TryGetValue(fact.Revision, out var winner) || winner != fact.Name)
        {
            return "conflict";
        }
        _facts.Add(key, (fact, result));
        return "applied";
    }

    private async Task<string> Confirm(DecisionReceipt result)
    {
        if (_task?.Reservation is not { } pending || pending.Attempt != result.Attempt || pending.Digest != result.Digest
            || pending.Target != result.Target || _issue == "assignment-conflict")
        {
            return "conflict";
        }
        if (result.Status == "refused")
        {
            return Settle(result);
        }
        // Once the owner has committed, finish under the session's checkpoint deadline even if the caller leaves.
        if (result.Outcome == null || _owner.Revision != result.Attempt.Owner + 1
            || !await Apply(result.Outcome, ScriptedTaskAuthority.Hash(result), CancellationToken.None))
        {
            return "uncertain";
        }
        _confirmed = _owner.Revision;
        _ownerFacts.Add(_confirmed, result.Outcome);
        Settle(result);
        await EnterAsync(CancellationToken.None);
        return Record(result.Outcome, "applied");
    }

    /// <summary>Delivers a preinstalled external message without allowing the caller to invent authority.</summary>
    /// <param name="index">Position in the immutable fixture.</param>
    /// <param name="token">Delivery cancellation.</param>
    /// <returns>Applied, denied, stale, pending or conflicting disposition.</returns>
    public Task<string> FactAsync(int index, CancellationToken token = default) => Exclusive(async () =>
    {
        if ((uint)index >= (uint)_scenario.Facts.Length)
        {
            return "denied";
        }
        var fact = _scenario.Facts[index];
        var key = (fact.Producer, fact.Id);
        if (_facts.TryGetValue(key, out var original))
        {
            return original.Decision == null && original.Fact == fact ? "applied" : "conflict";
        }
        if (Visit == 0 || fact.Subject != _scenario.Subject || fact.Visit < 1 || fact.Visit > Visit || string.IsNullOrWhiteSpace(fact.Id))
        {
            return "denied";
        }
        var source = _native.Current.Observations[fact.Visit - 1].State;
        var rule = _plan.Policy.Inbound.SingleOrDefault(x => x.State == source && x.Name == fact.Name && x.Producer == fact.Producer);
        if (rule == null)
        {
            return "denied";
        }
        if (!_trace.Any(t => t.Visit == fact.Visit && t.Activation == fact.Activation && t.Event == "visit"))
        {
            return "stale";
        }
        if (rule.Kind == FactKind.Cancellation && _ownerFacts.TryGetValue(fact.Revision, out var winner))
        {
            if (winner != fact.Name)
            {
                return Record("owner", "conflict");
            }
            _facts.Add(key, (fact, null));
            return "applied";
        }
        if (!Live)
        {
            if (_native.Current.Status == SimulationStatus.Completed && rule.Kind == FactKind.Cancellation
                && fact.Revision > _confirmed && fact.Activation == _ordinal)
            {
                _owner.Cancel(fact.Revision);
                _confirmed = fact.Revision;
                _ownerFacts.Add(_confirmed, fact.Name);
                _facts.Add(key, (fact, null));
                return Record(fact.Name, "history");
            }
            return "stale";
        }
        if (fact.Visit != Visit || fact.Activation != (_task?.Ordinal ?? 0) || _issue == "assignment-conflict")
        {
            return "stale";
        }
        var hold = _task?.Reservation;
        if (hold != null && (hold.Status == "uncertain" || rule.Kind != FactKind.Cancellation))
        {
            return "pending";
        }
        if (rule.Kind == FactKind.Reassignment && fact.Revision <= _task!.MinimumRevision
            || rule.Kind == FactKind.Cancellation && fact.Revision <= _confirmed
            || rule.Kind == FactKind.External && fact.Revision != _confirmed)
        {
            return "stale";
        }
        if (!await Apply(fact.Name, ScriptedTaskAuthority.Hash(fact), token))
        {
            return "inconclusive";
        }
        _facts.Add(key, (fact, null));
        if (rule.Kind == FactKind.Reassignment)
        {
            _task!.Suspend(fact.Revision);
        }
        if (rule.Kind == FactKind.Cancellation)
        {
            _owner.Cancel(fact.Revision);
            _confirmed = fact.Revision;
            _ownerFacts.Add(_confirmed, fact.Name);
            if (hold != null)
            {
                Settle(hold with
                {
                    Status = "cancelled"
                });
            }
        }
        await EnterAsync(CancellationToken.None);
        return Record(fact.Name, "applied");
    }, token);

    /// <summary>Releases this host after any in-flight observation.</summary>
    /// <returns>Completes after shutdown and scoped service disposal.</returns>
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (!_disposed)
            {
                await _native.DisposeAsync();
                _disposed = true;
                _answer = null;
                _view = Snapshot();
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}

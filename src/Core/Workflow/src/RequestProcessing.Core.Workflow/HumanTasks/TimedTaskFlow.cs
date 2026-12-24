using System.Collections.Immutable;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;

namespace RequestProcessing.Core.Workflow.HumanTasks;

/// <summary>Validates trusted task evidence and accepts state changes only against native checkpoints.</summary>
public sealed class TimedTaskFlow
{
    private readonly TaskSimulationPlan _plan;

    /// <summary>Binds evaluations to an independently checked timed installation.</summary>
    /// <param name="plan">Selected release including its host and clock policies.</param>
    public TimedTaskFlow(TaskSimulationPlan plan)
    {
        if (plan.Policy.Timing == null)
        {
            throw new ReleaseFailure("invalid-task-profile");
        }
        _plan = plan;
    }

    /// <summary>Opens the first activation and resolver after the native start is confirmed.</summary>
    /// <param name="runId">Admitted public run.</param>
    /// <param name="reference">Independently restored start reference.</param>
    /// <param name="confirmation">Evidence of the committed native wait.</param>
    /// <param name="subject">Protected review subject.</param>
    /// <param name="requester">Original requester, also excluded from self-review.</param>
    /// <param name="ownerRevision">Initial business owner revision.</param>
    /// <param name="roundStartedAt">Original trusted business anchor.</param>
    /// <returns>The initial snapshot to persist with the resolver intent.</returns>
    public TimedTaskSnapshot Start(Guid runId, string reference, StartConfirmation confirmation, string subject,
        string requester, long ownerRevision, DateTimeOffset roundStartedAt)
    {
        confirmation.Verify(reference);
        if (confirmation.State != _plan.Start || runId == Guid.Empty || ownerRevision < 1 || roundStartedAt == default
            || string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(requester))
        {
            throw new ReleaseFailure("invalid-confirmation");
        }
        var start = new TimedTaskSnapshot(runId, reference, _plan.Digest, subject, requester, confirmation.State,
            confirmation.VisitId, ownerRevision, roundStartedAt.ToUniversalTime());
        return start with
        {
            Pending = Request(start, _plan.Resolver)
        };
    }

    /// <summary>Checks a host-authenticated input without performing I/O or predicting a native successor.</summary>
    /// <param name="current">Last committed snapshot for this run.</param>
    /// <param name="input">Verified producer evidence or a private scheduled wake.</param>
    /// <param name="acceptedUtc">Immutable acceptance time, preserved through recovery.</param>
    /// <returns>A local result or a named wake to confirm before publishing any effects.</returns>
    public TimedTaskDecision Evaluate(TimedTaskSnapshot current, TimedTaskInput input, DateTimeOffset acceptedUtc)
    {
        if (current.PlanDigest != _plan.Digest || !_plan.States.ContainsKey(current.State) || acceptedUtc == default
            || string.IsNullOrWhiteSpace(input.Id) || string.IsNullOrWhiteSpace(input.Name) || string.IsNullOrWhiteSpace(input.VisitId))
        {
            throw new ReleaseFailure("invalid-task-input");
        }
        var digest = Hash(new
        {
            current.RunId,
            current.PlanDigest,
            current.VisitId,
            input,
            acceptedUtc.UtcTicks
        });
        TimedTaskDecision Local(string status, TimedTaskSnapshot? update = null) =>
            new(status, null, digest, update ?? current, input);
        TimedTaskDecision Conflict() => Local("reconcile", current with
        {
            Blocked = true
        });
        TimedTaskDecision Report(AssignmentEvidence target, string status, TransferReceipt? receipt = null)
        {
            if (Contradicts(current, target))
            {
                return Conflict();
            }
            if (current.Pending?.Slot != _plan.Resolver || current.AssignmentFloor != target.Revision)
            {
                return Local(status);
            }
            // A second source can supply the missing detail. Only the live resolver may install it.
            return Local(status, current with
            {
                Reported = current.Reported ?? target,
                Transfers = receipt == null ? current.Transfers : current.Transfers.Add(receipt)
            });
        }
        TimedTaskDecision Wake(ImmutableArray<TimedTaskClock> clocks = default) => _plan.States[current.State].Transitions.ContainsKey(input.Name)
            ? new("applied", input.Name, digest, current, input)
            {
                EntryTimers = clocks.IsDefault ? [] : clocks
            }
            : Local("reconcile");
        if (current.Blocked && !_plan.Timers.ContainsKey(input.Name))
        {
            return Local("reconcile");
        }
        var here = current.VisitId == input.VisitId && current.Activation == input.Activation;
        var decision = _plan.Policy.Actions.FirstOrDefault(x => x.Value == input.Name);
        var rule = _plan.Policy.Inbound.FirstOrDefault(x => x.State == current.State && x.Name == input.Name);
        if (decision != null || rule?.Kind is FactKind.Cancellation or FactKind.External)
        {
            if (input.Producer != (decision == null ? rule!.Producer : _plan.Bindings.Links[_plan.Command].Binding))
            {
                return Local("denied");
            }
            var prior = current.Outcomes.FirstOrDefault(x => x.Revision == input.Revision);
            if (prior != null)
            {
                return prior == OwnerResult(input) ? Local("duplicate") : Conflict();
            }
        }
        if (current.Closed)
        {
            return Local("closed");
        }
        if (_plan.Timers.TryGetValue(input.Name, out var timer))
        {
            if (input.Producer != null || input.Operation != null || input.Assignment != null || input.RoundStartedAt != null
                || input.Attempt != null || input.Grant != null || input.Sequence != 0 || input.Revision != 0)
            {
                return Local("denied");
            }
            if (!here)
            {
                return Local("stale");
            }
            if (current.Assignment is not { Kind: "User" } individual)
            {
                return Local("disabled");
            }
            var clock = current.Timers.FirstOrDefault(x => x.Name == input.Name);
            if (clock == null)
            {
                return Local("consumed");
            }
            var anchor = timer.Anchor == "assignedAt" ? individual.Effective : current.RoundStartedAt;
            if (clock.AnchorUtc != anchor || clock.DueUtc != timer.Due(anchor))
            {
                return Conflict();
            }
            if (acceptedUtc < clock.DueUtc)
            {
                return Local("early");
            }
            if (!current.Blocked && timer.Target != null)
            {
                return Wake();
            }
            // Retire only this occurrence, even while a conflict prevents every native wake and effect.
            return Local(current.Blocked ? "reconcile" : "applied", current with
            {
                Timers = current.Timers.Remove(clock)
            });
        }
        if (input.Name == "reserved")
        {
            return Reserve(current, input, acceptedUtc, digest);
        }
        if (decision != null || input.Name is "uncertain" or "refused")
        {
            if (input.Producer != _plan.Bindings.Links[_plan.Command].Binding)
            {
                return Local("denied");
            }
            if (decision != null && input.Revision <= current.OwnerRevision)
            {
                return Local("stale");
            }
            if (current.Activation == 0 && decision != null && input.Revision > current.OwnerRevision)
            {
                return Local("reconcile");
            }
            if (current.Reservation is not { } receipt || input.Operation != receipt.Attempt.Id
                || input.Activation != current.Activation || input.VisitId != current.ReservationVisitId
                || receipt.Attempt.Owner != current.OwnerRevision)
            {
                return Local("stale");
            }
            if (decision != null)
            {
                return decision.Name == receipt.Attempt.Action && input.Revision == current.OwnerRevision + 1 ? Wake() : Conflict();
            }
            var changed = receipt with
            {
                Status = input.Name
            };
            return input.Name == "uncertain"
                ? Local("uncertain", current with
                {
                    Reservation = changed
                })
                : Local("refused", Settle(current, changed));
        }
        if (rule != null)
        {
            if (rule.Producer != input.Producer)
            {
                return Local("denied");
            }
            if (rule.Kind == FactKind.Reassignment)
            {
                if (input.Activation != current.Activation || input.Revision <= 0
                    || input.Assignment != null && input.Assignment.Revision != input.Revision)
                {
                    return Local("stale");
                }
                if (input.Assignment is { } change && (change.Kind is not ("User" or "CandidatePool")
                    || !ValidTarget(change, change.Kind) || change.Effective > acceptedUtc))
                {
                    return Local("reconcile");
                }
                if (input.Revision == current.AssignmentFloor)
                {
                    return input.Assignment == null ? Local("duplicate") : Report(input.Assignment, "duplicate");
                }
                if (input.Assignment != null && Contradicts(current, input.Assignment))
                {
                    return Conflict();
                }
                return here && input.Revision > current.AssignmentFloor ? Wake() : Local("stale");
            }
            if (!here || input.Revision <= current.OwnerRevision)
            {
                return Local("stale");
            }
            if (rule.Kind == FactKind.External && (input.RoundStartedAt is not { } anchor
                || anchor <= current.RoundStartedAt || anchor > acceptedUtc))
            {
                return Local("stale");
            }
            return Wake();
        }
        var assignment = _plan.Policy.Assignments.FirstOrDefault(x => x.Name == input.Name);
        if (assignment != null)
        {
            if (input.Producer != _plan.Bindings.Links[_plan.Resolver].Binding)
            {
                return Local("denied");
            }
            if (!here || current.Pending?.Slot != _plan.Resolver || input.Operation != current.Pending.Operation)
            {
                return Local("stale");
            }
            if (input.Assignment is { } target && (target.Effective == default || target.Effective > acceptedUtc
                || input.RoundStartedAt != null && input.RoundStartedAt != current.RoundStartedAt))
            {
                return Conflict();
            }
            if (!ValidTarget(input.Assignment, assignment.Value) || input.Assignment!.Revision < current.AssignmentFloor)
            {
                return Local("reconcile");
            }
            if (Contradicts(current, input.Assignment))
            {
                return Conflict();
            }
            // Compute even a calendar-based destination before a native transition could become irreversible.
            try
            {
                return assignment.Value == "User" ? Wake(Arm(current, input.Assignment)) : Wake();
            }
            catch (ReleaseFailure error) when (error.Code is "invalid-deadline" or "missing-local-time" or "ambiguous-local-time")
            {
                return Conflict();
            }
        }
        if (input.Name is "transferApplied" or "transferDeferred" or "transferSuperseded")
        {
            var transfer = _plan.Timers.Values.SingleOrDefault(x => x.Target != null);
            if (transfer == null || input.Producer != _plan.Bindings.Links[transfer.Request].Binding)
            {
                return Local("denied");
            }
            if (string.IsNullOrWhiteSpace(input.Operation) || input.Sequence <= 0 || input.Activation != current.Activation)
            {
                return Local("stale");
            }
            var retired = current.Superseded.FirstOrDefault(x => x.Operation == input.Operation);
            if (retired != null && (retired.VisitId != input.VisitId || retired.Activation != input.Activation
                || retired.Slot != transfer.Request || retired.Producer != input.Producer))
            {
                return Local("stale");
            }
            var next = Transfer(input);
            var prior = current.Transfers.LastOrDefault(x => x.Operation == next.Operation && x.Sequence == next.Sequence);
            if (prior != null)
            {
                return prior == next ? Local("duplicate") : Conflict();
            }
            var last = current.Transfers.LastOrDefault(x => x.Operation == next.Operation);
            if (last != null && last.Name != "transferDeferred")
            {
                return input.Name == "transferDeferred" ? Local("stale") : last.Digest == next.Digest ? Local("duplicate") : Conflict();
            }
            if (retired != null)
            {
                if (input.Name != "transferApplied" || input.Sequence < last?.Sequence
                    || !ValidTarget(input.Assignment, "CandidatePool") || input.Assignment!.Revision <= retired.Revision
                    || input.Assignment.Effective > acceptedUtc || input.Revision != 0 && input.Revision != input.Assignment.Revision)
                {
                    return Local("stale");
                }
                return Report(input.Assignment, "stale", next);
            }
            if (current.Pending is not { } request || request.Slot != transfer.Request || input.Operation != request.Operation
                || input.VisitId != request.VisitId && !here || input.Sequence < last?.Sequence)
            {
                return Local("stale");
            }
            if (input.Name == "transferApplied" && input.Assignment?.Effective > acceptedUtc)
            {
                return Conflict();
            }
            if (input.Name == "transferApplied" && (current.Reservation != null
                || !ValidTarget(input.Assignment, "CandidatePool") || input.Assignment!.Revision <= request.Revision))
            {
                return Local("reconcile");
            }
            return last != null && input.Name == "transferDeferred"
                ? Local("applied", current with
                {
                    Transfers = current.Transfers.Add(next)
                }) : Wake();
        }
        return input.Producer == null ? Local("disabled") : Local("denied");
    }

    /// <summary>Verifies the selected edge against a committed native successor and enters its confirmed visit.</summary>
    /// <param name="decision">Original or deterministically restored wake proposal.</param>
    /// <param name="request">Actual fenced provider request for that input.</param>
    /// <param name="proof">Verified provider checkpoint for the same request.</param>
    /// <returns>Confirmed task evidence, including any new obligations for atomic settlement.</returns>
    public TimedTaskSnapshot Confirm(TimedTaskDecision decision, SignalRequest request, SignalCheckpoint proof)
    {
        proof.Verify(request);
        var source = decision.Snapshot;
        if (source.PlanDigest != _plan.Digest || request.RunId != source.RunId || request.VisitId != source.VisitId
            || request.Reference != source.Reference || request.State != source.State || request.Signal != decision.Signal
            || request.InputDigest != decision.Digest || request.Deployment.ReleaseDigest != _plan.Digest
            || request.Deployment.Target != _plan.Manifest.Target || request.Deployment.Manifest != _plan.Manifest.Reference
            || request.Ordinal != source.Visit
            || !_plan.States[source.State].Transitions.TryGetValue(proof.Signal, out var target) || proof.NextState != target
            || proof.Completed != _plan.States[target].IsTerminal)
        {
            throw new ReleaseFailure("invalid-checkpoint");
        }

        var input = decision.Input;
        var next = source with
        {
            State = proof.NextState,
            VisitId = proof.NextVisitId,
            Visit = checked(source.Visit + 1),
            Timers = [],
            Assignment = null,
            Pending = null,
            Closed = proof.Completed
        };

        if (!_plan.Sites.TryGetValue(target, out var site))
        {
            if (source.Reservation != null)
            {
                var status = _plan.Policy.Actions.Any(x => x.Value == input.Name) ? "applied" : "cancelled";
                next = Settle(next, source.Reservation with
                {
                    Status = status,
                    Outcome = input.Name
                });
            }
            return next with
            {
                Activation = 0,
                Reported = null,
                OwnerRevision = input.Revision,
                Outcomes = next.Outcomes.Add(OwnerResult(input))
            };
        }
        if (_plan.Timers.TryGetValue(input.Name, out var clock))
        {
            return next with
            {
                Pending = Request(source, clock.Request)
            };
        }
        if (input.Name is "transferApplied" or "transferDeferred" or "transferSuperseded")
        {
            next = next with
            {
                Transfers = next.Transfers.Add(Transfer(input))
            };
            if (input.Name == "transferDeferred")
            {
                return next with
                {
                    Pending = source.Pending
                };
            }
        }
        if (site.Resolve)
        {
            if (source.Activation == 0)
            {
                next = next with
                {
                    Activation = checked(source.Round + 1),
                    Round = checked(source.Round + 1),
                    OwnerRevision = input.Revision,
                    Outcomes = next.Outcomes.Add(OwnerResult(input)),
                    RoundStartedAt = input.RoundStartedAt!.Value.ToUniversalTime(),
                    AssignmentFloor = 0,
                    Reported = null
                };
            }
            else if (input.Name != "transferSuperseded")
            {
                next = next with
                {
                    AssignmentFloor = input.Revision,
                    Reported = input.Assignment
                };
                if (source.Pending is { } prior && prior.Slot != _plan.Resolver)
                {
                    next = next with
                    {
                        Superseded = next.Superseded.Add(prior)
                    };
                }
            }
            return next with
            {
                Pending = Request(next, _plan.Resolver)
            };
        }
        var assignment = input.Assignment!;
        var history = next.History;
        if (history.LastOrDefault() != new TimedAssignment(next.Activation, assignment))
        {
            history = history.Add(new TimedAssignment(next.Activation, assignment));
        }
        return next with
        {
            History = history,
            Reported = null,
            AssignmentFloor = assignment.Revision,
            Assignment = assignment,
            Timers = decision.EntryTimers
        };
    }

    private TimedTaskDecision Reserve(TimedTaskSnapshot current, TimedTaskInput input, DateTimeOffset acceptedUtc, string digest)
    {
        TimedTaskDecision Local(string status, TimedTaskSnapshot? update = null) =>
            new(status, null, digest, update ?? current, input);
        if (input.Producer != _plan.Bindings.Links[_plan.Authorization].Binding || input.Attempt is not { } attempt
            || input.Grant is not { } grant || grant.Actions.IsDefault || !grant.Actions.Contains(attempt.Action)
            || grant.Actor != attempt.Actor || string.IsNullOrWhiteSpace(attempt.Actor) || string.IsNullOrWhiteSpace(attempt.Id)
            || attempt.Actor == current.Subject || attempt.Actor == current.Requester || !_plan.Policy.Enabled.Contains(attempt.Action)
            || attempt.Action == "reject" && (string.IsNullOrWhiteSpace(attempt.Input)
                || attempt.Input.Length > _plan.Policy.Timing!.RejectReasonMax))
        {
            return Local("denied");
        }
        var attemptDigest = Hash(attempt);
        var receipt = current.Decisions.FirstOrDefault(x => x.Attempt.Id == attempt.Id)
            ?? (current.Reservation?.Attempt.Id == attempt.Id ? current.Reservation : null);
        if (receipt != null)
        {
            if (!grant.ReadReceipt || receipt.Target != grant.Target)
            {
                return Local("denied");
            }
            return Local(receipt.Replay(attempt, attemptDigest) == "conflict" ? "conflict" : "duplicate");
        }
        if (current.Assignment is not { } assignment || assignment.Target != grant.Target
            || assignment.Kind == "User" && assignment.Target != attempt.Actor
            || current.Timers.Any(t => _plan.Timers[t.Name].Target != null && acceptedUtc >= t.DueUtc))
        {
            return Local("denied");
        }
        if (current.Reservation != null || current.VisitId != input.VisitId || current.Activation != input.Activation
            || current.RunId != attempt.Run || current.Activation != attempt.Activation || current.Visit != attempt.Visit
            || assignment.Revision != attempt.Assignment || current.OwnerRevision != attempt.Owner)
        {
            return Local("conflict");
        }
        return Local("reserved", current with
        {
            Reservation = new DecisionReceipt(attempt, attemptDigest, "reserved", assignment.Target),
            ReservationVisitId = current.VisitId
        });
    }

    private ImmutableArray<TimedTaskClock> Arm(TimedTaskSnapshot current, AssignmentEvidence assignment) =>
        _plan.Timers.Values.Select(t =>
        {
            var anchor = t.Anchor == "assignedAt" ? assignment.Effective.ToUniversalTime() : current.RoundStartedAt;
            return new TimedTaskClock(t.Name, anchor, t.Due(anchor));
        }).OrderBy(t => t.DueUtc).ThenBy(t => t.Name, StringComparer.Ordinal).ToImmutableArray();

    private TimedTaskRequest Request(TimedTaskSnapshot current, string slot) =>
        new(Hash(new
        {
            current.PlanDigest,
            current.RunId,
            current.VisitId,
            current.Activation,
            slot
        }),
            slot, current.VisitId, current.Activation, current.AssignmentFloor, _plan.Bindings.Links[slot].Binding);

    private static TimedTaskSnapshot Settle(TimedTaskSnapshot current, DecisionReceipt receipt) => current with
    {
        Reservation = null,
        ReservationVisitId = null,
        Decisions = current.Decisions.Add(receipt)
    };

    private static TimedOwnerReceipt OwnerResult(TimedTaskInput input) =>
        new(input.Revision, input.Producer!, input.Name, input.Operation, input.RoundStartedAt);

    private static TransferReceipt Transfer(TimedTaskInput input) =>
        new(input.Operation!, input.Sequence, input.Name, Hash(new
        {
            input.Name,
            input.Assignment,
            input.Revision
        }));

    private static bool Contradicts(TimedTaskSnapshot current, AssignmentEvidence assignment)
    {
        var known = current.Reported?.Revision == assignment.Revision ? current.Reported
            : current.History.LastOrDefault(x => x.Activation == current.Activation && x.Assignment.Revision == assignment.Revision)?.Assignment;
        return known != null && assignment != known;
    }

    private static bool ValidTarget(AssignmentEvidence? assignment, string kind) =>
        assignment is { Revision: > 0 } && assignment.Kind == kind && assignment.Effective != default
        && !string.IsNullOrWhiteSpace(assignment.Reference) && !string.IsNullOrWhiteSpace(assignment.Target)
        && !string.IsNullOrWhiteSpace(assignment.Reason);

    private static string Hash<T>(T value) => WorkflowDataCodec.Hash(JsonSerializer.SerializeToUtf8Bytes(value));
}

using System.Collections.Immutable;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.Timers;
using RequestProcessing.Core.Workflow.UnitTests.Capabilities;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.HumanTasks;

/// <summary>Exercises the checked review release, authority fences and native checkpoint contract with synthetic inputs.</summary>
public sealed class TimedTaskFlowTests
{
    private static readonly DateTimeOffset StartUtc = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);
    private static readonly CapabilityRef AssignmentOwner = Producer("assignment");
    private static readonly CapabilityRef Owner = Producer("owner");

    /// <summary>Checks selected digests across syntax, unrelated releases, incomplete roles and altered timer rules.</summary>
    [Fact]
    public void ReleasePinsAreSelectiveAndDenyPolicyDrift()
    {
        var first = Plan();
        var second = Plan(4);
        Assert.Equal(first.Graph.MachineDigest, second.Graph.MachineDigest);
        Assert.NotEqual(first.Digest, second.Digest);
        Assert.Equal(first.Digest, Plan(format: "yaml").Digest);
        Assert.Equal(first.Digest, Plan(change: s => s.Replace("PT48H", "PT50H")).Digest);
        Assert.Equal(StartUtc.AddHours(48), second.Timers["deadline"].Due(StartUtc));
        Plan(change: s => s.Replace("PT24H", "PT25H"), invalid: true);
        Plan(change: s => s.Replace("roundStartedAt", "assignedAt"), invalid: true);
        Plan(change: s => s.Replace("example.transfer-overdue@2", "example.other@2"), invalid: true);
        Plan(change: s => s.Replace("transferSuperseded", "unhandled"), invalid: true);
        Plan(change: s => s.Replace("transferDeferred", "transferLate"), invalid: true);
        Plan(change: s => s.Replace("review.escalate@2", "review.escalate@3"), invalid: true);
        Plan(change: s => s.Replace("300", "299"), invalid: true);
        Plan(change: s => s.Replace("\"version\": 4", "\"version\": 3"), invalid: true);
    }

    /// <summary>Replays the declared steps, including the original transfer identity, late outcomes and correction.</summary>
    /// <param name="id">Versioned path identifier.</param>
    [Theory]
    [InlineData("P05")]
    [InlineData("P06")]
    [InlineData("P07")]
    [InlineData("P11")]
    [InlineData("P12")]
    [InlineData("P13")]
    [InlineData("P14")]
    [InlineData("P15")]
    [InlineData("P16")]
    [InlineData("P17")]
    [InlineData("P19")]
    [InlineData("P20")]
    [InlineData("P21")]
    public void PublishedReviewPathsRetainOnlyConfirmedAuthority(string id)
    {
        using var paths = JsonDocument.Parse(Fixture("cases", "paths.json"));
        var path = paths.RootElement.EnumerateArray().Single(x => x.GetProperty("id").GetString() == id);
        var version = id switch
        {
            "P05" or "P06" or "P07" or "P20" => 2,
            "P19" => 4,
            _ => 3
        };
        var plan = Plan(version);
        Assert.Equal(FormattableString.Invariant($"{plan.Graph.ReleaseId}@{version}"), path.GetProperty("release").GetString());
        var steps = path.GetProperty("steps");
        var trial = new Trial(plan);
        var delayedRoute = id == "P20" ? trial.Answer() : null;
        TimedTaskInput? pendingDecision = null;
        TimedTaskRequest? transfer = null;
        foreach (var step in steps.EnumerateArray())
        {
            var name = step.TryGetProperty("signal", out var signal) ? signal.GetString()
                : step.TryGetProperty("timer", out var timer) ? timer.GetString() : null;
            var saved = name == null ? null : trial.Now.Pending;
            var before = trial.Now;
            if (name == "reminder" && before.Timers.Length != 0)
            {
                trial.Time = Assert.Single(before.Timers).DueUtc;
            }
            if (name == "ownerReturned" && version == 2)
            {
                // A return cannot be requested. The owner contradicts a real approval reservation.
                trial.Apply(trial.Reservation("return"), "denied");
                Assert.Null(trial.Now.Reservation);
                pendingDecision = trial.Reserve("approve") with
                {
                    Name = name
                };
            }
            if (name == "deadline" && id == "P13")
            {
                pendingDecision = trial.Reserve("approve");
                trial.Apply(pendingDecision with
                {
                    Name = "uncertain"
                }, "uncertain");
            }
            if (name != null)
            {
                var input = name switch
                {
                    "primaryAssigned" => delayedRoute ?? trial.Answer(),
                    "fallbackAssigned" => trial.Answer(pool: true),
                    "reminder" => trial.Input(name),
                    "deadline" when version == 2 => trial.Input(name),
                    "deadline" => trial.Deadline(),
                    "transferApplied" => Transfer(transfer!, 2),
                    "transferSuperseded" or "transferDeferred" => Transfer(transfer!, 1, name),
                    "assignmentChanged" => trial.Input(name) with { Producer = AssignmentOwner, Revision = trial.Now.AssignmentFloor + 1 },
                    "ownerApproved" when trial.Now.Activation == 0 => trial.OwnerInput(name) with { Producer = trial.Producer("decide") },
                    "ownerApproved" => pendingDecision ?? trial.Reserve("approve"),
                    "ownerRejected" => trial.Reserve("reject"),
                    "ownerReturned" => pendingDecision ?? trial.Reserve("return"),
                    "ownerCancelled" => trial.OwnerInput(name),
                    "ownerResubmitted" => trial.OwnerInput(name) with { RoundStartedAt = StartUtc.AddHours(1) },
                    _ => throw new InvalidOperationException()
                };
                trial.Apply(input, step.GetProperty("disposition").GetString()!);
            }
            else
            {
                Assert.True(step.GetProperty("start").GetBoolean());
                Assert.Equal("applied", step.GetProperty("disposition").GetString());
            }
            Assert.Equal(step.GetProperty("state").GetString(), trial.Now.State);
            Assert.Equal(step.GetProperty("openTask").GetString(), trial.Now.Activation == 0 ? null : $"T{trial.Now.Activation}");
            Assert.Equal(step.GetProperty("assignment").GetString(), trial.Now.Assignment?.Kind switch
            {
                "User" => "primary",
                "CandidatePool" => "fallback",
                _ => null
            });
            var issued = trial.Now.Pending != null && trial.Now.Pending != saved ? new[] { trial.Now.Pending.Slot } : [];
            if (name == "reminder")
            {
                Assert.Equal(before.VisitId, trial.Now.VisitId);
                Assert.Empty(issued);
                Assert.Empty(trial.Now.Timers);
                // The neutral flow retires this one-shot clock. SQL settlement owns durable intent creation.
                issued = before.Timers.Select(clock => plan.Timers[clock.Name].Request).ToArray();
            }
            Assert.Equal(step.GetProperty("issue").EnumerateArray().Select(x => x.GetString()), issued);
            if (name == "deadline" && version != 2)
            {
                Assert.NotEqual(transfer?.Operation, trial.Now.Pending?.Operation);
                transfer = trial.Now.Pending;
            }
            if (name == "transferDeferred")
            {
                Assert.Equal(transfer, trial.Now.Pending);
            }
            if (name == "primaryAssigned" && !trial.Now.Closed)
            {
                var due = version == 2 ? StartUtc.AddDays(4) : StartUtc.AddHours((version == 4 ? 48 : 24) + trial.Now.Round - 1);
                Assert.Equal(due, Assert.Single(trial.Now.Timers).DueUtc);
            }
        }
        Assert.Equal(id == "P15" ? 2 : 1, trial.Now.Round);
        if (id == "P07")
        {
            Assert.True(trial.Now.Blocked);
            Assert.False(trial.Now.Closed);
            Assert.Equal(pendingDecision!.Operation, trial.Now.Reservation!.Attempt.Id);
            return;
        }
        Assert.True(trial.Now.Closed);
        Assert.Null(trial.Now.Reservation);
        Assert.Empty(trial.Now.Timers);
    }

    /// <summary>Preserves an earlier reservation and a single operation through a deferred transfer and later refusal.</summary>
    [Fact]
    public void EarlyAttemptSurvivesExpiryAndProgress()
    {
        var trial = new Trial(Plan());
        trial.Apply(trial.Answer());
        var due = trial.Now.Timers.Single().DueUtc;
        trial.Apply(trial.Input("deadline"), "early");
        trial.Time = due;
        trial.Apply(trial.Reservation("approve"), "denied");
        trial.Time = due.AddTicks(-1);
        var original = trial.Reserve("approve");
        trial.Apply(original with
        {
            Name = "uncertain"
        }, "uncertain");
        trial.Apply(trial.Deadline());
        var request = trial.Now.Pending!;
        trial.Apply(Transfer(request, 1, "transferDeferred"));
        trial.Apply(Transfer(request, 2, "transferDeferred"));
        Assert.Equal(request, trial.Now.Pending);
        trial.Apply(Transfer(request, 3), "reconcile");
        Assert.Null(trial.Now.Assignment);
        trial.Apply(original with
        {
            Name = "refused"
        }, "refused");
        trial.Apply(Transfer(request, 4));
        Assert.Equal("fallback", trial.Now.State);
        Assert.Equal("refused", Assert.Single(trial.Now.Decisions).Status);
        Assert.Equal(2, trial.Now.History.Length);
    }

    /// <summary>Verifies final-before-progress, producer checks, semantic duplicates and contradictory sequence evidence.</summary>
    [Fact]
    public void FinalBeforeProgressAndConflictingReceipts()
    {
        var trial = new Trial(Plan());
        trial.Apply(trial.Answer());
        trial.Apply(trial.Deadline());
        var request = trial.Now.Pending!;
        var final = Transfer(request, 2);
        trial.Apply(final with
        {
            Producer = Owner
        }, "denied");
        trial.Apply(final with
        {
            Assignment = null
        }, "reconcile");
        trial.Apply(final);
        trial.Apply(Transfer(request, 1, "transferDeferred"), "stale");
        trial.Apply(final with
        {
            Id = "repeat"
        }, "duplicate");
        trial.Apply(trial.Input("assignmentChanged") with
        {
            Producer = AssignmentOwner,
            Revision = final.Assignment!.Revision,
            Assignment = final.Assignment
        }, "duplicate");
        trial.Apply(final with
        {
            Assignment = final.Assignment with
            {
                Target = "another-pool"
            }
        }, "reconcile");
        Assert.True(trial.Now.Blocked);
        Assert.Equal("pool", trial.Now.Assignment!.Target);
        Assert.Equal(2, trial.Now.History.Length);
    }

    /// <summary>Deduplicates replacement revisions and prevents old resolver or transfer replies from displacing a replacement.</summary>
    [Fact]
    public void SupersededRequestsAreInertAcrossAssignments()
    {
        var trial = new Trial(Plan());
        var first = trial.Answer();
        var changed = trial.Input("assignmentChanged") with
        {
            Producer = AssignmentOwner,
            Revision = 4
        };
        trial.Apply(changed);
        var query = trial.Now.Pending;
        trial.Apply(first, "stale");
        trial.Apply(changed with
        {
            Id = "again"
        }, "duplicate");
        Assert.Equal(query, trial.Now.Pending);
        trial.Apply(trial.Answer());
        trial.Apply(trial.Deadline());
        var transfer = trial.Now.Pending!;
        trial.Apply(Transfer(transfer, 1, "transferDeferred"));
        var replacement = trial.Input("assignmentChanged") with
        {
            Producer = AssignmentOwner,
            Revision = 5,
            Assignment = Transfer(transfer, 2).Assignment
        };
        trial.Apply(replacement);
        trial.Apply(Transfer(transfer, 2), "stale");
        trial.Apply(trial.Answer(pool: true) with
        {
            Assignment = replacement.Assignment
        });
        Assert.Equal(replacement.Assignment, trial.Now.Assignment);
        Assert.Equal(2, trial.Now.History.Length);
        Assert.Equal(1, trial.Now.Activation);
    }

    /// <summary>Preserves the original uncertain decision while successive higher assignments retire outstanding requests.</summary>
    [Fact]
    public void OlderDecisionAndSuccessiveAssignmentsDoNotCompete()
    {
        var trial = new Trial(Plan());
        trial.Apply(trial.Answer());
        var reserve = trial.Reservation("approve");
        trial.Apply(reserve, "reserved");
        trial.Apply(reserve with
        {
            Id = Id()
        }, "duplicate");
        var outcome = trial.OwnerInput("ownerApproved") with
        {
            Producer = trial.Producer("decide"),
            Operation = reserve.Attempt!.Id
        };
        trial.Apply(outcome with
        {
            Name = "uncertain"
        }, "uncertain");
        trial.Apply(trial.Deadline());
        var transfer = trial.Now.Pending!;
        trial.Apply(Transfer(transfer, 1, "transferDeferred"));
        trial.Apply(trial.Input("assignmentChanged") with
        {
            Producer = AssignmentOwner,
            Revision = 2
        });
        var previous = trial.Answer();
        trial.Apply(trial.Input("assignmentChanged") with
        {
            Producer = AssignmentOwner,
            Revision = 3
        });
        trial.Apply(previous, "stale");
        trial.Apply(trial.Answer(pool: true));
        trial.Apply(Transfer(transfer, 2), "stale");
        trial.Apply(trial.Reservation("approve", "second"), "conflict");
        trial.Apply(outcome with
        {
            Revision = 4
        }, "stale");
        Assert.Equal("uncertain", trial.Now.Reservation!.Status);
        trial.Apply(outcome);
        Assert.Equal("approved", trial.Now.State);
        Assert.Equal(reserve.Attempt.Id, Assert.Single(trial.Now.Decisions).Attempt.Id);
        Assert.Equal(2, trial.Now.History.Length);
    }

    /// <summary>Requires reported and delayed assignments at one revision to agree in either arrival order.</summary>
    /// <param name="transferFirst">Whether the committed transfer precedes the assignment notification.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContradictoryAssignmentAtSameRevisionIsHeld(bool transferFirst)
    {
        var trial = new Trial(Plan());
        trial.Apply(trial.Answer());
        trial.Apply(trial.Deadline());
        var applied = Transfer(trial.Now.Pending!, 2);
        var changed = trial.Input("assignmentChanged") with
        {
            Producer = AssignmentOwner,
            Revision = 2,
            Assignment = applied.Assignment! with
            {
                Target = "conflicting"
            }
        };
        trial.Apply(transferFirst ? applied : changed);
        trial.Apply(transferFirst ? changed : applied, "reconcile");
        Assert.True(trial.Now.Blocked);
        Assert.Equal(transferFirst ? "fallback" : "routing", trial.Now.State);
    }

    /// <summary>Fills an incomplete revision report without granting authority or replacing the current resolver.</summary>
    /// <param name="transferFirst">Whether the superseded operation provides the first complete target.</param>
    /// <param name="conflict">Whether the live resolver contradicts the first authenticated target.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RevisionOnlyReplacementRetainsFirstCompleteEvidence(bool transferFirst, bool conflict)
    {
        var trial = new Trial(Plan());
        trial.Apply(trial.Answer());
        trial.Apply(trial.Deadline());
        var transfer = trial.Now.Pending!;
        trial.Apply(Transfer(transfer, 3, "transferDeferred"));
        trial.Apply(trial.Input("assignmentChanged") with
        {
            Producer = AssignmentOwner,
            Revision = 2
        });
        var source = trial.Now;
        var delayed = Transfer(transfer, 4);
        var target = delayed.Assignment!;
        var notice = trial.Input("assignmentChanged") with
        {
            Producer = AssignmentOwner,
            Revision = 2,
            Assignment = target
        };

        trial.Apply(transferFirst ? delayed : notice, transferFirst ? "stale" : "duplicate");
        Assert.Equal(target, trial.Now.Reported);
        trial.Apply(transferFirst ? notice : delayed, transferFirst ? "duplicate" : "stale");
        Assert.Equal(target, trial.Now.Reported);
        Assert.Equal(source.VisitId, trial.Now.VisitId);
        Assert.Equal(source.Pending, trial.Now.Pending);
        Assert.Null(trial.Now.Assignment);
        Assert.Single(trial.Now.History);

        var reply = trial.Answer(pool: true) with
        {
            Assignment = conflict ? target with
            {
                Target = "other"
            } : target
        };
        trial.Apply(reply, conflict ? "reconcile" : "applied");
        Assert.Equal(conflict, trial.Now.Blocked);
        if (conflict)
        {
            Assert.Equal(source.Pending, trial.Now.Pending);
            Assert.Null(trial.Now.Assignment);
            Assert.Equal(target, trial.Now.Reported);
        }
        else
        {
            Assert.Null(trial.Now.Pending);
            Assert.Null(trial.Now.Reported);
            Assert.Equal(target, trial.Now.Assignment);
            Assert.Equal(2, trial.Now.History.Length);
        }
    }

    /// <summary>Rejects malformed, outdated or unrelated evidence before a complete replacement is reported.</summary>
    [Fact]
    public void InvalidDelayedEvidenceCannotFillTheFloor()
    {
        var trial = new Trial(Plan());
        trial.Apply(trial.Answer());
        trial.Apply(trial.Deadline());
        var transfer = trial.Now.Pending!;
        trial.Apply(Transfer(transfer, 3, "transferDeferred"));
        trial.Apply(trial.Input("assignmentChanged") with
        {
            Producer = AssignmentOwner,
            Revision = 2
        });
        var pending = trial.Now.Pending;
        var delayed = Transfer(transfer, 4);
        var target = delayed.Assignment!;
        var notice = trial.Input("assignmentChanged") with
        {
            Producer = AssignmentOwner,
            Revision = 2
        };
        trial.Apply(delayed with
        {
            Producer = Owner
        }, "denied");
        trial.Apply(delayed with
        {
            Operation = Id()
        }, "stale");
        trial.Apply(delayed with
        {
            VisitId = trial.Now.VisitId
        }, "stale");
        trial.Apply(delayed with
        {
            Activation = 2
        }, "stale");
        trial.Apply(delayed with
        {
            Sequence = 2
        }, "stale");
        trial.Apply(delayed with
        {
            Assignment = target with
            {
                Kind = "User"
            }
        }, "stale");
        trial.Apply(delayed with
        {
            Assignment = target with
            {
                Effective = trial.Time.AddHours(1)
            }
        }, "stale");
        trial.Apply(notice with
        {
            Assignment = target with
            {
                Reference = ""
            }
        }, "reconcile");
        trial.Apply(notice with
        {
            Assignment = target with
            {
                Effective = default
            }
        }, "reconcile");
        trial.Apply(notice with
        {
            Assignment = target,
            Producer = Owner
        }, "denied");
        trial.Apply(notice with
        {
            Assignment = target,
            Activation = 2
        }, "stale");
        Assert.Null(trial.Now.Reported);
        Assert.Null(trial.Now.Assignment);
        Assert.Equal(pending, trial.Now.Pending);
        Assert.False(trial.Now.Blocked);
        trial.Apply(delayed, "stale");
        trial.Apply(notice with
        {
            Assignment = target with
            {
                Target = "other"
            }
        }, "reconcile");
        Assert.True(trial.Now.Blocked);
        Assert.Equal(target, trial.Now.Reported);
        Assert.Null(trial.Now.Assignment);
    }

    /// <summary>Checks live assignment authority, exclusive attempts, actor exclusions and original decision evidence.</summary>
    [Fact]
    public void ReservationRequiresExactCurrentAccessAndOwnerEvidence()
    {
        var trial = new Trial(Plan());
        trial.Apply(trial.Answer(pool: true));
        foreach (var actor in new[] { "subject", "requester" })
        {
            trial.Apply(trial.Reservation("approve", actor), "denied");
        }
        var attempt = trial.Reservation("approve");
        trial.Apply(attempt with
        {
            Grant = null
        }, "denied");
        trial.Apply(attempt with
        {
            Grant = attempt.Grant! with
            {
                Actions = []
            }
        }, "denied");
        trial.Apply(attempt with
        {
            Attempt = attempt.Attempt! with
            {
                Owner = 50
            }
        }, "conflict");
        trial.Apply(attempt with
        {
            Attempt = attempt.Attempt! with
            {
                Assignment = 50
            }
        }, "conflict");
        var accepted = trial.Reserve("approve");
        trial.Apply(trial.Reservation("reject", "another"), "conflict");
        trial.Apply(accepted with
        {
            Producer = Owner
        }, "denied");
        trial.Apply(accepted);
        trial.Apply(accepted with
        {
            Id = "notification"
        }, "duplicate");
        trial.Apply(trial.OwnerInput("ownerCancelled"), "closed");
        trial.Apply(accepted with
        {
            Name = "ownerRejected"
        }, "reconcile");
        Assert.True(trial.Now.Closed);
        Assert.Equal("approved", trial.Now.State);
        Assert.Equal("reviewer", Assert.Single(trial.Now.Decisions).Attempt.Actor);
    }

    /// <summary>Rejects lower or unverified resubmission evidence and preserves the terminal cancellation.</summary>
    [Fact]
    public void ResubmissionNeedsNewRoundAuthority()
    {
        var trial = new Trial(Plan());
        trial.Apply(trial.Answer());
        var old = trial.Input("deadline");
        trial.Apply(trial.Reserve("return"));
        var resume = trial.OwnerInput("ownerResubmitted") with
        {
            RoundStartedAt = StartUtc.AddHours(1)
        };
        trial.Apply(resume with
        {
            Producer = AssignmentOwner
        }, "denied");
        trial.Apply(resume with
        {
            Revision = trial.Now.OwnerRevision - 1
        }, "stale");
        trial.Apply(resume with
        {
            RoundStartedAt = StartUtc
        }, "stale");
        trial.Apply(resume);
        trial.Apply(trial.Answer());
        trial.Apply(old, "stale");
        trial.Apply(trial.OwnerInput("ownerCancelled"));
        trial.Apply(resume, "closed");
        Assert.Equal("cancelled", trial.Now.State);
        Assert.Equal(2, trial.Now.History.Length);
    }

    /// <summary>Captures one reminder on the same visit and proves direct fallback creates no timer.</summary>
    [Fact]
    public void ReminderOnlyHasNoEscalationOrNativeWake()
    {
        var plan = Plan(2);
        Assert.Equal(plan.Digest, Plan(2, "yaml").Digest);
        Assert.DoesNotContain("deadline", plan.States["primary"].Transitions.Keys);
        var trial = new Trial(plan);
        trial.Apply(trial.Answer());
        var source = trial.Now.VisitId;
        trial.Apply(trial.Input("deadline"), "disabled");
        trial.Apply(trial.Reservation("return"), "denied");
        trial.Time = Assert.Single(trial.Now.Timers).DueUtc;
        Assert.Equal(StartUtc.AddDays(4), trial.Time);
        trial.Apply(trial.Input("reminder"));
        trial.Apply(trial.Input("reminder"), "consumed");
        trial.Apply(trial.Input("deadline"), "disabled");
        Assert.Empty(trial.Now.Timers);
        Assert.Equal(source, trial.Now.VisitId);
        trial.Apply(trial.Reserve("approve"));
        var fallback = new Trial(plan);
        fallback.Apply(fallback.Answer(pool: true));
        fallback.Apply(fallback.Input("reminder"), "disabled");
        Assert.Empty(fallback.Now.Timers);
        fallback.Apply(fallback.Reserve("reject"));
    }

    /// <summary>Retires one due wait while blocked without issuing work or retiring a sibling clock.</summary>
    [Fact]
    public void BlockedTimerRetirementRequiresAnAuthenticDueOccurrence()
    {
        var plan = Plan(paired: true);
        var trial = new Trial(plan);
        trial.Apply(trial.Answer());
        var primary = trial.Now;
        trial.Apply(trial.Input("assignmentChanged") with
        {
            Producer = AssignmentOwner,
            Revision = primary.AssignmentFloor,
            Assignment = primary.Assignment! with
            {
                Target = "conflict"
            }
        }, "reconcile");
        Assert.True(trial.Now.Blocked);
        var wake = trial.Input("deadline");
        trial.Apply(wake, "early");
        trial.Time = primary.Timers[0].DueUtc;
        trial.Apply(wake with
        {
            Producer = Owner
        }, "denied");
        trial.Apply(wake with
        {
            VisitId = Id()
        }, "stale");
        trial.Apply(wake with
        {
            Activation = 2
        }, "stale");
        trial.Apply(wake with
        {
            Operation = Id()
        }, "denied");
        Assert.Equal(2, trial.Now.Timers.Length);
        trial.Apply(wake, "reconcile");
        Assert.Equal("reminder", Assert.Single(trial.Now.Timers).Name);
        Assert.Null(trial.Now.Pending);
        Assert.True(trial.Now.Blocked);
        trial.Apply(trial.Input("reminder"), "reconcile");
        Assert.Empty(trial.Now.Timers);
        Assert.Equal(primary.VisitId, trial.Now.VisitId);
        Assert.Equal(primary.Assignment, trial.Now.Assignment);
        Assert.Null(trial.Now.Pending);
        Assert.True(trial.Now.Blocked);
    }

    /// <summary>Protects an active second transfer from the delayed result of an earlier deferred operation.</summary>
    [Fact]
    public void DeferredTransferCannotDisplaceItsReplacement()
    {
        var trial = new Trial(Plan());
        trial.Apply(trial.Answer());
        var originalWake = trial.Deadline();
        trial.Apply(originalWake);
        var first = trial.Now.Pending!;
        trial.Apply(Transfer(first, 1, "transferDeferred"));
        trial.Apply(trial.Input("assignmentChanged") with
        {
            Producer = AssignmentOwner,
            Revision = 3
        });
        trial.Apply(trial.Answer());
        trial.Apply(originalWake, "stale");
        trial.Apply(trial.Deadline());
        var second = trial.Now.Pending!;
        Assert.NotEqual(first.Operation, second.Operation);
        trial.Apply(Transfer(first, 2), "stale");
        Assert.Equal(second, trial.Now.Pending);
        Assert.Null(trial.Now.Assignment);
        Assert.False(trial.Now.Blocked);
        trial.Apply(Transfer(second, 1));
        Assert.Equal(4, trial.Now.Assignment!.Revision);
        Assert.Equal(1, trial.Now.Activation);
    }

    /// <summary>Captures a scripted late mark only for a committed transfer to a pool.</summary>
    [Fact]
    public void DirectFallbackAndDeferralCannotMarkAnAssignmentLate()
    {
        var marks = new List<AssignmentEvidence>();
        void Observe(Trial trial, TimedTaskInput input, string status = "applied")
        {
            var source = trial.Now.VisitId;
            trial.Apply(input, status);
            if (trial.Now.VisitId != source && input.Name == "transferApplied" && trial.Now.Assignment is { Kind: "CandidatePool" } pool)
            {
                marks.Add(pool);
            }
        }
        var direct = new Trial(Plan());
        Observe(direct, direct.Answer(pool: true));
        Assert.Equal("CandidatePool", direct.Now.Assignment!.Kind);
        Assert.Empty(marks);

        var timed = new Trial(Plan());
        Observe(timed, timed.Answer());
        Observe(timed, timed.Deadline());
        var transfer = timed.Now.Pending!;
        Observe(timed, Transfer(transfer, 1, "transferDeferred"));
        Assert.Empty(marks);
        var reply = Transfer(transfer, 2);
        Observe(timed, reply);
        Observe(timed, reply with
        {
            Id = Id()
        }, "duplicate");
        Assert.Equal(reply.Assignment, Assert.Single(marks));
    }

    /// <summary>Consumes the outstanding reservation on cancellation and never applies a delayed competing owner outcome.</summary>
    [Fact]
    public void CancellationBeforeAReservedApprovalKeepsTheTaskClosed()
    {
        var trial = new Trial(Plan());
        trial.Apply(trial.Answer());
        var reply = trial.Reserve("approve");
        trial.Apply(trial.OwnerInput("ownerCancelled"));
        var closed = trial.Now;
        Assert.Null(closed.Reservation);
        Assert.Equal("cancelled", Assert.Single(closed.Decisions).Status);
        Assert.Empty(closed.Timers);
        trial.Apply(reply with
        {
            Revision = closed.OwnerRevision + 1
        }, "closed");
        trial.Apply(reply, "reconcile");
        Assert.True(trial.Now.Closed);
        Assert.Equal("cancelled", trial.Now.State);
        Assert.Equal(closed.VisitId, trial.Now.VisitId);
        Assert.Equal("ownerCancelled", Assert.Single(trial.Now.Outcomes).Name);
    }

    /// <summary>Holds impossible clocks before a native assignment or timer registration can commit.</summary>
    /// <param name="fault">Corrupt source evidence or unrepresentable local clock condition.</param>
    [Theory]
    [InlineData("overflow")]
    [InlineData("future")]
    [InlineData("missing")]
    [InlineData("anchor")]
    [InlineData("gap")]
    [InlineData("repeated")]
    public void ImpossibleClocksCannotAdvanceTheProvider(string fault)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var calendar = new WorkflowCalendar("example.portal@1", zone, Enum.GetValues<DayOfWeek>(), []);
        var plan = Plan(2, calendar: calendar);
        var trial = new Trial(plan);
        var effective = fault switch
        {
            "overflow" => DateTimeOffset.MaxValue,
            "future" => trial.Time.AddHours(1),
            "missing" => default,
            "gap" => new DateTimeOffset(2026, 3, 28, 1, 30, 0, TimeSpan.Zero),
            "repeated" => new DateTimeOffset(2026, 10, 24, 0, 30, 0, TimeSpan.Zero),
            _ => StartUtc
        };
        var input = trial.Answer() with
        {
            Assignment = Target(1, false) with
            {
                Effective = effective
            },
            RoundStartedAt = fault == "anchor" ? StartUtc.AddDays(-1) : null
        };
        var result = new TimedTaskFlow(plan).Evaluate(trial.Now, input, fault == "overflow" ? DateTimeOffset.MaxValue : trial.Time);
        Assert.Equal("reconcile", result.Status);
        Assert.Null(result.Signal);
        Assert.True(result.Snapshot.Blocked);
        Assert.Null(result.Snapshot.Assignment);
        Assert.Empty(result.Snapshot.Timers);
        Assert.Equal(trial.Now.VisitId, result.Snapshot.VisitId);
        Assert.Equal(trial.Now.Pending, result.Snapshot.Pending);
    }

    private static TimedTaskInput Transfer(TimedTaskRequest request, long sequence, string name = "transferApplied") =>
        new(Id(), name, request.VisitId, request.Activation)
        {
            Operation = request.Operation,
            Sequence = sequence,
            Producer = request.Producer,
            Assignment = name == "transferApplied" ? Target(request.Revision + 1, true) : null
        };

    private static AssignmentEvidence Target(long revision, bool pool) => new($"A{revision}", revision,
        pool ? "CandidatePool" : "User", pool ? "pool" : "reviewer", StartUtc, "fixture");

    private static string Fixture(string directory, string file) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", directory, file));

    private static string Id() => Guid.NewGuid().ToString("N");

    private static CapabilityRef Producer(string name, int version = 1) => new(name, version, new string('c', 64));

    private static TaskSimulationPlan Plan(int version = 3, string format = "json", Func<string, string>? change = null,
        bool invalid = false, WorkflowCalendar? calendar = null, bool paired = false)
    {
        var (bindings, policy, registry) = Installation(version, calendar: calendar, paired: paired);
        var source = Fixture("examples", "review." + format);
        if (paired)
        {
            var document = System.Text.Json.Nodes.JsonNode.Parse(source)!;
            var release = document["releases"]!.AsArray().Single(x => x!["id"]!.GetValue<string>() == bindings.Selection.Target.Id
                && x!["version"]!.GetValue<int>() == version)!;
            release["bind"]!["remind"] = "example.remind-manager@2";
            release["timers"]!["reminder"] = System.Text.Json.Nodes.JsonNode.Parse("""{"anchor":"assignedAt","elapsed":"PT24H"}""");
            source = document.ToJsonString();
        }
        var errors = TaskSimulationPlan.Prepare(change?.Invoke(source) ?? source, format, bindings, policy, registry, out var plan);
        if (invalid)
        {
            Assert.NotEmpty(errors);
            Assert.Null(plan);
        }
        else
        {
            Assert.Empty(errors);
            Assert.NotNull(plan);
        }
        return plan!;
    }

    /// <summary>Installs trusted synthetic metadata independently of the definition being checked.</summary>
    /// <param name="version">Approved release revision for the selected profile.</param>
    /// <param name="device">Selects the device service bindings for validation only.</param>
    /// <param name="calendar">Optional independently installed reminder calendar.</param>
    /// <param name="paired">Enables the additional elapsed reminder in the paired test installation.</param>
    /// <returns>The exact release selection, approved task policy and service registrations.</returns>
    internal static (BindingPlan Bindings, TaskPolicy Policy, ServiceRegistry Registry) Installation(
        int version, bool device = false, WorkflowCalendar? calendar = null, bool paired = false)
    {
        var reminder = version == 2 && !device;
        var deadline = version is 3 or 4;
        var route = new ReleaseRouteKey(new("test", "portal"),
            device ? "profile.device-registration" : reminder ? "attendance.permission" : "example.timed-review", "review", "standard");
        var pool = Producer(device ? "example.device-admins" : reminder ? "example.attendance-follow-up" : "example.example-admins");
        List<SlotApproval> approvals = [];
        void Slot(string slot, string name, string mode, params string[] outcomes)
        {
            var contract = new ServiceContract("review." + slot, 2, mode, BindingExamples.Contract().Input,
                outcomes.ToDictionary(x => x, _ => BindingExamples.Result()));
            approvals.Add(new(contract, new(slot, Producer(name, 2), slot == "route" ? [new("poolPolicy", pool)] : [])));
        }
        var service = device ? "device" : reminder ? "permission" : "example";
        Slot("route", "example.route-" + service, "entry", "primaryAssigned", "fallbackAssigned");
        Slot("access", "example.authorize-" + service, "authorize", "allowed", "denied", "unavailable");
        Slot("decide", device ? "profile.decide-device" : reminder ? "attendance.decide-permission" : "example-owner.decide-example",
            "interactive", "ownerApproved", "ownerRejected", "ownerReturned");
        if (reminder || paired)
        {
            Slot("remind", "example.remind-manager", "background");
        }
        if (deadline)
        {
            Slot("escalate", "example.transfer-overdue", "background", "transferDeferred", "transferApplied", "transferSuperseded");
        }
        var profile = new BindingProfile("review", 1, route, approvals);
        var selection = new SelectionRule("review", 1, route, new(route.Coordinate, version), profile.Reference);
        var bindings = BindingExamples.Plan(profile, selection, approvals.ToDictionary(x => x.Allowed.Slot, x => x.Contract),
            approvals.Select(x => x.Allowed));
        var services = approvals.Select(x => ServiceBinding.For<object>(x.Allowed.Binding, x.Contract)).ToArray();
        var manifest = BindingExamples.Validate(bindings, services);
        var rules = new[] { "routing", "primary", "transferring", "deferred", "fallback" };
        var inbound = rules.Select(x => new FactRule(x, "assignmentChanged", AssignmentOwner, FactKind.Reassignment))
            .Concat(rules.Append("correction").Select(x => new FactRule(x, "ownerCancelled", Owner, FactKind.Cancellation)))
            .Append(new FactRule("correction", "ownerResubmitted", Owner, FactKind.External));
        ImmutableArray<WorkflowTimer> timers = [];
        if (reminder)
        {
            timers = [new WorkflowTimer("reminder", "assignedAt", "remind", null, 1, calendar ?? new WorkflowCalendar("example.portal@1",
                TimeZoneInfo.FindSystemTimeZoneById("Africa/Nairobi"), [DayOfWeek.Sunday, DayOfWeek.Monday, DayOfWeek.Tuesday,
                    DayOfWeek.Wednesday, DayOfWeek.Thursday], [new DateOnly(2026, 12, 13)]))];
        }
        if (deadline)
        {
            timers = [new WorkflowTimer("deadline", "roundStartedAt", "escalate", "transferring", TimeSpan.FromHours(version == 3 ? 24 : 48))];
        }
        if (paired)
        {
            timers = timers.Add(new("reminder", "assignedAt", "remind", null, TimeSpan.FromHours(24)));
        }
        var policy = new TaskPolicy(manifest.Reference, [new("primaryAssigned", "User"), new("fallbackAssigned", "CandidatePool")],
            [new("approve", "ownerApproved"), new("reject", "ownerRejected"), new("return", "ownerReturned")],
            deadline ? ["approve", "reject", "return"] : ["approve", "reject"], inbound.ToImmutableArray(), pool)
        {
            Timing = new TimedTaskPolicy(timers, reminder ? 500 : 300, deadline)
        };
        return (bindings, policy, new ServiceRegistry(route.Scope, services));
    }

    private sealed class Trial
    {
        private readonly TaskSimulationPlan _plan;
        private readonly TimedTaskFlow _flow;

        /// <summary>Opens a synthetic run with a confirmed first state and an immutable original clock.</summary>
        /// <param name="plan">Verified review profile.</param>
        internal Trial(TaskSimulationPlan plan)
        {
            _plan = plan;
            _flow = new(plan);
            var reference = Id();
            Now = _flow.Start(Guid.NewGuid(), reference, new(reference, plan.Start, Id() + Id(), plan.Digest),
                "subject", "requester", 5, StartUtc);
        }

        /// <summary>Holds the last committed snapshot of the trial.</summary>
        internal TimedTaskSnapshot Now
        {
            get; private set;
        }

        /// <summary>Supplies deterministic acceptance times for the scripted steps.</summary>
        internal DateTimeOffset Time
        {
            get; set;
        } = StartUtc.AddHours(1);

        /// <summary>Gets the exact service authorized to reply for a slot.</summary>
        /// <param name="slot">Enabled service slot.</param>
        /// <returns>The installed service identity.</returns>
        internal CapabilityRef Producer(string slot) => _plan.Bindings.Links[slot].Binding;

        /// <summary>Creates evidence addressed to the current occurrence.</summary>
        /// <param name="name">Authored or reserved input name.</param>
        /// <returns>A unique input with the current visit and activation.</returns>
        internal TimedTaskInput Input(string name) => new(Id(), name, Now.VisitId, Now.Activation);

        /// <summary>Builds the next authenticated business owner revision.</summary>
        /// <param name="name">Authored owner outcome.</param>
        /// <returns>Trusted external evidence.</returns>
        internal TimedTaskInput OwnerInput(string name) => Input(name) with { Producer = Owner, Revision = Now.OwnerRevision + 1 };

        /// <summary>Uses the recorded due instant to wake the current occurrence.</summary>
        /// <returns>The private deadline input.</returns>
        internal TimedTaskInput Deadline()
        {
            Time = Assert.Single(Now.Timers).DueUtc;
            return Input("deadline");
        }

        /// <summary>Correlates one verified assignment with the outstanding query.</summary>
        /// <param name="pool">Select the fallback pool.</param>
        /// <returns>The synthetic authority result.</returns>
        internal TimedTaskInput Answer(bool pool = false) => Input(pool ? "fallbackAssigned" : "primaryAssigned") with
        {
            Operation = Now.Pending!.Operation,
            Producer = Now.Pending.Producer,
            Assignment = Target(Math.Max(Now.History.LastOrDefault()?.Assignment.Revision + 1 ?? 1, Now.AssignmentFloor), pool)
        };

        /// <summary>Issues a live, revision-bound actor grant for one attempt.</summary>
        /// <param name="action">Proposed decision.</param>
        /// <param name="actor">Synthetic principal.</param>
        /// <returns>An authenticated attempt.</returns>
        internal TimedTaskInput Reservation(string action, string actor = "reviewer") => Input("reserved") with
        {
            Producer = Producer("access"),
            Attempt = new(Id(), actor, action, Now.RunId, Now.Visit, Now.Activation, Now.Assignment!.Revision, Now.OwnerRevision, "reason"),
            Grant = new(actor, Now.Assignment.Target, [action])
        };

        /// <summary>Reserves the action and returns the owner's delayed reply without applying it.</summary>
        /// <param name="action">Selected action.</param>
        /// <returns>Correlated outcome on the original visit.</returns>
        internal TimedTaskInput Reserve(string action)
        {
            var attempt = Reservation(action);
            Apply(attempt, "reserved");
            return OwnerInput(_plan.Policy.Actions.Single(x => x.Name == action).Value) with
            {
                Producer = Producer("decide"),
                Operation = attempt.Attempt!.Id
            };
        }

        /// <summary>Simulates restoration and requires exact provider evidence before accepting an edge.</summary>
        /// <param name="input">One scripted input.</param>
        /// <param name="expected">Expected receipt disposition.</param>
        internal void Apply(TimedTaskInput input, string expected = "applied")
        {
            var before = _flow.Evaluate(Now, input, Time);
            var restored = new TimedTaskFlow(_plan).Evaluate(Restore(Now), Restore(input), Time);
            Assert.Equal(before.Digest, restored.Digest);
            Assert.Equal(expected, restored.Status);
            if (restored.Signal == null)
            {
                Now = restored.Snapshot;
                return;
            }
            Assert.Equal(Now.VisitId, restored.Snapshot.VisitId);
            var deployment = new DeploymentPin(_plan.Manifest.Target, _plan.Digest, _plan.Manifest.Reference, "test", 1,
                new("synthetic", "1", _plan.Digest));
            var request = new SignalRequest(Now.RunId, Now.Reference, deployment, Now.Visit, Now.VisitId, Now.State, restored.Signal,
                input.Operation ?? input.Id, Id(), null, Guid.NewGuid(), restored.Digest);
            var next = _plan.States[Now.State].Transitions[restored.Signal];
            var proof = new SignalCheckpoint(Now.Reference, Now.Visit, Now.VisitId, restored.Signal, Id() + Id(), next,
                _plan.States[next].IsTerminal, _plan.Digest, restored.Digest);
            Assert.Throws<ReleaseFailure>(() => _flow.Confirm(restored, request, proof with { NextState = "incorrect" }));
            Now = _flow.Confirm(restored, request, proof);
            if (Now.Pending != null)
            {
                Assert.Matches("^[0-9a-f]{64}$", Now.Pending.Operation);
            }
        }

        private static T Restore<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value))!;
    }
}

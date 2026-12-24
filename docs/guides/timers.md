# Schedule a reminder or escalation

**Use this when** elapsed time can change who may act. With `RequestProcessing.Core.Workflow` 1.0.0, decide whether the rule counts elapsed hours or working days. Name the event that starts the clock. Save that timestamp with the assignment.

## Choose the clock

This excerpt from [WorkflowTimerTests](../../src/Core/Workflow/test/RequestProcessing.Core.Workflow.UnitTests/Timers/WorkflowTimerTests.cs) uses the test's `DateTimeOffset start` and xUnit. The elapsed rule fires exactly 24 hours after the round starts.

```csharp
var elapsed = new WorkflowTimer("deadline", "roundStartedAt", "escalate", "transferring", TimeSpan.FromHours(24));
Assert.Equal(start.AddDays(1), elapsed.Due(start));
```

A calendar rule can instead preserve local wall time across a 23- or 25-hour day. Define its time zone, working days, exceptions and version. Pin those settings with the run. Exercise a holiday and both daylight saving boundaries before using a calendar in production.

## Deliver the signal

1. Persist the calculated due time in UTC with the request and assignment revision.
2. Arrange for a worker to check due items. A call to `Due` only calculates a timestamp.
3. Reload the current round before sending a reminder or changing assignment. Record the action once. Discard a stale timer when a decision already closed the round.
4. Measure lag from the original due time. During recovery, keep the same anchor.

**An escalation never arrives?** Compare the stored anchor with the worker clock, then check the active assignment and whether the worker is running. Resetting the anchor on every read can postpone expiry forever.

For a concrete alternative, see the application-owned [Attendance worker](https://github.com/AbuDawood/request-processing-sdk.samples/blob/main/samples/attendance-review/src/Review.Api/Timing/ReviewWorker.cs). Its demo intervals are in seconds. Continue with [human tasks](human-tasks.md) and [diagnosing waits](diagnostics.md).

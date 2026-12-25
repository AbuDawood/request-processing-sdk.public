# Give a reviewer the right decision

**Use this when** a request needs a person to approve or reject it. The example uses `RequestProcessing.Core.Workflow` 1.0.0 to evaluate a signal. The application controls identity, assignment, visibility, concurrency and the business effect.

## Separate routing from permission

The [Attendance definition](https://github.com/AbuDawood/request-processing-sdk.samples/blob/main/samples/attendance-review/src/Review.Api/review-1.yaml) describes this part of the state machine.

```yaml
Submitted:
  when: { manager: PendingManagerApproval, admin: PendingAdminApproval }
PendingManagerApproval:
  when: { approve: Approved, reject: Rejected }
PendingAdminApproval:
  when: { approve: Approved, reject: Rejected }
```

1. Admit a verified referral. Record the original subject, office, assignment, release and current revision.
2. Filter visible rows before paging. Recheck the authenticated actor, access to this subject, current assignment and revision on the server when the action arrives.
3. Evaluate the exact signal against the pinned plan. Reserve a single decision before invoking the owner. Keep a pending outcome until the owner confirms it.
4. If another reviewer has acted, reload the task and return the current result. A second actor cannot infer permission from an earlier screen.

## Verify with the board

Start [Attendance](https://github.com/AbuDawood/request-processing-sdk.samples/tree/main/samples/attendance-review). Use one manual `no-manager` item. The administrator sees a pending request. Switch to `viewer` and reopen it. The action and private indicator should be absent. Return to `admin`, reopen it and approve. History should end with a confirmed outcome. A rejection requires a reason.

**If a visible request cannot be acted on**, check the [reviewer rules](https://github.com/AbuDawood/request-processing-sdk.samples/blob/main/samples/attendance-review/src/Review.Api/Requests/Reviewers.cs), ownership, office and whether a deadline transferred authority. Do not grant a broader role to work around a stale request.

For production, derive identity from your authentication system. The demo's role switch and request header are local test controls. For SDK-managed task behavior, compare the [task activation](../../src/Core/Workflow/test/RequestProcessing.Core.Workflow.UnitTests/HumanTasks/TaskActivationTests.cs) and [competing decisions](../../src/Core/Workflow/test/RequestProcessing.Core.Workflow.IntegrationTests/Simulation/HumanTaskRaceTests.cs) tests. Attendance implements its own reviewer loop. See [timers](timers.md) and [recovery](recovery.md).

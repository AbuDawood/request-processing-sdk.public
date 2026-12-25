# How the pieces work together

[Start with a decision](../first-decision.md) · [Register a service](../first-service.md) · [Run Attendance](https://github.com/AbuDawood/request-processing-sdk.samples/tree/main/samples/attendance-review)

The workflow answers “which move is allowed?” The review application answers “who may make that move now?” The business owner answers “what did we actually change?” Keeping these decisions separate makes it possible to recover an interrupted call.

## Follow one check-in

```mermaid
flowchart LR
    U[Reviewer] -->|Browser| R[Review.Api]
    R -->|Evaluate signal| W[Workflow plan]
    R -->|Requests and attempts| I[(inbox.db)]
    A[Attendance.Api] -->|Movement and receipt| D[(attendance.db)]
    A -->|Stage referral| Q[(messages.db)]
    Q -->|Deliver referral| R
    R -->|RemoteCapability over HTTPS| A
```

This is the runnable Attendance topology. Each host owns its application data. Wolverine delivers the referral via a local SQLite transport. Review checks the original with Attendance, then uses Workflow to evaluate transitions. The two hosts use RemoteCapability for direct calls. The example has no SQL Server requirement. For production adapters, see [persistence](../guides/persistence.md) and [messaging](../guides/messaging.md).

## Track two kinds of progress

The sample records a workflow state and the progress of a remote action. A pending review can have an unresolved attempt. The following state diagram shows the second workflow release.

```mermaid
stateDiagram-v2
    [*] --> Submitted
    Submitted --> PendingManagerApproval : manager
    Submitted --> PendingAdminApproval : admin
    PendingManagerApproval --> PendingAdminApproval : escalate
    PendingManagerApproval --> Approved : approve
    PendingManagerApproval --> Rejected : reject
    PendingAdminApproval --> Approved : approve
    PendingAdminApproval --> Rejected : reject
    Approved --> [*]
    Rejected --> [*]
```

The first release has no escalation edge. The application checks the pinned release, selected reviewer and request revision before reserving a decision. A transition into a terminal state is a proposed outcome until the owner confirms it.

## Follow a command across the boundary

```mermaid
sequenceDiagram
    actor User as Reviewer
    participant R as Review
    participant A as Attendance
    User->>R: Approve the current revision
    R->>R: Reserve input, binding, key and attempt
    R->>A: Invoke presence.apply-decision
    A->>A: Save effect and receipt together
    alt Normal reply
        A-->>R: Matching receipt
    else Reply lost after commit
        A--xR: Response interrupted
        R->>R: Mark unconfirmed
        R->>A: Read original receipt
        A-->>R: Matching receipt
    end
    R->>R: Confirm the recorded choice
    R-->>User: Show outcome in History
```

Both paths here assume an effect was committed. If a read is inconclusive, retain the reservation and apply the [recovery policy](../guides/recovery.md). A request ID links the case, a decision key identifies a business intent and an attempt ID identifies one transmission.

## Change the deployment

A gateway may expose a different URL from the host listener. Keep the service and operation identity intact. See the [two address example](../guides/remote-capability.md#configure-both-addresses) for the path rewrite. For an SDK-managed workflow, select the catalogue, worker and dispatch adapters independently. The [operations checklist](../operations.md) covers readiness for either design.

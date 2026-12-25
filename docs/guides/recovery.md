# Recover a decision when the reply is lost

**Use this when** a command times out after the business owner may have acted. With `RequestProcessing.Core.RemoteCapability` 1.0.0, register a command with its receipt reader, approve its binding and decide where each peer will persist evidence.

## Keep the original question

Before sending, the caller reserves the decision, exact input, binding, business key and attempt. The owner checks authority, detects duplicate or contradictory requests and commits the effect and receipt together. The caller can then ask the same owner what happened.

This is the branch inside [AttendanceClient.ContactAsync](https://github.com/AbuDawood/request-processing-sdk.samples/blob/main/samples/attendance-review/src/Review.Api/Requests/AttendanceClient.cs). It runs after checking the stored pin. Only a reserved invocation uses `send = true`.

```csharp
return send
    ? await client.InvokeAsync(binding, reservation.Input, reservation.Call, ct)
    : await client.ReadReceiptAsync(binding, reservation.Input, reservation.Call, ct);
```

| Evidence | Caller action |
| --- | --- |
| Matching receipt | Confirm the recorded decision and close that pending attempt. |
| Uncertain response or unavailable reader | Keep the outcome unconfirmed. Check again within a bounded retry policy. |
| Explicit refusal with no effect | Follow the application's retry or correction policy. Preserve the original key for the same intent. |
| Different input, owner or binding | Stop automatic processing and reconcile the discrepancy. |

**Two effects for one action?** Check for a new business key on a network retry or a receipt written separately from the effect. A fresh attempt ID can identify a transmission. It must not create a fresh business intent. Keep receipts at least as long as requests can be replayed. Escalate unresolved attempts to an authorized operator.

Run the [Attendance lost-response exercise](https://github.com/AbuDawood/request-processing-sdk.samples/tree/main/samples/attendance-review). Expect **Receipt recovered** and one attendance effect. For Workflow's own command model, see [command receipts](../../src/Core/Workflow/command-receipts.md). For an unresolved attempt, see [diagnostics](diagnostics.md).

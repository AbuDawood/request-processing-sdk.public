# Save a referral with the owner change

**Use this when** a service must remember to notify a workflow even if it stops just after saving a business change. The business write and the obligation to send can share a SQL Server transaction. Delivery and receiver admission happen later.

## Choose a route

Use `RequestProcessing.Core.Messaging` for contracts, `RequestProcessing.Core.Messaging.Wolverine` for the adapter and `RequestProcessing.Core.Workflow.Triggers` for the workflow bridge. Use matching 1.0.0 packages. Provision the SQL scopes, transport and receiver first. Configure the route and producer identity from trusted deployment settings. Keep the producer alive for the host lifetime.

## Commit once locally

This [owner transaction excerpt](../../src/Core/Messaging/README.md#owner-transaction) assumes an established producer, the active SQL transaction `tx` on its connection, a reader for original records and identifiers allocated by the owner. `SaveReferralAsync` is application code.

```csharp
await SaveReferralAsync(tx, referral, ct);
var triggers = new WorkflowTriggers<string>(producer.Bind(tx), "editor.referrals", startReader);
await triggers.StageReferralAsync(messageId, cause, correlation,
    referral.Id, referral.Key, referral.Value, ct);
await tx.CommitAsync(ct);
```

Roll back if staging fails. On success the original and the pending message survive together. Schedule `await producer.RelayAsync(ct)` on the host. Confirm that the receiver can load the original by its stable key. Repeated deliveries must resolve to the same business request.

**Committed but nothing arrived?** Check for a running relay, then inspect the oldest obligation, routing and receiver admission. A relay pass alone cannot prove the receiver acted. For an uncertain commit, check the original row and obligation before retrying. Alert on growing age, repeated failures and dead letters.

[Delivery and recovery](../../src/Core/Messaging/README.md#delivery-and-recovery) describes the transport choices. [Attendance](https://github.com/AbuDawood/request-processing-sdk.samples/tree/main/samples/attendance-review) uses its own local SQLite and HTTP integration. To decide which stores your host needs, see [persistence](persistence.md).

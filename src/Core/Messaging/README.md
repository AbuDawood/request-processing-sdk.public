# Transactional delivery with SQL Server and RabbitMQ

An application can commit a local SQL Server change and a workflow Start obligation together. Use `RequestProcessing.Core.Messaging` for the provider-free message contract and `RequestProcessing.Core.Messaging.Wolverine` for the SQL adapter. The application that uses workflow triggers references `RequestProcessing.Core.Workflow.Triggers` to join the two independent libraries. The standalone compiler in `RequestProcessing.Core.Workflow` has no messaging dependency. The packages target .NET 10. The adapter uses WolverineFx.SqlServer and WolverineFx.RabbitMQ 6.65.1.

## Owner transaction

Choose a fixed application unit and one private SQL scope at deployment. Construct the route from trusted settings. Start one producer for the lifetime of the host. Open the owner's connection from this producer. The application owns the SQL transaction, its business write and the decision to commit. This example assumes an installed Start contract and an application function that writes on the supplied transaction.

```csharp
var route = new SqlMessageRoute("editor01", "editor.referrals");
await using var producer = await SqlMessageHost.StartProducerAsync(route, senderConnection, ct);

await using var connection = await producer.OpenConnectionAsync(ct);
await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
await SaveReferralAsync(tx, referral, ct);
var triggers = new WorkflowTriggers<string>(producer.Bind(tx), "editor.referrals", startReader);
await triggers.StageReferralAsync(messageId, cause, correlation,
    referral.Id, referral.Key, referral.Value, ct);
await tx.CommitAsync(ct);
```

For an explicit command, call `StageStartAsync(messageId, cause, request, ct)` with a `WorkflowStart<T>` including the original key and correlation. A failed staging operation requires rollback. On an uncertain commit inspect the owner's original row and obligation before deciding anything else. The SDK never commits this unit. Ambient, nested, foreign, closed and mismatched transactions are unsupported.

## Delivery and recovery

- Arrange a bounded host schedule for `await producer.RelayAsync(ct)`. One pass drains eligible committed work. The producer has no inline flush or background relay. A producer can restart and recover old obligations. Only this dedicated relay claims them, so its stale age is zero. Space passes and alert on noncompletion, storage errors, dead letters or rising age. Investigate uncertain delivery by original identity. A send count alone cannot confirm admission.
- Start the receiver separately with `SqlMessageHost.StartConsumerAsync(route, consumerConnection, receive, ct)`. Keep both hosts alive while serving. Dispose them on shutdown. A role holds an exclusive SQL session lock per storage schema. A lost session cannot fence an action already in progress. Preserve business idempotency across restarts and overlapping attempts.
- In `receive`, authenticate the configured source and derive the scope, tenant and permission from the live endpoint. Set the approved logical message ID in N format as the cause in that scope. Construct `WorkflowTriggerReceiver<T>` with that authority, configured scopes, durable admission, pinned Start reader, fixed referral purpose and a trusted original-frame resolver. Await `ReceiveAsync` before completing the callback. An acknowledgement may be lost. Redelivery requires current permission and the same original intent.
- Index original frame evidence by authenticated assignment and logical ID. Retain it independently of the delivered message. One option is to capture the frame at the application's enlisted outbox boundary and persist the immutable evidence in the owner transaction. Supply the receiver with a bounded local lookup of that evidence. Reject missing evidence. Returning the incoming frame from this lookup removes the protection against changed content. The private proof reconstructs the exact approved bytes from its independent installation and synthetic run.
- A logical ID binds the original message. The business key and scoped subject and purpose govern admission across different transport envelope IDs. A referral maps its identifier to the subject and uses the installed purpose. The producer's correlation is checked, and its message becomes the cause of the durable Start. Only the verified receipt proves admission. No native execution, Workflow-owned command, terminal result, RabbitMQ path or retry policy is enabled by this integration.

## SQL queue deployment

Use a unique lowercase alphanumeric scope of 2 to 31 characters beginning with a letter. For `editor01`, provision `editor01_send`, `editor01_receive` and `editor01_queues` as separate schemas in the owner's private database. The queue name is `editor01_triggers`. Allocate the business schema separately. Reserve all derived names, including the scheduled queue, worker, control, inbox, outbox and dead-letter resources. Do not reuse these deployments for unrelated queues or applications.

Run `SqlMessageHost.SetupAsync` offline under the schema owner with table, type and procedure creation rights. Verify the installed objects before granting any runtime rights. Use separate sender and consumer users. Each needs DML, EXECUTE and REFERENCES in its own storage schema only. The proof grants SELECT and INSERT on the ready and scheduled tables to the sender and SELECT, INSERT and DELETE there to the receiver. Only the sender reads and appends to the synthetic editor ledger. Neither runtime can install objects. Use separate credentials for the Workflow catalog and approve the actual authentication, encryption, grant, retention, monitoring and backup policy before deployment.

## RabbitMQ with SQL envelope storage

Use this mode when the host commits a local SQL Server change and needs RabbitMQ delivery. The same SQL producer, bound transaction and explicit relay are used in both modes. Install an independent destination for each command, result and subscriber. Supply the sender or listener credential from the host at startup. The callback receives `true` for a producer. A process should only have its own role.

```csharp
using RequestProcessing.Core.Messaging.Wolverine;
using Wolverine;
using Wolverine.RabbitMQ;

var broker = new RabbitMessageRoute(
    "broker.example.org", 5671, true, "billing_tasks", "tasks_incoming",
    producer => secrets.ReadBrokerLogin(producer),
    sender => sender.UseDurableOutbox(),
    listener => listener.UseDurableInbox());
var route = new SqlMessageRoute("billing.sender", broker);
```

The last two actions show a host-configured Wolverine endpoint. Omit both for the SDK defaults. The adapter verifies the selected queue, direction, durable mode and confirmation settings before admitting traffic. It rejects inline sending, temporary queues, purge and additional routing rules. Use TLS with a trusted certificate and matching server name. Plain AMQP is limited to loopback. Never build routes from message content.

1. Provision the virtual host, one durable, nonexclusive application queue on the default exchange and a separate dead-letter destination with a bounded recovery policy. The default exchange routes by queue name. Isolate each route in its own virtual host because permission to publish to that exchange can reach other queues in the same virtual host. Give the producer publish access, the listener read access and neither configuration rights. Keep setup credentials separate. Verify durability, policies and actual queue bindings during installation. Disable implicit reply queues and provisioning. Retain rejected messages under an operator-owned replay procedure.
2. Read `route.Scope`, `route.ProducerSchema` and `route.ConsumerSchema` during deployment. Create the two SQL schemas and the same storage grants as for the SQL queues. Use `SqlMessageHost.SetupAsync` for the stores. RabbitMQ owns the physical queue. No SQL queue schema is used. A 31-character scope beginning with `rmq` and followed by 28 lowercase hexadecimal characters is reserved for the broker adapter. Check legacy installation names before adopting this build.
3. Pin the approved scope and sender unit in the deployment. The scope includes host, port, TLS setting, virtual host, queue and unit. Login rotation preserves it. A change of destination requires a distinct installation. Drain or recover original obligations using their historical binding before retiring any store. Keep one relay per SQL sender schema and one listener host per inbox schema.
4. Commit the owner change and call the enlisted outbox on the same transaction as shown above. The relay uses mandatory queue delivery and tracks publisher confirmations. A missing destination or an uncertain settlement requires checking the original outbox. Resolve the binding and retry the original obligation. Never issue a compensating business action from a relay error alone.

There are three distinct records of success. Publisher confirmation covers broker acceptance. The listener can acknowledge after saving to its durable SQL inbox. The owner must still commit and verify its own effect and receipt. Losing any acknowledgement can cause recovery to see the same delivery again. Protect business identity across both repeated envelopes and new transport IDs. Keep owner evidence for at least the maximum retry, redrive and restore horizon. Measure ready and unacknowledged deliveries, oldest pending SQL envelope, handled history, broker dead letters, Wolverine dead letters, subscriber quarantine and final business receipts independently.

## Verify an installation

Use a fresh scope with separate sender and listener credentials. Run one message through the outbox and stop the listener before the handler commits. Restart it and verify that the owner records one result. Redeliver the same message and check the result again. Confirm that a different scope cannot consume the original message or read its receipt.

Keep keys, connection strings and deployment logs outside the application directory. Reconcile unsettled messages before retiring a store.

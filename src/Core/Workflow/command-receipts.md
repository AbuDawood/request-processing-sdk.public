# Command effects and original receipts

The optional Workflow.Triggers package binds a typed command and the owner's result to a historical service installation. Workflow.SqlServer.Wolverine connects that protocol to the catalog and the real SQL sender. Hosts retain responsibility for identity, authority, transport deployment and evidence retention.

## Durable command host

1. Install `LocalEntryProfile.ForCommand` with the original manifest, one terminal outcome, an event, an independent receipt reader and distinct dispatch and result units. Publish and activate the verified graph using the durable provider. Keep the original executable assemblies and native persistence installation available for every outstanding selection.
2. After a confirmed request visit, the deployment role installs its immutable intent through `RegisterAsync`. The command cause derives from the original operation, Start occurrence, binding and sender units. The owner key and input digest stay fixed across new leases and transport IDs.
3. Acquire the entry claim and a current reply grant. Call `SqlWorkflowCommand.AuthorizeAsync<TInput,TResult>` with the bound catalog, original worker, claim, grant, running producer and trusted expected route. The host maps each installed unit to its physical route independently of the incoming envelope. Use the same database, server and restricted principal for the workflow sender and catalog. Only the sender issues the connection. The authorization, outgoing envelope and final lease check commit together.
4. Operate the relay independently. On uncertain commit, reconcile the original authorization and outbox before proceeding. Use `SqlWorkflowCommand.RestoreAsync<TInput,TResult>` with the original worker and a fresh grant to recover the committed command. Never manufacture another authorization to repair a slow delivery.
5. On the owner side, authenticate the sender and validate the frame with `ReadCommand`. Serialize by the stable owner key and compare the original digest. Commit one effect, immutable receipt and `StageResultAsync` obligation on the owner's own enlisted transaction. Acknowledge after commit. Return the retained frame on duplicate delivery. Refuse changed input.
6. Submit an event or a separately authorized receipt through `ReceiveResultAsync` with the historical reply authorization and original signal store. Charge an active lookup to the pinned probe budget. Retain authenticated conflict evidence in the host's restricted audit log. SQL rejects a divergent result and preserves the winner. The original provider reconciles the committed ordinal and native successor after a restart, including when the old placement is draining.

## RabbitMQ command and subscriber checks

Use one route for each destination. Keep the command, reply and subscriber stores isolated. Configure the expected exchange, virtual host, durable queue and producer and consumer roles before enabling the route. A broker confirmation records delivery to the broker. Only the owner's receipt establishes the business outcome.

### Reproduce the isolated broker trial

1. Submit a command with a unique test key. Stop the receiver after the owner commits but before the workflow learns the outcome.
2. Restart the receiver and request the receipt for the original identity. Compare the recorded digest and result with the original command.
3. Redeliver the original envelope. Verify that the owner still has one effect and the workflow has one terminal outcome.
4. Reuse the key with a different payload and confirm refusal. Check that a subscriber from another scope cannot settle the original work.

## Owner-only protocol checks

Resolve the original route, role and message identity on each attempt. Keep the terminal result and the delivery obligation in the same transaction. A late receipt cannot reverse a newer outcome. If the receipt cannot be established, preserve the evidence and leave the result unresolved.

## Private workflow qualification

Use disposable databases and distinct transport resources for each run. Interrupt a relay and restart it with its original bindings. Check pending receipts and outboxes before cleanup. Keep credentials and message payloads out of logs and diagnostic exports.

# RemoteCapability

Use `RequestProcessing.Core.RemoteCapability` in a .NET 10 host that references the ASP.NET Core shared framework. It has no Workflow execution dependency. Add `RequestProcessing.Core.RemoteCapability.Workflow` only to integrate with the Workflow Start, referral and admission contracts. A query-only host needs no transport installer.

## Compose a business host

An editorial host exposes an article review service in its publishing miniapp. Register contracts with ordinary scoped services. Supply the application types used in this example. The search handler implements `IRemoteHandler<Search, Page>`. The write handler implements `IRemoteHandler<Decision, Receipt>`, with a separate `IRemoteReceiptReader<Receipt>` for recovery. The owner adapter implements `IRemoteSender<Referral>`.

```csharp
using RequestProcessing.Core.RemoteCapability;

var catalogue = builder.Services.AddRemoteCapability("example", "editorial", host =>
    host.AddApplication("publishing", module => module.AddService("articles", app =>
    {
        app.Publishes<Referral, Sender>("articles.referred", 1, RestOperation.Referral);
        app.Query<Search, Page, Find>("articles.search", 1, RestOperation.Search);
        app.Command<Decision, Receipt, Decide, ReadReceipt>(
            "articles.apply-decision", 1, RestOperation.Execute);
    })));
```

Each service needs a stable `serviceId` unique in its miniapp. Here `articles` owns three operations. Another service can expose the same names and versions. Choose the service explicitly for every call, sender and receipt. Only discovery uses an application grant with a null service.

1. Predeclare the environment, server, both canonical HTTPS base addresses, service grants and `catalogue.Digest` on both hosts. Give each side of each relationship an exclusive, durable local directory and a separate persistent Data Protection key ring. Protect the keys at rest and restrict access to the host. The local store requires one storage authority with atomic replacement. Coordinate revocation at both peers.
2. Construct a `RemoteTrust` per side. If a gateway rewrites the advertised address, set the optional `inbound` argument on that host to the actual private HTTPS origin and path prefix. Both sides keep the same advertised addresses. Mount `MapRemoteEnrollment(trust)` on both private hosts and `MapRemoteCapabilityEndpoints(trust)` on the business host. The Workflow operator calls `Invite` and transfers the short-lived invitation privately. The business host calls `PairAsync`. Keep both listeners running for callback verification. Never log an invitation, credential or payload. Use the original change ID to resume `RotateAsync`.
3. Use `RemoteClient.DiscoverAsync` for the permitted application. A trusted publisher records an exact `RemotePin` and checks it through `RemoteBindings.Approve<TIn,TOut>`. Retain the approved pin, manifest, operation digest, readers and revision in the host's release store. Pass retained pins to `RemoteBindings` on restart. A new contract needs a new version. Keep the original serving endpoint available until its users drain.
4. Resolve `catalogue.Publisher<Referral>(services, business, "publishing", "articles", "articles.referred", 1)` in the owner scope. Stage the typed input and `RemotePublication` on the owner's open transaction. The adapter must verify the transaction, retain the original and enlist the outbox. Abort on staging failure. Only the application commits. The bridge provides `WorkflowPublisher<T>` and `WorkflowIntake<T>` for a provisioned Workflow route.
5. Invoke the approved binding with `RemoteClient.InvokeAsync`. Authorize the human, subject and revision inside the application. Commit the scoped key, input digest, effect and receipt together. On an uncertain result call `ReadReceiptAsync` with the original binding, call and input. Keep missing or conflicting evidence unresolved. The application owns its downstream effects and recovery.

The protocol bounds a complete JSON envelope to 128 KiB and each literal schema to 16,384 characters. Reserve space for encoded bodies and metadata. Preserve mutation bodies including DELETE. Receipt GET sends one `X-Remote-Receipt` header of at most 4,096 base64 characters and has no body. Suppress the header in logs. The client never replays a command. A verified native pre-dispatch rejection allows one new delivery of a safe read. A failed login, second rejection or forbidden request stops the call.

Earlier pre-release hosts must register services, reissue grants, enroll and approve new pins together. There is no implicit service or automatic conversion of stored bindings.

## Run the synthetic consumer

From a source checkout build the solution, then run the console project in `test/RequestProcessing.Core.RemoteCapability.IntegrationTests` with one fresh absolute, private local directory. It creates loopback listeners, synthetic identities, two application processes in sequence, owner records and protected key material. Use separate directories per run. The transport verification requires independently provisioned private SQL and RabbitMQ fixtures.

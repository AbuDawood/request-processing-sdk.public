# Choose what survives a restart

**Use this when** moving beyond the [console example](../first-decision.md). Decide who writes each fact before choosing databases. There is no fixed database count for the SDK. The packages below are optional additions to `RequestProcessing.Core.Workflow` 1.0.0.

| Requirement | Owner and storage choice |
| --- | --- |
| Evaluate one signal | Supply state and a compiled plan in memory. No database is needed. |
| Continue an application-owned review | The application saves state, assignment, pinned release, revision and recovery data. The business owner saves effects and receipts. |
| Keep a durable SQL release catalogue | [Workflow.SqlServer](../../src/Core/Workflow/src/RequestProcessing.Core.Workflow.SqlServer/README.md) owns a provisioned SQL Server scope. Apply its schema before activation. |
| Run the Workflow Core engine | [Workflow.WorkflowCoreAdapter](../../src/Core/Workflow/src/RequestProcessing.Core.Workflow.WorkflowCoreAdapter/) needs its own engine persistence and workers. Check engine storage separately from the catalogue. |
| Stage outgoing work with a catalogue change | [Workflow.SqlServer.Wolverine](../../src/Core/Workflow/src/RequestProcessing.Core.Workflow.SqlServer.Wolverine/) coordinates SQL writes with dispatch. Provision transport and delivery separately. |
| Deliver other business messages | Use [Messaging.Wolverine](messaging.md) with scoped SQL storage and the chosen transport. |

## Check an immutable release

This fragment from [DurableReleaseCatalogTests](../../src/Core/Workflow/test/RequestProcessing.Core.Workflow.UnitTests/Releases/DurableReleaseCatalogTests.cs) uses its in-memory test store, `Scope` and the publication YAML. It demonstrates the catalogue contract. Use the SQL provider for a persistent deployment.

```csharp
var catalog = new DurableReleaseCatalog(store, new(), TimeProvider.System);
var first = await catalog.PublishAsync(Scope, source, "yaml", "editor", "first");
var original = first.Artifact;
```

An equivalent publication under the same identity retains the original source, publisher and digest. Record the selected identity and digest when admitting a request. On restart, verify them before continuing. Publish changed behavior as a new version and retain releases still in use.

**A restart loses work?** Check which store was configured for the missing fact and which scope the worker opened. Test restore with an in-flight request and an unacknowledged command. Use separate runtime and migration permissions, scoped keys and a tested backup policy.

[Attendance](https://github.com/AbuDawood/request-processing-sdk.samples/tree/main/samples/attendance-review) uses two application databases and a separate Wolverine message file in SQLite. It does not exercise the SQL Server providers. See [receipt recovery](recovery.md).

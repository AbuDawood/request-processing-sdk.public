# RequestProcessing.Core.Workflow.WorkflowCoreAdapter

This .NET 10 adapter connects RequestProcessing.Core.Workflow to the Workflow Core execution engine. It brings in Workflow Core and its SQL Server persistence provider.

Select the adapter when a host needs Workflow Core workers and durable execution. Retain the executable and provider configuration used by every active run. Configure each worker for its own deployment and test recovery before accepting new work.

Use RequestProcessing.Core.Workflow.SqlServer for the SDK catalog. Keep the catalog and engine storage identities explicit when provisioning a host.

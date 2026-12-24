# RequestProcessing.Core.Workflow.SqlServer

This .NET 10 provider stores Workflow definitions and release history in SQL Server. It depends on RequestProcessing.Core.Workflow and the SQL Server provider for Entity Framework Core.

Use it when a host needs to persist and recover workflow state across process restarts. Choose a dedicated catalog and give each deployment its own storage scope. Apply the reviewed schema before starting workers. Keep migration permissions separate from the application identity.

Install RequestProcessing.Core.Workflow.WorkflowCoreAdapter separately to use the Workflow Core execution engine. For coordinated outgoing messages, see RequestProcessing.Core.Workflow.SqlServer.Wolverine.

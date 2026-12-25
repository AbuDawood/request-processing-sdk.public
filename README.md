# Request Processing SDK

Model a review process in JSON or YAML, decide what an event means, and call the service that owns the result. The libraries target .NET 10. Start with a single package and add persistence, delivery or peer communication when your application needs it.

| I want to… | Start here | What I should see |
| --- | --- | --- |
| Make a decision in a console | [Run the first workflow](docs/first-decision.md) | A draft enters review, a repeated signal is refused, then the article is published |
| Expose an operation from a service | [Register a service](docs/first-service.md) | A catalogue fingerprint for a versioned query |
| See a complete application | [Run Attendance](https://github.com/AbuDawood/request-processing-sdk.samples/tree/main/samples/attendance-review) | Two services, a reviewer, one recorded decision and a recoverable receipt |

## Which package do I need?

Use [version 1.0.0](https://github.com/AbuDawood/request-processing-sdk.public/tree/v1.0.0) throughout these examples. In an existing .NET 10 project, install the library for the first task you want to perform. For the console example, run

```sh
dotnet add package RequestProcessing.Core.Workflow --version "[1.0.0]"
```

Each row below links to the package on NuGet.org. Read the rows as choices. The two-host Attendance application uses only Workflow and RemoteCapability from this SDK.

| Task | Package | What you supply |
| --- | --- | --- |
| Compile a definition and evaluate signals | [Workflow](https://www.nuget.org/packages/RequestProcessing.Core.Workflow/1.0.0) | A definition, state and verified signal |
| Expose or invoke versioned HTTP services | [RemoteCapability](https://www.nuget.org/packages/RequestProcessing.Core.RemoteCapability/1.0.0) | ASP.NET Core host, handlers and peer trust |
| Connect a peer referral to Workflow intake | [RemoteCapability.Workflow](https://www.nuget.org/packages/RequestProcessing.Core.RemoteCapability.Workflow/1.0.0) | A provisioned Workflow route and enrollment |
| Define durable message obligations | [Messaging](https://www.nuget.org/packages/RequestProcessing.Core.Messaging/1.0.0) | Producer identity and application contracts |
| Deliver through the Wolverine adapter | [Messaging.Wolverine](https://www.nuget.org/packages/RequestProcessing.Core.Messaging.Wolverine/1.0.0) | SQL Server, routing and transport configuration |
| Start workflows or handle referrals from messages | [Workflow.Triggers](https://www.nuget.org/packages/RequestProcessing.Core.Workflow.Triggers/1.0.0) | A typed trigger, binding and original reader |
| Persist the workflow catalogue | [Workflow.SqlServer](https://www.nuget.org/packages/RequestProcessing.Core.Workflow.SqlServer/1.0.0) | A provisioned SQL Server scope |
| Run durable Workflow Core workers | [Workflow.WorkflowCoreAdapter](https://www.nuget.org/packages/RequestProcessing.Core.Workflow.WorkflowCoreAdapter/1.0.0) | Engine configuration, workers and SQL Server persistence |
| Coordinate catalogue writes with outgoing messages | [Workflow.SqlServer.Wolverine](https://www.nuget.org/packages/RequestProcessing.Core.Workflow.SqlServer.Wolverine/1.0.0) | A SQL transaction and configured dispatch infrastructure |

## How do I integrate it?

| Question | Guide |
| --- | --- |
| How do I define a flow and handle unexpected signals? | [Workflow](docs/guides/workflow.md) |
| Who can act on a request? | [Human tasks](docs/guides/human-tasks.md) |
| How do I call another service through a gateway? | [RemoteCapability](docs/guides/remote-capability.md) |
| How do I send a referral with a business write? | [Messaging](docs/guides/messaging.md) |
| How do I remind a reviewer or escalate? | [Timers](docs/guides/timers.md) |
| Which stores and providers do I need? | [Persistence](docs/guides/persistence.md) |
| What if the owner committed but the response was lost? | [Recovery](docs/guides/recovery.md) |
| Where do I look when a request stalls? | [Diagnostics](docs/guides/diagnostics.md) |

## Architecture and reference

- [Component boundaries and the life of a request](docs/architecture/overview.md)
- [Troubleshooting and production checklist](docs/operations.md)
- [Workflow schema](docs/contracts/workflow/v1/workflow-v1.schema.json) · [JSON and YAML examples](docs/contracts/workflow/v1/examples/) · [Contract cases](docs/contracts/workflow/v1/cases/)
- [Peer registration](src/Core/RemoteCapability/README.md) · [SQL messaging](src/Core/Messaging/README.md) · [Command receipts](src/Core/Workflow/command-receipts.md)

## Build and test

Use .NET SDK 11.0.101 and the .NET 10 runtime with the ASP.NET Core shared framework. From the root of the checkout, run

```shell
dotnet restore src/RequestProcessing.slnx
dotnet build src/RequestProcessing.slnx -c Release --no-restore
dotnet test src/RequestProcessing.slnx -c Release --no-build --no-restore
```

The ordinary development build restores upstream packages. Review the terms of those dependencies for your use. Provider integration tests that require external resources are opt-in.

## License

The SDK is available under the [MIT license](LICENSE). Third-party libraries keep their own terms. Workflow includes three .NET 10 libraries built from the MIT-licensed json-everything sources. Their license is included in the package. See the [release instructions](RELEASE.md) for build and verification steps.

# Request Processing SDK

Use .NET to compile workflow definitions, exchange typed messages and call versioned services over HTTP. Each integration owns its persistence and delivery policy.

| Task | Start here |
| --- | --- |
| Define a review flow | [JSON](docs/contracts/workflow/v1/examples/publication.json) or [YAML](docs/contracts/workflow/v1/examples/publication.yaml) |
| Validate a definition | [Workflow schema](docs/contracts/workflow/v1/workflow-v1.schema.json) |
| Register operations on a service | [RemoteCapability](src/Core/RemoteCapability/README.md) |
| Persist messages with a business transaction | [Messaging](src/Core/Messaging/README.md) |
| Recover a command after an interrupted response | [Receipts](src/Core/Workflow/command-receipts.md) |

## Build and test

Use .NET SDK 11.0.101 and the .NET 10 runtime with the ASP.NET Core shared framework. From the root of the checkout, run

```shell
dotnet restore src/RequestProcessing.slnx
dotnet build src/RequestProcessing.slnx -c Release --no-restore
dotnet test src/RequestProcessing.slnx -c Release --no-build --no-restore
```

The ordinary development build restores upstream packages. Review the terms of those dependencies for your use. Provider integration tests that require external resources are opt-in.

## Try a definition

Reference the Workflow library and run the following code from the checkout root.

```csharp
using System;
using System.IO;
using RequestProcessing.Core.Workflow.Definitions;

var source = File.ReadAllText("docs/contracts/workflow/v1/examples/publication.yaml");
var result = new WorkflowCompiler().Compile(source, "yaml");
Console.WriteLine(result.Plan is null ? "Definition rejected" : "Definition ready");
```

The example starts in `draft`. A `submit` event advances it to `review`. The reviewer can request changes with `revise` or finish with `accept`. Compiling a definition does not execute the workflow.

## License

The SDK is available under the [MIT license](LICENSE). Third-party libraries keep their own terms. Workflow includes three .NET 10 libraries built from the MIT-licensed json-everything sources. Their license is included in the package. See the [release instructions](RELEASE.md) for build and verification steps.

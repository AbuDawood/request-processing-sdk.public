# RequestProcessing.Core.Workflow

Use this .NET 10 library to compile JSON and YAML definitions, validate their transitions and run a workflow with a host-selected execution provider.

```csharp
using RequestProcessing.Core.Workflow.Definitions;

var compiler = new WorkflowCompiler();
var result = compiler.Compile(File.ReadAllText("publication.yaml"), "yaml");
if (result.Plan is null)
    foreach (var issue in result.Diagnostics)
        Console.WriteLine($"{issue.Path} {issue.Code}");
```

A compiled plan is ready for the host to bind to its approved services. Execution, persistence and worker configuration remain host decisions. The SQL Server provider and Workflow Core adapter ship separately.

## Runtime compatibility

This release bundles independently compiled Json.More 3.1.1, JsonPointer.Net 7.1.1 and JsonSchema.Net 9.7.3. Their MIT notice is in `licenses/json-everything/LICENSE`. The compiler surface exposes only Workflow. NuGet restores Humanizer.Core and YamlDotNet normally.

If a host also references one of these schema assemblies, the build reports `RPS1001`. Remove the competing dependency or host Workflow separately. Keep the transitive build checks enabled. Do not copy schema DLLs into the application manually.

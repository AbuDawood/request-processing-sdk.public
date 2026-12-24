# Your first workflow decision

A writer submits a draft for review. What should happen if the writer submits the same signal while the article is already in review? Run both cases in a console with the published SDK. You need a .NET SDK that targets .NET 10, a .NET 10 runtime and access to NuGet.org. You can start in an empty directory.

## Create a consumer

```sh
dotnet new console -n FirstDecision --framework net10.0
cd FirstDecision
dotnet add package RequestProcessing.Core.Workflow --version "[1.0.0]"
```

Replace `Program.cs` with this complete program. The string contains the [publication definition](contracts/workflow/v1/examples/publication.yaml) so the program has no dependency on a checkout.

```csharp
using System;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Decisions;

const string yaml = """
language: workflow/1
machine:
  id: publication
  version: 1
  start: draft
  states:
    draft:
      when: { submit: review }
    review:
      when: { revise: draft, accept: published }
    published: { end: true }

releases:
  - id: editorial.article
    version: 1
    use: publication@1
""";

var result = new WorkflowCompiler().Compile(yaml, "yaml");
if (result.Plan is not { } plan)
{
    foreach (var issue in result.Diagnostics)
        Console.WriteLine($"{issue.Path} {issue.Code}");
    return;
}

var current = plan.Start;
foreach (var signal in new[] { "submit", "submit", "accept" })
{
    var decision = WorkflowMachine.Decide(plan, current, signal);
    Console.WriteLine($"{current} + {signal} -> {decision.State} ({decision.Disposition})");
    if (decision.Disposition == DecisionDisposition.Applied)
        current = decision.State!;
}
```

Run `dotnet run` in `FirstDecision`. Expect these three lines.

```text
draft + submit -> review (Applied)
review + submit -> review (Unhandled)
review + accept -> published (Applied)
```

## Read the result

The compiler validates the definition and selects a plan. `Decide` evaluates one signal against the state you supply. The second `submit` has no outgoing edge from `review`. The caller keeps its state. The final `accept` reaches a terminal state.

**Try a change.** Insert `"revise"` just before `"accept"`. The first of those signals sends the article back to `draft`. Now `accept` is unhandled. Add another `"submit"` before accepting and compare the output.

**If compilation fails**, start with the first diagnostic path and code. Check indentation, state names, the version and the `use` reference. A malformed definition fails before you have a plan. A well-formed but unexpected signal instead gives you a decision.

This program stores a variable in memory. Restarting it starts a fresh example. In an application, the host authenticates the actor, loads the recorded state and release, and commits accepted changes with concurrency checks. A repeated signal in this example is a useful test of the transition table. Deduplicating a retried business command requires a [stable key and receipt](guides/recovery.md).

**Next** · [Register a service](first-service.md) · [Add a human decision](guides/human-tasks.md) · [See both hosts in Attendance](https://github.com/AbuDawood/request-processing-sdk.samples/tree/main/samples/attendance-review)

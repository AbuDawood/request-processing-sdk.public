# Define a workflow and handle a signal

**Use this when** the same action should have different outcomes depending on the recorded state. Start with `RequestProcessing.Core.Workflow` 1.0.0 and the [working console](../first-decision.md).

## Write down the allowed moves

The [publication example](../contracts/workflow/v1/examples/publication.yaml) gives a draft one way forward. A reviewer has two choices. This is the `states` excerpt.

```yaml
states:
  draft:
    when: { submit: review }
  review:
    when: { revise: draft, accept: published }
  published: { end: true }
```

Compile the complete document with `new WorkflowCompiler().Compile(yaml, "yaml")`. For the [equivalent JSON](../contracts/workflow/v1/examples/publication.json), supply `"json"`. Report each diagnostic path and code if the plan is missing. Store the release identity and digest with a new request so later decisions can use the original plan.

## Decide what to save

In the console example, replace the loop with this fragment after the successful compile.

```csharp
var next = WorkflowMachine.Decide(plan, "review", "revise");
Console.WriteLine($"{next.Disposition} {next.State} {next.IsTerminal}");
```

Expect `Applied draft False`. Save an accepted transition only if the recorded revision is still the one you evaluated.

| Result | Caller action |
| --- | --- |
| `Applied` | Commit the selected change. A self-loop may retain the same state name. |
| `Unhandled` | Check the exact signal and current state. No signal is queued for later. |
| `Closed` | The run is terminal. Return its recorded outcome. |
| `UnknownState` or `InvalidInput` | Check the stored state and selected release before proceeding. |

**Common mistake.** Reading the latest YAML for every event can change an active request's meaning. [Attendance's WorkflowRules](https://github.com/AbuDawood/request-processing-sdk.samples/blob/main/samples/attendance-review/src/Review.Api/Requests/WorkflowRules.cs) compiles both releases, selects the stored version and checks its digest. Retain the exact versions needed for recovery in production.

This standalone evaluator leaves persistence to the caller. In a hosted workflow let the configured provider advance its own run. Continue with [reviewer permissions](human-tasks.md) or [storage choices](persistence.md).

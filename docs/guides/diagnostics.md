# Find out why a request is waiting

**Use this when** a request stays open after a reviewer acted. Start with its correlation ID, request ID and owner key. Check the caller's decision reservation, the delivery attempt and the owner's receipt in order.

## Read the right clock

For an SDK-managed run, use the inspection contracts from `RequestProcessing.Core.Workflow` 1.0.0. Configure the observation source, clock, placement and current grants. This [inspection test excerpt](../../src/Core/Workflow/test/RequestProcessing.Core.Workflow.UnitTests/Inspection/InspectionTests.cs) uses its authorized reader and `RunFilter` at a fixed observation time.

```csharp
var page = await host.Reader.ListRunsAsync(filter);
Assert.False(page.Coverage.Partial);
result.AddRange(page.Items);
```

The test expects full coverage. In an application, surface partial coverage alongside the results. Check `StatusSinceUtc` to measure time in the current status and `WaitSinceUtc` for time blocked on the current dependency. These can differ even for the same request.

| Observation | Inspect next |
| --- | --- |
| No visible request | Current access, scope, filter, observation coverage and admission evidence |
| Waiting for a person | Assignment, revision and deadline, then the due worker |
| Waiting for delivery | Oldest staged message, relay health and original reader |
| Owner committed, caller pending | Compare binding, key and receipt before another invocation |

**An empty page can mislead.** Repeat with the intended placement and time window and check coverage. Preserve access restrictions during diagnosis. In production log correlation, duration and outcome with sensitive fields excluded. Limit evidence retention and operator access.

[Attendance](https://github.com/AbuDawood/request-processing-sdk.samples/tree/main/samples/attendance-review) supplies its own **History**, **Trace** and **Performance** views. On **Trace**, look for one effect even when receipt checks exceed zero. Continue to [recovery](recovery.md) or the [operations checklist](../operations.md).

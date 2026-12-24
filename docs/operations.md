# Troubleshooting and production checks

Identify the request, pinned release, operation version and decision key first. Use a sanitized trace. Leave credentials, personal data and raw command bodies out of support reports.

## Start with the symptom

| Symptom | First check | Next action |
| --- | --- | --- |
| Package restore fails | SDK target, NuGet.org access and exact package version | Compare the [package list](../README.md#which-package-do-i-need) with the project file. Restore in a clean consumer. |
| Compiler returns no plan | First diagnostic code and path | Compare format, state names and release reference with the [working definition](first-decision.md). |
| Signal is unhandled | Recorded state and pinned version | Check the [outgoing edges](guides/workflow.md). Do not advance the state on refusal. |
| User sees a request but cannot act | Current assignment, subject, office, revision and deadline | Reload the [human task](guides/human-tasks.md) and check the server-side decision. |
| Peer cannot discover a service | Advertised URL, listener prefix, grants and fingerprint | Trace both directions of [enrollment](guides/remote-capability.md). Confirm the selected service ID. |
| A committed referral has no receiver | Original record, staged obligation and relay age | Check [delivery](guides/messaging.md) before sending another message. |
| Approval stays unconfirmed | Owner key, binding and receipt | [Read the receipt](guides/recovery.md) before considering a new attempt. |
| Wait time looks wrong | Observation coverage, clock and active round | Separate [time in status from time waiting](guides/diagnostics.md). |

## Before taking real traffic

- [ ] Authenticate real actors. Enforce least privilege for each subject, service and operation. Replace demo role selectors and local trust material.
- [ ] Verify both URL directions, certificate rotation, protected key storage and the exact catalogue grants. Test denial after revocation.
- [ ] Define who activates each release. Retain prior definitions and calendar versions while a run can still reference them.
- [ ] Isolate storage and queue scopes by deployment. Apply reviewed migrations separately. Test restore with a pending request and an outstanding receipt.
- [ ] Rehearse duplicate delivery, concurrent reviewers, deadline expiry and a lost response. Bound retries and document how an operator resolves uncertainty.
- [ ] Assign an owner for stalled work. Monitor queue age, overdue timers, failures and receipt backlog. Limit logs and support access to what diagnosis requires.

[Return to the SDK](../README.md) · [Review the architecture](architecture/overview.md) · [Exercise the sample](https://github.com/AbuDawood/request-processing-sdk.samples/tree/main/samples/attendance-review)

using System.Text.Json;
using RequestProcessing.Core.Workflow.Capabilities;

namespace RequestProcessing.Core.Workflow.Definitions;

/// <summary>Checks one workflow/1 entry request against a host registry without resolving or executing services.</summary>
/// <param name="registry">Trusted descriptors for the selected host scope.</param>
public sealed class EntryOperationValidator(ServiceRegistry registry)
{
    private readonly BindingValidator _bindings = new(registry ?? throw new ArgumentNullException(nameof(registry)));

    /// <summary>Checks an authored document and independent host metadata without compiling a release.</summary>
    /// <param name="source">One complete workflow/1 source document.</param>
    /// <param name="format">Source syntax, either <c>json</c> or <c>yaml</c>.</param>
    /// <param name="metadata">Host requirements, candidate links, policy and exact selection for this release.</param>
    /// <returns>Read-only source diagnostics, empty on compatibility. Success grants no activation or execution rights.</returns>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    public IReadOnlyList<WorkflowDiagnostic> Validate(string source, string format, BindingPlan metadata) =>
        Inspect(source, format, metadata, null);

    /// <summary>Shares the exact authoring review with optional simulation preparation.</summary>
    /// <param name="source">One authored document.</param>
    /// <param name="format">JSON or YAML syntax.</param>
    /// <param name="metadata">Trusted requirements and policy.</param>
    /// <param name="onValid">Receives the validated source and graph only on complete success.</param>
    /// <returns>Ordered source diagnostics without any service lookup.</returns>
    internal IReadOnlyList<WorkflowDiagnostic> Inspect(string source, string format, BindingPlan metadata,
        Action<JsonElement, IReadOnlyDictionary<string, WorkflowState>>? onValid)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(format);
        ArgumentNullException.ThrowIfNull(metadata);

        var reader = new WorkflowDocumentReader();
        var issues = new List<WorkflowDiagnostic>();
        try
        {
            var document = reader.Read(source, format);
            var release = WorkflowValidator.SingleRelease(document, reader, entry: true);
            var machine = document.GetProperty("machine");
            var states = WorkflowValidator.CheckEntryGraph(machine, release, reader, issues);
            new Review(reader, issues, metadata).Check(machine, release, _bindings);
            if (issues.Count == 0)
            {
                onValid?.Invoke(document, states);
            }
        }
        catch (WorkflowSourceException error)
        {
            issues.Add(error.Diagnostic);
        }

        return Array.AsReadOnly(issues.OrderBy(issue => issue.Path, StringComparer.Ordinal)
            .ThenBy(issue => issue.Code, StringComparer.Ordinal).ToArray());
    }

    private sealed class Review(WorkflowDocumentReader reader, List<WorkflowDiagnostic> issues, BindingPlan metadata)
    {
        /// <summary>Matches the sole entry request and its outcome routes to the trusted requirements.</summary>
        /// <param name="machine">The authored state machine.</param>
        /// <param name="release">The selected release and its proposed binding.</param>
        /// <param name="bindings">The registry's metadata checker.</param>
        internal void Check(JsonElement machine, JsonElement release, BindingValidator bindings)
        {
            AllowOnly(machine, "/machine", "id", "version", "start", "states", "slots");
            AllowOnly(release, "/releases/0", "id", "version", "use", "bind");
            CheckTarget(release);
            var states = machine.GetProperty("states");
            var requests = new List<JsonProperty>();
            foreach (var state in states.EnumerateObject())
            {
                AllowOnly(state.Value, "/machine/states/" + state.Name, "when", "end", "request");
                if (state.Value.TryGetProperty("request", out _))
                {
                    requests.Add(state);
                }
            }

            if (requests.Count != 1)
            {
                Report("request-count", "/machine/states", "Expected exactly one entry request.",
                    "Declare request on one nonterminal state.");
            }
            if (!machine.TryGetProperty("slots", out var slots) || slots.GetPropertyCount() != 1)
            {
                Report("slot-count", "/machine/slots", "Expected exactly one service slot.",
                    "Declare a single versioned entry contract under slots.");
                return;
            }

            var slot = slots.EnumerateObject().Single();
            var contract = CheckRequirement(slot);
            foreach (var state in requests)
            {
                var path = "/machine/states/" + state.Name;
                if (state.Value.GetProperty("request").GetString() != slot.Name)
                {
                    Report("unknown-slot", path + "/request", "This request names an undeclared slot.",
                        "Use the exact name declared under slots.");
                }
                else if (contract != null && state.Value.TryGetProperty("when", out var routes))
                {
                    CheckOutcomes(routes, path + "/when", contract);
                }
            }

            if (CheckBinding(release, slot.Name) && contract != null && metadata.Required.Count == 1)
            {
                CheckPolicy(bindings, "/releases/0/bind/" + slot.Name);
            }
        }

        private void AllowOnly(JsonElement value, string path, params string[] allowed)
        {
            foreach (var field in value.EnumerateObject())
            {
                if (!allowed.Contains(field.Name, StringComparer.Ordinal))
                {
                    Report("unsupported-feature", WorkflowDocumentReader.PropertyPath(path, field.Name),
                        "This field is outside the entry validation profile.", "Use only one parameterless entry request.");
                }
            }
        }

        private void CheckTarget(JsonElement release)
        {
            var target = metadata.Selection.Target;
            if (release.GetProperty("id").GetString() != target.Id)
            {
                Report("selection-mismatch", "/releases/0/id", "The selected release ID differs.",
                    "Choose the release authorized by the host rule.");
            }
            if (release.GetProperty("version").GetInt32() != target.Version)
            {
                Report("selection-mismatch", "/releases/0/version", "The selected release revision differs.",
                    "Use the exact revision authorized by the host rule.");
            }
        }

        private ServiceContract? CheckRequirement(JsonProperty slot)
        {
            var path = "/machine/slots/" + slot.Name;
            if (!metadata.Required.TryGetValue(slot.Name, out var contract))
            {
                Report("missing-contract", path, "The host has no requirement for this slot.",
                    "Supply the trusted entry contract for the declared slot.");
                return null;
            }
            if (metadata.Required.Count != 1)
            {
                Report("unexpected-slot", "/machine/slots", "The host requires additional slots.",
                    "Select requirements for exactly the declared slot.");
            }
            if (!Matches(slot.Value, contract.Reference) || contract.Mode != "entry" || contract.Outcomes.Count == 0)
            {
                Report("contract-mismatch", path, "The slot needs an exact entry contract with named results.",
                    "Check its ID, revision, operation mode and outcome definitions.");
                return null;
            }

            return contract;
        }

        private void CheckOutcomes(JsonElement routes, string path, ServiceContract contract)
        {
            foreach (var route in routes.EnumerateObject())
            {
                if (!contract.Outcomes.ContainsKey(route.Name))
                {
                    Report("unknown-outcome", path + "/" + route.Name, "The contract has no such outcome.",
                        "Use the exact case and spelling of a declared outcome.");
                }
            }
            foreach (var name in contract.Outcomes.Keys)
            {
                if (!routes.TryGetProperty(name, out _))
                {
                    Report("missing-outcome", path + "/" + name, "A declared result has no destination.",
                        "Add an explicit state destination for this outcome.");
                }
            }
        }

        private bool CheckBinding(JsonElement release, string slot)
        {
            const string path = "/releases/0/bind";
            var location = path + "/" + slot;
            if (release.TryGetProperty("bind", out var map))
            {
                foreach (var item in map.EnumerateObject())
                {
                    if (item.Name != slot)
                    {
                        Report("unknown-slot", path + "/" + item.Name, "This binding has no declared slot.",
                            "Remove assignments for undeclared slots.");
                    }
                }
            }
            if (map.ValueKind != JsonValueKind.Object || !map.TryGetProperty(slot, out var reference)
                || !metadata.Links.TryGetValue(slot, out var link))
            {
                Report("missing-binding", location, "The required service binding is missing.",
                    "Supply an exact link in both the release and the host proposal.");
                return false;
            }
            if (!Matches(reference, link.Binding) || link.Parameters.Count != 0)
            {
                Report("policy-violation", location, "The binding differs from the parameterless host proposal.",
                    "Select the proposed service revision without parameters.");
                return false;
            }

            return true;
        }

        private void CheckPolicy(BindingValidator bindings, string location)
        {
            try
            {
                // Check compares trusted descriptors only. Validate would also probe a live DI scope.
                bindings.Check(metadata);
            }
            catch (BindingFailure failure)
            {
                var correction = failure.Code switch
                {
                    "contract-mismatch" => "Select an implementation matching the complete input and result schemas.",
                    "missing-binding" => "Register the exact proposed service revision.",
                    "binding-mismatch" => "Restore the registered implementation with its approved digest.",
                    "unexpected-slot" => "Remove additional host links and approvals.",
                    _ => "Check the host scope, route, profile and exact slot approval."
                };
                Report(failure.Code, location, "The host cannot accept this binding.", correction);
            }
        }

        private static bool Matches(JsonElement reference, CapabilityRef expected) =>
            reference.GetString() == FormattableString.Invariant($"{expected.Id}@{expected.Version}");

        private void Report(string code, string path, string message, string correction) =>
            issues.Add(reader.Error(code, path, message, correction).Diagnostic);
    }
}

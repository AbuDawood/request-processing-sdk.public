using System.Text.Json;
using Json.Schema;

namespace RequestProcessing.Core.Workflow.Definitions;

/// <summary>Validates the bundled language schema before selecting and linking the supported profile.</summary>
internal static class WorkflowValidator
{
    private static readonly JsonSchema Schema = LoadSchema();

    /// <summary>Checks shape, capabilities and graph integrity before exposing a release.</summary>
    /// <param name="document">Typed source tree, with duplicate keys already excluded.</param>
    /// <param name="source">Original field locations used when an error is found.</param>
    /// <returns>The immutable graph for the selected machine revision.</returns>
    /// <exception cref="WorkflowSourceException">The supplied definition is invalid or requires an unsupported feature.</exception>
    internal static WorkflowPlan Link(JsonElement document, WorkflowDocumentReader source)
    {
        var release = SingleRelease(document, source, entry: false);
        var machine = document.GetProperty("machine");
        RequireProfile(machine, "/machine", source, "id", "version", "start", "states");
        RequireProfile(release, "/releases/0", source, "id", "version", "use");
        CheckMachine(machine, release, source, error => throw error, entry: false);

        var start = machine.GetProperty("start").GetString()!;
        var states = ReadStates(machine.GetProperty("states"), source, error => throw error, entry: false);
        CheckReachability(states, start, source, error => throw error);
        var digests = ReleaseDigest.Compute(document);
        return new WorkflowPlan(release.GetProperty("id").GetString()!, release.GetProperty("version").GetInt32(),
            machine.GetProperty("id").GetString()!, machine.GetProperty("version").GetInt32(),
            digests.Release, digests.Machine, start, states);
    }

    /// <summary>Validates the bundled schema and selects the sole release for either profile.</summary>
    /// <param name="document">The complete authored source tree.</param>
    /// <param name="source">Reader holding the original source locations.</param>
    /// <param name="entry">Use entry diagnostics for service profiles.</param>
    /// <returns>The only release in a structurally valid document.</returns>
    internal static JsonElement SingleRelease(JsonElement document, WorkflowDocumentReader source, bool entry)
    {
        CheckShape(document, source, entry);
        var releases = document.GetProperty("releases");
        if (releases.GetArrayLength() != 1)
        {
            throw source.Error("unsupported-feature", "/releases",
                entry ? "Entry validation requires a single release." : "Only one release can be simulated at a time.",
                "Supply exactly one release.");
        }

        return releases[0];
    }

    /// <summary>Checks an entry graph without linking or assigning any executable identity.</summary>
    /// <param name="machine">The structurally valid machine.</param>
    /// <param name="release">Release selecting the machine revision.</param>
    /// <param name="source">Reader holding the original source locations.</param>
    /// <param name="issues">Destination for independent semantic errors.</param>
    /// <returns>Parsed transitions for preparation only when the complete review has no diagnostics.</returns>
    internal static IReadOnlyDictionary<string, WorkflowState> CheckEntryGraph(JsonElement machine, JsonElement release, WorkflowDocumentReader source,
        List<WorkflowDiagnostic> issues)
    {
        void Report(WorkflowSourceException error) => issues.Add(error.Diagnostic);

        CheckMachine(machine, release, source, Report, entry: true);
        var start = machine.GetProperty("start").GetString()!;
        var before = issues.Count;
        var states = ReadStates(machine.GetProperty("states"), source, Report, entry: true);
        // A broken edge makes downstream reachability speculative. Still check the start.
        if (issues.Count == before || !states.ContainsKey(start))
        {
            CheckReachability(states, start, source, Report);
        }

        return states;
    }

    /// <summary>Checks the selected machine and exact release link for all profiles.</summary>
    /// <param name="machine">Validated graph source.</param>
    /// <param name="release">Release selecting the machine.</param>
    /// <param name="source">Original field positions.</param>
    /// <param name="report">Receives link diagnostics.</param>
    /// <param name="entry">Selects service profile suggestions.</param>
    /// <param name="path">Location of the selected release within the original definition.</param>
    internal static void CheckMachine(JsonElement machine, JsonElement release, WorkflowDocumentReader source,
        Action<WorkflowSourceException> report, bool entry, string path = "/releases/0")
    {
        // The schema uses $ anchors, which also match before a final line feed in .NET.
        CheckWholeNames(machine, "/machine", source);
        CheckWholeNames(release, path, source);
        var machineId = machine.GetProperty("id").GetString()!;
        var version = machine.GetProperty("version").GetInt32();
        var expected = FormattableString.Invariant($"{machineId}@{version}");
        if (release.GetProperty("use").GetString() != expected)
        {
            report(source.Error("unknown-machine", path + "/use",
                "The release references a different machine or revision.",
                entry ? "Use the declared machine ID and exact revision." : $"Set use to {expected}."));
        }
    }

    private static JsonSchema LoadSchema()
    {
        using var stream = typeof(WorkflowValidator).Assembly.GetManifestResourceStream("workflow-v1.schema.json")
            ?? throw new InvalidOperationException("Missing bundled workflow/1 schema.");
        using var reader = new StreamReader(stream);
        return JsonSchema.FromText(reader.ReadToEnd());
    }

    /// <summary>Checks the whole schema before a profile selects one release by coordinate.</summary>
    /// <param name="document">Complete authored definition.</param>
    /// <param name="source">Reader preserving source locations.</param>
    /// <param name="entry">Apply schedule diagnostics for entry and task profiles.</param>
    internal static void CheckShape(JsonElement document, WorkflowDocumentReader source, bool entry)
    {
        // Flattening also includes failures under successful oneOf evaluations. An unrelated bad
        // release reference can then appear to be a problem on a perfectly valid request.
        var verdict = Schema.Evaluate(document, new EvaluationOptions { OutputFormat = OutputFormat.Hierarchical });
        if (verdict.IsValid)
        {
            return;
        }

        // A rejected oneOf has errors for both alternatives. Point at the extra member
        // in the intended state shape instead of an error from the other alternative.
        if (document.ValueKind == JsonValueKind.Object && document.TryGetProperty("machine", out var machine)
            && machine.ValueKind == JsonValueKind.Object && machine.TryGetProperty("states", out var states)
            && states.ValueKind == JsonValueKind.Object)
        {
            foreach (var state in states.EnumerateObject())
            {
                if (state.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var terminal = state.Value.TryGetProperty("end", out _);
                foreach (var field in state.Value.EnumerateObject())
                {
                    if (terminal ? field.Name != "end" : field.Name is not ("when" or "task" or "request" or "timers"))
                    {
                        var location = WorkflowDocumentReader.PropertyPath("/machine/states", state.Name);
                        throw source.Error("invalid-shape", WorkflowDocumentReader.PropertyPath(location, field.Name),
                            "Unexpected field on this state.", terminal
                                ? "Keep only end set to true on a terminal state."
                                : "Remove the field and declare a named signal under when.");
                    }
                }
            }
        }

        var path = ShapeErrors(verdict, document, entry)
            .Where(item => item.Errors?.Count > 0)
            .Select(item => item.InstanceLocation.ToString())
            .OrderByDescending(pointer => pointer.Count(character => character == '/'))
            .FirstOrDefault() ?? "";
        throw source.Error("invalid-shape", path, "This field does not match the workflow/1 schema.",
            "Check required fields, supported names, exact references and value types.");
    }

    private static IEnumerable<EvaluationResults> ShapeErrors(EvaluationResults result, JsonElement document, bool entry)
    {
        if (result.IsValid)
        {
            yield break;
        }

        // A malformed state can fail both shapes. Follow the branch matching the authored state.
        var evaluation = result.EvaluationPath.ToString();
        if (result.InstanceLocation.ToString().StartsWith("/machine/states/", StringComparison.Ordinal)
            && (evaluation.EndsWith("/oneOf/0", StringComparison.Ordinal) || evaluation.EndsWith("/oneOf/1", StringComparison.Ordinal))
            && result.InstanceLocation.Evaluate(document) is { ValueKind: JsonValueKind.Object } state
            && evaluation.EndsWith('0') != state.TryGetProperty("end", out _))
        {
            yield break;
        }

        // Select the working-day branch for a complete calendar schedule with an extra elapsed field.
        // Otherwise the first oneOf failure misleadingly points at the valid workingDays field.
        if (entry && evaluation.EndsWith("/oneOf/0", StringComparison.Ordinal)
            && result.InstanceLocation.ToString().StartsWith("/releases/", StringComparison.Ordinal)
            && result.InstanceLocation.Evaluate(document) is { ValueKind: JsonValueKind.Object } schedule
            && schedule.TryGetProperty("workingDays", out _) && schedule.TryGetProperty("calendar", out _))
        {
            yield break;
        }

        yield return result;
        foreach (var child in result.Details ?? [])
        {
            foreach (var failure in ShapeErrors(child, document, entry))
            {
                yield return failure;
            }
        }
    }

    private static void RequireProfile(JsonElement node, string path, WorkflowDocumentReader source, params string[] allowed)
    {
        foreach (var field in node.EnumerateObject())
        {
            if (!allowed.Contains(field.Name, StringComparer.Ordinal))
            {
                throw source.Error("unsupported-feature", $"{path}/{field.Name}",
                    $"This profile does not support {field.Name}.", "Use a service-free machine with signal edges and explicit terminals.");
            }
        }
    }

    private static void CheckWholeNames(JsonElement node, string path, WorkflowDocumentReader source)
    {
        foreach (var field in node.EnumerateObject())
        {
            var member = WorkflowDocumentReader.PropertyPath(path, field.Name);
            if (field.Name.EndsWith('\n') || field.Value.ValueKind == JsonValueKind.String && field.Value.GetString()!.EndsWith('\n'))
            {
                throw source.Error("invalid-shape", member,
                    "A name or reference ends with a newline.", "Remove the trailing newline from the name or reference.");
            }

            if (field.Value.ValueKind == JsonValueKind.Object)
            {
                CheckWholeNames(field.Value, member, source);
            }
        }
    }

    private static Dictionary<string, WorkflowState> ReadStates(JsonElement graph, WorkflowDocumentReader source,
        Action<WorkflowSourceException> report, bool entry)
    {
        var names = graph.EnumerateObject().Select(state => state.Name).ToHashSet(StringComparer.Ordinal);
        var states = new Dictionary<string, WorkflowState>(StringComparer.Ordinal);
        foreach (var state in graph.EnumerateObject())
        {
            var path = $"/machine/states/{state.Name}";
            if (!entry)
            {
                RequireProfile(state.Value, path, source, "end", "when");
            }

            var transitions = new Dictionary<string, string>(StringComparer.Ordinal);
            if (state.Value.TryGetProperty("when", out var signals))
            {
                foreach (var signal in signals.EnumerateObject())
                {
                    var destination = signal.Value.GetString()!;
                    if (!names.Contains(destination))
                    {
                        report(source.Error("unknown-state", $"{path}/when/{signal.Name}",
                            "The signal destination does not exist.", "Use the exact name of a declared state."));
                    }
                    else if (entry && destination == state.Name && state.Value.TryGetProperty("request", out _))
                    {
                        report(source.Error("automatic-loop", $"{path}/when/{signal.Name}",
                            "This result would repeat the entry request immediately.", "Choose a different destination."));
                    }

                    transitions.Add(signal.Name, destination);
                }
            }

            if (entry && transitions.Count == 0 && !state.Value.TryGetProperty("end", out _))
            {
                report(source.Error("missing-outcome", $"{path}/when",
                    "A nonterminal state needs an exit.", "Declare the outgoing transitions under when."));
            }

            states.Add(state.Name, new WorkflowState(transitions));
        }

        return states;
    }

    /// <summary>Verifies all destinations are reachable after profile-specific edge expansion.</summary>
    /// <param name="states">Linked graph without dangling edges.</param>
    /// <param name="start">Initial state name.</param>
    /// <param name="source">Original field positions.</param>
    /// <param name="report">Receives reachability diagnostics.</param>
    internal static void CheckReachability(Dictionary<string, WorkflowState> states, string start,
        WorkflowDocumentReader source, Action<WorkflowSourceException> report)
    {
        if (!states.ContainsKey(start))
        {
            report(source.Error("unknown-state", "/machine/start",
                "The initial state does not exist.", "Set start to a declared state name."));
            return;
        }

        var reachable = new HashSet<string>(StringComparer.Ordinal) { start };
        var pending = new Queue<string>();
        pending.Enqueue(start);
        while (pending.TryDequeue(out var name))
        {
            foreach (var target in states[name].Transitions.Values)
            {
                if (reachable.Add(target))
                {
                    pending.Enqueue(target);
                }
            }
        }

        if (!reachable.Any(name => states[name].IsTerminal))
        {
            report(source.Error("no-reachable-terminal", "/machine/states",
                "No terminal state is reachable from start.", "Add a path from start to a state with end set to true."));
        }

        foreach (var name in states.Keys)
        {
            if (!reachable.Contains(name))
            {
                report(source.Error("unreachable-state", $"/machine/states/{name}",
                    "No path from start reaches this state.", "Connect the state to the graph or remove it."));
            }
        }
    }
}

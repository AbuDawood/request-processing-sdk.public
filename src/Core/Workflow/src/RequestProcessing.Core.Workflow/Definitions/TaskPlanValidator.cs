using System.Text.Json;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.HumanTasks;

namespace RequestProcessing.Core.Workflow.Definitions;

/// <summary>Links task states and expands explicit interrupts before checking reachability.</summary>
/// <param name="reader">Source coordinates.</param>
/// <param name="bindings">Approved service links.</param>
/// <param name="policy">Trusted task rules.</param>
/// <param name="releasePath">Authored position of the selected release.</param>
internal sealed class TaskPlanValidator(WorkflowDocumentReader reader, BindingPlan bindings, TaskPolicy policy, string releasePath)
{
    private readonly List<WorkflowDiagnostic> _issues = [];
    private readonly Dictionary<string, Dictionary<string, string>> _edges = new(StringComparer.Ordinal);
    private readonly string Release = releasePath;
    private readonly Dictionary<string, string> _clockTargets = new(StringComparer.Ordinal);

    /// <summary>Contains the validated native edge input.</summary>
    internal Dictionary<string, WorkflowState> States { get; } = new(StringComparer.Ordinal);

    /// <summary>Identifies the steps belonging to the task.</summary>
    internal Dictionary<string, TaskSite> Sites { get; } = new(StringComparer.Ordinal);

    /// <summary>Tracks authored origins after expansion.</summary>
    internal Dictionary<(string, string), string> Sources { get; } = [];

    private void Error(string path, string code, string correction) =>
        _issues.Add(reader.Error(code, path, "The task profile cannot use this declaration.", correction).Diagnostic);

    private void Report(WorkflowSourceException error) => _issues.Add(error.Diagnostic);

    /// <summary>Reviews one structurally valid source.</summary>
    /// <param name="machine">Task graph.</param>
    /// <param name="release">Exact release selection.</param>
    /// <returns>Diagnostics ordered by authored pointer.</returns>
    internal IReadOnlyList<WorkflowDiagnostic> Check(JsonElement machine, JsonElement release)
    {
        WorkflowValidator.CheckMachine(machine, release, reader, Report, entry: true, path: Release);
        if (!machine.TryGetProperty("tasks", out var tasks) || tasks.EnumerateObject().Count() != 1)
        {
            Error("/machine/tasks", "unsupported-feature", "Declare exactly one task.");
            return _issues;
        }
        var task = tasks.EnumerateObject().Single();
        var key = task.Name;
        var spec = task.Value;
        var resolver = Text(spec, "resolve");
        if (machine.TryGetProperty("interactions", out _))
        {
            Error("/machine/interactions", "unsupported-feature", "Use only the interactions owned by the task.");
        }
        if (policy.Timing == null && release.TryGetProperty("timers", out _))
        {
            Error(Release + "/timers", "unsupported-feature", "Use a task profile with an installed timing policy.");
        }
        CheckContracts(machine, release, spec);
        var assignments = spec.GetProperty("assignments").EnumerateObject()
            .ToDictionary(x => x.Name, x => Text(x.Value, "type"));
        var graph = machine.GetProperty("states");
        foreach (var node in graph.EnumerateObject())
        {
            _edges.Add(node.Name, []);
            var path = "/machine/states/" + node.Name;
            var resolves = node.Value.TryGetProperty("request", out var request);
            var managed = node.Value.TryGetProperty("task", out var site);
            if (policy.Timing == null && node.Value.TryGetProperty("timers", out _) || resolves && (!managed || request.GetString() != resolver))
            {
                Error(path, "unsupported-feature", "Only an explicit task resolver request is supported.");
            }
            if (managed)
            {
                string? kind = null;
                if (Text(site, "use") != key)
                {
                    Error(path + "/task/use", "unknown-task", "Name the declared task.");
                }
                if (site.TryGetProperty("assignment", out var target)
                    && (resolves || !assignments.TryGetValue(target.GetString()!, out kind)))
                {
                    Error(path + "/task/assignment", resolves ? "invalid-assignment" : "unknown-assignment",
                        "Select a declared assignment only outside routing.");
                }
                Sites.Add(node.Name, new TaskSite(resolves, kind));
            }
            if (node.Value.TryGetProperty("when", out var when))
            {
                Expand(node.Name, when, path + "/when");
            }
        }
        if (policy.Timing != null && _issues.Count == 0)
        {
            LinkTimers(graph, release, policy.Timing);
        }
        if (machine.TryGetProperty("interrupts", out var interrupts))
        {
            var index = 0;
            foreach (var item in interrupts.EnumerateArray())
            {
                var path = $"/machine/interrupts/{index++}";
                var sources = item.GetProperty("from");
                for (var i = 0; i < sources.GetArrayLength(); i++)
                {
                    var from = sources[i].GetString()!;
                    var known = graph.TryGetProperty(from, out var node);
                    if (!known || node.TryGetProperty("end", out _))
                    {
                        Error(FormattableString.Invariant($"{path}/from/{i}"), known ? "terminal-source" : "unknown-state",
                            "Select existing nonterminal states.");
                        continue;
                    }
                    Expand(from, item.GetProperty("when"), path + "/when");
                }
            }
        }
        var start = Text(machine, "start");
        if (!graph.TryGetProperty(start, out _))
        {
            Error("/machine/start", "unknown-state", "Select a declared start state.");
        }
        else if (policy.Timing != null && Sites.GetValueOrDefault(start)?.Resolve != true
            || !Sites.Values.Any(x => x.Resolve) || !Sites.Values.Any(x => x.Kind != null)
            || Sites.GetValueOrDefault(start)?.Kind != null)
        {
            Error("/machine/states", "missing-resolution", "Enter a resolver before an actionable state.");
        }
        foreach (var (state, edges) in _edges)
        {
            States.Add(state, new WorkflowState(edges));
            if (!graph.GetProperty(state).TryGetProperty("end", out _))
            {
                if (policy.Timing == null)
                {
                    CheckEdges(state, edges);
                }
                else
                {
                    CheckTimedEdges(state, edges, graph, key);
                }
            }
        }
        foreach (var rule in policy.Inbound)
        {
            if (!Sources.ContainsKey((rule.State, rule.Name)) || rule.Producer is null || !Enum.IsDefined(rule.Kind))
            {
                Error("/machine/interrupts", "invalid-authority", "Authorize only declared inputs with a known producer.");
            }
        }
        if (_issues.Count == 0)
        {
            WorkflowValidator.CheckReachability(States, start, reader, Report);
            if (policy.Timing != null)
            {
                // Validate all authored routes, then emit only enabled clock edges.
                foreach (var (name, source) in _clockTargets)
                {
                    if (!policy.Timing.Timers.Any(t => t.Name == name))
                    {
                        _edges[source].Remove(name);
                        Sources.Remove((source, name));
                        States[source] = new WorkflowState(_edges[source]);
                    }
                }
            }
        }
        return _issues.OrderBy(x => x.Path, StringComparer.Ordinal).ToArray();
    }

    private void Expand(string state, JsonElement transitions, string path)
    {
        foreach (var edge in transitions.EnumerateObject())
        {
            var location = path + "/" + edge.Name;
            if (edge.Name.EndsWith('\n') || !_edges[state].TryAdd(edge.Name, edge.Value.GetString()!))
            {
                Error(location, "ambiguous-transition", "Use one exact mapping per state and input.");
                continue;
            }
            Sources.Add((state, edge.Name), location);
        }
    }

    private void CheckEdges(string state, Dictionary<string, string> edges)
    {
        var site = Sites.GetValueOrDefault(state);
        var path = "/machine/states/" + state;
        var required = site?.Resolve == true ? policy.Assignments.Select(x => x.Name)
            : site?.Kind != null ? policy.Actions.Where(x => policy.Enabled.Contains(x.Name)).Select(x => x.Value) : [];
        if (required.Any(x => !edges.ContainsKey(x)))
        {
            Error(path, "missing-outcome", "Map every enabled result.");
        }
        var exits = false;
        foreach (var (input, destination) in edges)
        {
            var location = Sources[(state, input)];
            if (!_edges.ContainsKey(destination))
            {
                Error(location, "unknown-state", "Use an existing destination.");
                continue;
            }
            var target = Sites.GetValueOrDefault(destination);
            var assignment = policy.Assignments.FirstOrDefault(x => x.Name == input);
            var permission = policy.Inbound.FirstOrDefault(x => x.State == state && x.Name == input);
            var decision = policy.Actions.Any(x => x.Value == input);
            if (assignment != null)
            {
                if (site?.Resolve != true || target?.Kind != assignment.Value || permission != null || decision)
                {
                    Error(location, "invalid-result", "Route each resolver result directly to its matching assignment.");
                }
                exits = true;
            }
            else if (target?.Kind != null || decision && (site?.Kind == null || permission != null || target != null)
                || permission?.Kind == FactKind.Reassignment && (site == null || target?.Resolve != true)
                || permission?.Kind == FactKind.Cancellation && _edges[destination].Count != 0
                || permission?.Kind == FactKind.External && site != null && target != null)
            {
                Error(location, "invalid-transition", "Keep assignments resolver-only and close the task on a decision.");
            }
            else
            {
                exits |= permission != null || policy.Actions.Any(x => x.Value == input && policy.Enabled.Contains(x.Name));
            }
        }
        if (!exits)
        {
            Error(path, "missing-exit", "Enable a result or an authorized external fact.");
        }
    }

    private void CheckContracts(JsonElement machine, JsonElement release, JsonElement task)
    {
        var path = "/machine/tasks/" + machine.GetProperty("tasks").EnumerateObject().Single().Name;
        var actions = task.GetProperty("actions").EnumerateArray().Select(x => x.GetString()!).ToHashSet();
        var names = policy.Actions.Select(x => x.Name).ToHashSet();
        if (!actions.IsSubsetOf(names))
        {
            Error(path + "/actions", "unsupported-action", "Use only actions provided by the installed task.");
        }
        else if (actions.Any(x => x.EndsWith('\n')) || policy.Enabled.IsDefaultOrEmpty
            || policy.Enabled.Any(x => !actions.Contains(x)) || names.Count != policy.Actions.Length
            || policy.Enabled.Distinct().Count() != policy.Enabled.Length
            || policy.Inbound.DistinctBy(x => (x.State, x.Name)).Count() != policy.Inbound.Length
            || policy.Assignments.DistinctBy(x => x.Name).Count() != policy.Assignments.Length)
        {
            Error(path + "/actions", "invalid-policy", "Declare unique command actions and narrow the release to a supported subset.");
        }
        if (policy.Timing != null)
        {
            CheckTimedContracts(machine, release, task, path, policy.Timing);
            return;
        }
        var target = bindings.Selection.Target;
        var roles = new[] { ("resolve", "entry"), ("authorize", "authorize"), ("request", "interactive") };
        if (Text(release, "id") != target.Id || release.GetProperty("version").GetInt32() != target.Version
            || !machine.TryGetProperty("slots", out var slots) || slots.EnumerateObject().Count() != 3
            || !release.TryGetProperty("bind", out var bind) || bind.EnumerateObject().Count() != 3
            || bindings.Required.Count != 3 || roles.Select(x => Text(task, x.Item1)).Distinct().Count() != 3)
        {
            Error(Release, "invalid-binding", "Select the reviewed release and its three distinct slots.");
            return;
        }
        var resolver = Text(task, "resolve");
        foreach (var (role, mode) in roles)
        {
            var name = Text(task, role);
            if (!bindings.Required.TryGetValue(name, out var contract) || contract.Mode != mode
                || !Matches(slots, name, contract.Reference) || !Matches(bind, name, bindings.Links[name].Binding)
                || contract.Input is not WorkflowDataContract<string>
                || contract.Outcomes.Values.Any(x => x is not WorkflowDataContract<string>)
                || role == "authorize" && !contract.Outcomes.Keys.ToHashSet().SetEquals(["allowed", "denied"])
                || role == "resolve" && !contract.Outcomes.Keys.ToHashSet().SetEquals(policy.Assignments.Select(x => x.Name))
                || role == "request" && !contract.Outcomes.Keys.ToHashSet().SetEquals(policy.Actions.Select(x => x.Value))
                || role != "resolve" && bindings.Links[name].Parameters.Count != 0)
            {
                Error(Release + "/bind/" + name, "contract-mismatch", "Match slot role, typed text contracts, outcomes and approved binding.");
            }
        }
        var pool = policy.Assignments.Any(x => x.Value == "CandidatePool");
        var hasParameters = release.TryGetProperty("with", out var parameters);
        if (!bindings.Links.TryGetValue(resolver, out var link) || pool != hasParameters
            || pool && (policy.PoolPolicy is null || parameters.EnumerateObject().Count() != 1
                || !parameters.TryGetProperty(resolver, out var values) || values.EnumerateObject().Count() != 1
                || !Matches(values, "poolPolicy", policy.PoolPolicy) || link.Parameters.Count != 1
                || link.Parameters.GetValueOrDefault("poolPolicy") != policy.PoolPolicy)
            || !pool && (link.Parameters.Count != 0 || policy.PoolPolicy != null))
        {
            Error(Release + "/with", "invalid-policy", "Use the exact approved resolver pool policy only for pool routing.");
        }
    }

    private void CheckTimedContracts(JsonElement machine, JsonElement release, JsonElement task, string taskPath, TimedTaskPolicy timing)
    {
        var resolver = Text(task, "resolve");
        var authorize = Text(task, "authorize");
        var decide = Text(task, "request");
        var hasBindings = release.TryGetProperty("bind", out var bind);
        foreach (var name in bindings.Required.Keys.Order(StringComparer.Ordinal))
        {
            if (!hasBindings || !bind.TryGetProperty(name, out _))
            {
                Error(Release + "/bind/" + name, "missing-binding", "Bind each enabled slot to its approved service.");
                return;
            }
        }
        if (timing.Timers.IsDefault || timing.Timers.Any(t => t == null)
            || timing.Timers.DistinctBy(t => t.Name).Count() != timing.Timers.Length
            || timing.Timers.Count(t => t.Target != null) > 1
            || policy.PoolPolicy == null || timing.RejectReasonMax <= 0
            || timing.AllowReturn != policy.Enabled.Contains("return")
            || !policy.Assignments.Select(x => x.Value).Order().SequenceEqual(["CandidatePool", "User"])
            || !machine.TryGetProperty("slots", out var slots) || !hasBindings
            || bind.EnumerateObject().Count() != 3 + timing.Timers.Length
            || bindings.Required.Count != 3 + timing.Timers.Length
            || timing.Timers.Select(t => t.Request).Append(resolver).Append(authorize).Append(decide).Distinct().Count()
            != bindings.Required.Count)
        {
            Error(Release, "invalid-binding", "Select distinct approved task roles and the enabled timers only.");
            return;
        }
        void Role(string slot, string mode, IEnumerable<string> outcomes, string? role = null)
        {
            if (role != null && !slots.TryGetProperty(slot, out _))
            {
                Error(taskPath + "/" + role, "unknown-slot", "Use a declared slot for the task role.");
                return;
            }
            if (role != null && !bindings.Required.ContainsKey(slot))
            {
                Error(taskPath + "/" + role, "contract-mismatch", "Use the installed contract for this task role.");
                return;
            }
            if (!bindings.Required.TryGetValue(slot, out var contract) || contract.Mode != mode
                || !Matches(slots, slot, contract.Reference) || !Matches(bind, slot, bindings.Links[slot].Binding)
                || contract.Input is not WorkflowDataContract<string>
                || contract.Outcomes.Values.Any(x => x is not WorkflowDataContract<string>)
                || !contract.Outcomes.Keys.ToHashSet().SetEquals(outcomes)
                || slot != resolver && bindings.Links[slot].Parameters.Count != 0)
            {
                Error(Release + "/bind/" + slot, "contract-mismatch", "Install the exact typed role, outcomes and binding.");
            }
        }
        Role(resolver, "entry", policy.Assignments.Select(x => x.Name), "resolve");
        Role(authorize, "authorize", ["allowed", "denied", "unavailable"], "authorize");
        Role(decide, "interactive", policy.Actions.Select(x => x.Value), "request");
        foreach (var timer in timing.Timers)
        {
            Role(timer.Request, "background", timer.Target == null ? [] : ["transferApplied", "transferSuperseded", "transferDeferred"]);
        }
        if (!release.TryGetProperty("with", out var parameters))
        {
            Error(Release + "/with", "policy-violation", "Supply the approved pool and decision restrictions.");
            return;
        }
        foreach (var parameter in parameters.EnumerateObject())
        {
            if (!slots.TryGetProperty(parameter.Name, out _))
            {
                Error(Release + "/with/" + parameter.Name, "unknown-slot", "Configure only declared service slots.");
                return;
            }
        }
        if (!parameters.TryGetProperty(resolver, out var resolverValues) || resolverValues.EnumerateObject().Count() != 1
            || !Matches(resolverValues, "poolPolicy", policy.PoolPolicy)
            || !bindings.Links.TryGetValue(resolver, out var link) || link.Parameters.Count != 1
            || link.Parameters.GetValueOrDefault("poolPolicy") != policy.PoolPolicy)
        {
            Error(Release + "/with/" + resolver + "/poolPolicy", "policy-violation", "Use the approved resolver pool policy.");
        }
        if (parameters.EnumerateObject().Count() != 2 || !parameters.TryGetProperty(decide, out var options)
            || options.EnumerateObject().Count() != 2 || !options.TryGetProperty("rejectReasonMax", out var maximum)
            || maximum.ValueKind != JsonValueKind.Number || !maximum.TryGetInt32(out var limit) || limit != timing.RejectReasonMax)
        {
            Error(Release + "/with", "policy-violation", "Use the approved pool and decision restrictions.");
        }
        else if (!options.TryGetProperty("allowReturn", out var allow) || allow.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || allow.GetBoolean() != timing.AllowReturn)
        {
            Error(Release + "/with/" + decide + "/allowReturn", "policy-violation", "Use the approved return policy.");
        }
    }

    private void LinkTimers(JsonElement graph, JsonElement release, TimedTaskPolicy timing)
    {
        var declarations = new HashSet<string>(StringComparer.Ordinal);
        var hasRules = release.TryGetProperty("timers", out var rules);
        var count = hasRules ? rules.EnumerateObject().Count() : 0;
        foreach (var state in graph.EnumerateObject())
        {
            if (!state.Value.TryGetProperty("timers", out var timers))
            {
                continue;
            }
            foreach (var item in timers.EnumerateObject())
            {
                var location = $"/machine/states/{state.Name}/timers/{item.Name}";
                var target = item.Value.TryGetProperty("go", out var go) ? go.GetString() : null;
                if (target != null && !graph.TryGetProperty(target, out _))
                {
                    Error(location + "/go", "unknown-state", "Select a declared timer destination.");
                    continue;
                }
                if (Sites.GetValueOrDefault(state.Name)?.Kind != "User" || !declarations.Add(item.Name)
                    || _edges[state.Name].ContainsKey(item.Name)
                    || target != null && Sites.GetValueOrDefault(target) is not { Kind: null, Resolve: false })
                {
                    Error(location, "invalid-timer", "Bind each timer once on an individual assignment and transfer only to a suspended task.");
                    continue;
                }
                if (target != null)
                {
                    _clockTargets.Add(item.Name, state.Name);
                    _edges[state.Name].Add(item.Name, target);
                    Sources.Add((state.Name, item.Name), location);
                }
                var rule = timing.Timers.FirstOrDefault(t => t.Name == item.Name);
                JsonElement schedule = default;
                var enabled = hasRules && rules.TryGetProperty(item.Name, out schedule);
                if (rule == null && enabled)
                {
                    Error(Release + "/timers/" + item.Name, "policy-violation", "Enable only approved timers.");
                    continue;
                }
                var elapsedConflict = false;
                if (rule != null && (rule.Target != target || rule.Request != Text(item.Value, "request")
                    || rule.Anchor != (target == null ? "assignedAt" : "roundStartedAt")
                    || !enabled || !rule.Matches(schedule, out elapsedConflict)))
                {
                    var path = Release + "/timers/" + item.Name;
                    if (elapsedConflict)
                    {
                        Error(path + "/elapsed", "policy-violation", "Use the exact elapsed duration approved for this release.");
                    }
                    else if (enabled && schedule.TryGetProperty("anchor", out var anchor)
                        && anchor.GetString() is not ("assignedAt" or "roundStartedAt"))
                    {
                        Error(path + "/anchor", "unknown-anchor", "Use an installed task timestamp.");
                    }
                    else if (enabled && schedule.TryGetProperty("calendar", out var calendar) && calendar.GetString() != rule.Calendar)
                    {
                        Error(path + "/calendar", "unknown-calendar", "Use the installed calendar reference.");
                    }
                    else
                    {
                        Error(path, "invalid-timer", "Match the approved request, destination, anchor and schedule.");
                    }
                }
            }
        }
        if (count != timing.Timers.Length || timing.Timers.Any(t => !declarations.Contains(t.Name)))
        {
            Error(Release + "/timers", "invalid-timer", "Enable exactly the approved declared clocks.");
        }
    }

    private void CheckTimedEdges(string state, Dictionary<string, string> edges, JsonElement graph, string task)
    {
        var site = Sites.GetValueOrDefault(state);
        var path = "/machine/states/" + state;
        bool suspended = site is { Resolve: false, Kind: null };
        if (site?.Resolve == true && policy.Assignments.Any(x => !edges.ContainsKey(x.Name))
            || site != null && policy.Actions.Any(x => !edges.ContainsKey(x.Value))
            || suspended && (!edges.ContainsKey("transferApplied") || !edges.ContainsKey("transferSuperseded"))
            || _clockTargets.Any(x => _edges[x.Value][x.Key] == state) && !edges.ContainsKey("transferDeferred")
            || edges.Count == 0)
        {
            Error(path, "missing-outcome", "Map the complete set of assignment, transfer and decision outcomes.");
        }
        foreach (var (name, destination) in edges)
        {
            var source = Sources[(state, name)];
            if (!_edges.TryGetValue(destination, out var next))
            {
                Error(source, "unknown-state", "Use an existing destination.");
                continue;
            }
            var target = Sites.GetValueOrDefault(destination);
            var assignment = policy.Assignments.FirstOrDefault(x => x.Name == name);
            var decision = policy.Actions.FirstOrDefault(x => x.Value == name);
            var incoming = policy.Inbound.FirstOrDefault(x => x.State == state && x.Name == name);
            if (assignment != null && site?.Resolve == true && target?.Kind != null && target.Kind != assignment.Value)
            {
                var declared = Text(graph.GetProperty(destination).GetProperty("task"), "assignment");
                Error($"/machine/tasks/{task}/assignments/{declared}/type", "target-mismatch",
                    "Match the target type of the approved routing outcome.");
                continue;
            }
            var transfer = name is "transferApplied" or "transferSuperseded" or "transferDeferred";
            var timer = _clockTargets.GetValueOrDefault(name) == state;
            var roles = (assignment != null ? 1 : 0) + (decision != null ? 1 : 0) + (incoming != null ? 1 : 0)
                + (transfer ? 1 : 0) + (timer ? 1 : 0);
            if (roles != 1
                || assignment != null && (site?.Resolve != true || target?.Kind != assignment.Value)
                || decision != null && (site == null || target != null || (decision.Name == "return") != (next.Count > 0))
                || incoming?.Kind == FactKind.Reassignment && (site == null || target?.Resolve != true)
                || incoming?.Kind == FactKind.Cancellation && next.Count != 0
                || incoming?.Kind == FactKind.External && (site != null || target?.Resolve != true)
                || transfer && (!suspended || name == "transferApplied" && target?.Kind != "CandidatePool"
                    || name == "transferSuperseded" && target?.Resolve != true
                    || name == "transferDeferred" && (state == destination || target is not { Resolve: false, Kind: null })))
            {
                Error(source, "invalid-transition", "Provide exactly one trusted authority and a matching destination.");
            }
        }
    }

    private static bool Matches(JsonElement map, string key, CapabilityRef reference) =>
        map.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
        && value.GetString() == FormattableString.Invariant($"{reference.Id}@{reference.Version}");

    private static string Text(JsonElement node, string key) => node.GetProperty(key).GetString()!;
}

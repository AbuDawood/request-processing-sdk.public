namespace RequestProcessing.Core.Workflow.Capabilities;

/// <summary>Checks all enabled slots against an independent host policy and exact deployment.</summary>
/// <param name="registry">Trusted host registry containing the installed service versions.</param>
public sealed class BindingValidator(ServiceRegistry registry)
{
    /// <summary>Validates the full selection before probing the caller's scope. Does not activate a release.</summary>
    /// <param name="services">Short-lived caller-owned validation scope from the same host.</param>
    /// <param name="plan">Host policy, machine requirements and proposed links.</param>
    /// <returns>A frozen manifest only if every link is compatible, permitted and available.</returns>
    public HostManifest Validate(IServiceProvider services, BindingPlan plan)
    {
        var manifest = Check(plan);
        registry.VerifyHost(services);
        foreach (var slot in manifest.Slots.Keys.Order(StringComparer.Ordinal))
        {
            registry.Find(manifest.Slots[slot]).Locate(services);
        }
        return manifest;
    }

    /// <summary>Checks one parameterless entry against its approved profile and installed publication metadata.</summary>
    /// <param name="plan">Exact route, selection, typed requirements and proposed link.</param>
    /// <returns>The checked portable manifest without a service lookup or invocation.</returns>
    /// <exception cref="BindingFailure">The host lacks the exact reviewed entry or the link is incompatible.</exception>
    public HostManifest ValidateEntry(BindingPlan plan)
    {
        var manifest = Check(plan);
        if (manifest.Slots.Count != 1)
        {
            throw new BindingFailure("slot-count", "/slots");
        }
        var link = manifest.Slots.Values.Single();
        if (link.Parameters.Count != 0)
        {
            throw new BindingFailure("policy-violation", "/slots/" + link.Slot + "/parameters");
        }
        // A callable registration may carry a supplied digest without the declaration that produced it.
        if (registry.Find(link).Entry?.Slot != link.Slot)
        {
            throw new BindingFailure("missing-entry-binding", "/slots/" + link.Slot);
        }
        return manifest;
    }

    /// <summary>Rebuilds portable metadata from the trusted declarations without constructing services.</summary>
    /// <param name="plan">Candidate or retained selection.</param>
    /// <returns>The complete compatible manifest before the caller's DI availability check.</returns>
    internal HostManifest Check(BindingPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Selection.Route.Scope != registry.Scope || plan.Profile.Route != plan.Selection.Route
            || plan.Selection.Profile != plan.Profile.Reference)
        {
            throw new BindingFailure("policy-violation", "/profile");
        }
        bool publicationOnly = false;
        foreach (var (slot, contract) in plan.Required.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            if (!plan.Links.TryGetValue(slot, out var link))
            {
                throw new BindingFailure("missing-binding", "/slots/" + slot);
            }
            var binding = registry.Find(link);
            publicationOnly |= binding.Entry is not null;
            if (!contract.Matches(binding.Contract))
            {
                throw new BindingFailure("contract-mismatch", "/slots/" + slot);
            }
            if (!plan.Profile.Approvals.TryGetValue(slot, out var approval)
                || !contract.Matches(approval.Contract) || link.Binding != approval.Allowed.Binding
                || !SameParameters(link, approval.Allowed))
            {
                throw new BindingFailure("policy-violation", "/slots/" + slot);
            }
        }
        if (plan.Links.Count != plan.Required.Count || plan.Profile.Approvals.Count != plan.Required.Count)
        {
            throw new BindingFailure("unexpected-slot", "/slots");
        }
        // Only an isolated, single-entry declaration has an inert manifest. Never mix in callable slots.
        if (publicationOnly && plan.Links.Count != 1)
        {
            throw new BindingFailure("slot-count", "/slots");
        }
        return new HostManifest(plan, publicationOnly);
    }

    private static bool SameParameters(SlotLink link, SlotLink approved) =>
        link.Parameters.Count == approved.Parameters.Count
        && approved.Parameters.All(p => link.Parameters.TryGetValue(p.Key, out var value) && p.Value == value);
}

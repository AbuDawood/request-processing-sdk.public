using Microsoft.Extensions.DependencyInjection;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Translation;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>Opens a new in-memory Workflow Core host for each synthetic task scenario.</summary>
public static class WorkflowCoreTaskSimulator
{
    /// <summary>Computes the pins without registration or execution.</summary>
    /// <param name="plan">Validated graph and authority policy.</param>
    /// <returns>Independent comparison values for the scenario.</returns>
    public static TaskPins Preview(TaskSimulationPlan plan)
    {
        var evidence = NativeDefinitionBuilder.Build(plan).Evidence;
        return new TaskPins(plan.Digest, plan.Manifest.Reference, plan.Policy.Digest, evidence.DefinitionId, evidence.DefinitionVersion);
    }

    /// <summary>Validates the private scripts and starts a single native instance.</summary>
    /// <param name="plan">Approved graph.</param>
    /// <param name="scenario">Synthetic services and inputs.</param>
    /// <param name="timeout">Per-checkpoint observation budget.</param>
    /// <param name="token">Cancellation before or during initial observation.</param>
    /// <returns>Disposable session at its first observed checkpoint.</returns>
    public static async Task<HumanTaskSession> OpenAsync(TaskSimulationPlan plan, TaskScenario scenario,
        TimeSpan? timeout = null, CancellationToken token = default)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(5);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, TimeSpan.FromMilliseconds(uint.MaxValue - 1));
        if (Preview(plan) != scenario.Expected || scenario.OwnerRevision <= 0 || string.IsNullOrWhiteSpace(scenario.Subject)
            || scenario.Scripts.IsDefaultOrEmpty || scenario.Access.IsDefault || scenario.Answers.IsDefault
            || scenario.Decisions.IsDefault || scenario.Facts.IsDefault
            || scenario.Scripts.Any(x => x?.Contract == null || x.Producer == null)
            || scenario.Answers.Any(x => x?.Assignment == null || string.IsNullOrWhiteSpace(x.Outcome))
            || scenario.Facts.Any(x => x?.Producer == null) || scenario.Decisions.Any(x => x == null)
            || scenario.Access.Any(snapshot => !snapshot.IsDefault && snapshot.Any(x => x == null)))
        {
            throw new BindingFailure("invalid-scenario", "/task");
        }
        var registry = new ServiceRegistry(plan.Manifest.Reference.Scope, scenario.Scripts.Select(s => s.Contract.Mode == "interactive"
            ? ServiceBinding.For<ScriptedTaskOwner>(s.Producer, s.Contract)
            : ServiceBinding.For<ScriptedTaskAuthority>(s.Producer, s.Contract)));
        plan.Verify(registry);
        var ledger = new OwnerLedger(scenario, plan);
        var native = await WorkflowCoreSession.OpenTaskAsync(NativeDefinitionBuilder.Build(plan), limit, services =>
        {
            services.AddSingleton(registry);
            services.AddSingleton(plan);
            services.AddSingleton(scenario);
            services.AddSingleton(ledger);
            services.AddScoped<ScriptedTaskAuthority>();
            services.AddScoped<ScriptedTaskOwner>();
        }, scenario.MissingSubscription, token);
        try
        {
            var session = new HumanTaskSession(native, plan, scenario, registry, ledger);
            await session.EnterAsync(token);
            return session;
        }
        catch
        {
            await native.DisposeAsync();
            throw;
        }
    }
}

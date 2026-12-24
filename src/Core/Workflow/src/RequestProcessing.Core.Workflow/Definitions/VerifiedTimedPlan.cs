using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Definitions;

/// <summary>Checks a timed task against one independent host registration and its admission authorities.</summary>
public sealed class VerifiedTimedPlan
{
    private readonly ServiceRegistry _registry;

    private VerifiedTimedPlan(TaskSimulationPlan task, ServiceRegistry registry, string owner, string producer,
        DeploymentPin? deployment)
    {
        Task = task;
        _registry = registry;
        Owner = owner;
        Producer = producer;
        Deployment = deployment;
    }

    /// <summary>Gets the immutable task rules, selected bindings and pinned timing dependencies.</summary>
    public TaskSimulationPlan Task
    {
        get;
    }

    /// <summary>Gets the expanded graph for start verification and native translation.</summary>
    public WorkflowPlan Graph => Task.Graph;

    /// <summary>Gets the exact service selection for this release.</summary>
    public HostManifest Manifest => Task.Manifest;

    /// <summary>Gets the only case owner authorized for this installation.</summary>
    public string Owner
    {
        get;
    }

    /// <summary>Gets the only producer authorized to admit new work under the selected route.</summary>
    public string Producer
    {
        get;
    }

    /// <summary>Gets the historical executable after installation, or null while preparing publication.</summary>
    public DeploymentPin? Deployment
    {
        get;
    }

    /// <summary>Verifies the selected timed profile against the independently supplied service metadata.</summary>
    /// <param name="task">Validated release including explicit timing policy.</param>
    /// <param name="registry">Installed service metadata, retained for later source checks.</param>
    /// <param name="owner">Trusted case owner.</param>
    /// <param name="producer">Trusted admission producer.</param>
    /// <returns>A checked plan for publication and executable preparation.</returns>
    public static VerifiedTimedPlan Prepare(TaskSimulationPlan task, ServiceRegistry registry, string owner, string producer)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(registry);
        task.Verify(registry);
        if (task.Policy.Timing == null || task.Graph.ReleaseId != task.Manifest.Target.Id ||
            task.Graph.ReleaseVersion != task.Manifest.Target.Version || task.Graph.Digest != task.Digest ||
            task.Graph.States[task.Graph.Start].IsTerminal)
        {
            throw new ReleaseFailure("unsupported-reader");
        }
        ReleaseScope.Coordinate(task.Graph.MachineId);
        return new(task, registry, ReleaseScope.Coordinate(owner), ReleaseScope.Coordinate(producer), null);
    }

    /// <summary>Installs one executable for this exact release and host selection.</summary>
    /// <param name="pin">Deployment derived independently by the selected provider.</param>
    /// <returns>An immutable installation for activation and recovery.</returns>
    public VerifiedTimedPlan WithDeployment(DeploymentPin pin)
    {
        ArgumentNullException.ThrowIfNull(pin);
        pin.Validate();
        if (pin.Target != Manifest.Target || pin.Manifest != Manifest.Reference || pin.ReleaseDigest != Graph.Digest ||
            Deployment != null && Deployment != pin)
        {
            throw new ReleaseFailure("deployment-mismatch");
        }
        return new(Task, _registry, Owner, Producer, pin);
    }

    /// <summary>Recompiles the original source under the retained policy and verifies every stored artifact field.</summary>
    /// <param name="artifact">Stored publication and provenance for this release.</param>
    /// <returns>The restored graph with the original independent deployment pin.</returns>
    public VerifiedTimedPlan Verify(ReleaseArtifact artifact)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        if (artifact.Reader != 3)
        {
            throw new ReleaseFailure("unsupported-reader");
        }
        if (artifact.Scope != Manifest.Route.Scope || artifact.Key != Manifest.Target || artifact.Digest != Graph.Digest ||
            artifact.Source == null || artifact.Format is not ("yaml" or "json") || artifact.AtUtc.Offset != TimeSpan.Zero ||
            string.IsNullOrWhiteSpace(artifact.Publisher) || string.IsNullOrWhiteSpace(artifact.Reason) ||
            TaskSimulationPlan.Prepare(artifact.Source, artifact.Format, Task.Bindings, Task.Policy, _registry,
                out var task).Count != 0 || task == null)
        {
            throw new ReleaseFailure("corrupt-artifact");
        }
        var restored = Prepare(task, _registry, Owner, Producer);
        if (artifact != TimedPublication.Create(restored, artifact.Publisher, artifact.Reason, artifact.AtUtc))
        {
            throw new ReleaseFailure("corrupt-artifact");
        }
        return Deployment == null ? restored : restored.WithDeployment(Deployment);
    }
}

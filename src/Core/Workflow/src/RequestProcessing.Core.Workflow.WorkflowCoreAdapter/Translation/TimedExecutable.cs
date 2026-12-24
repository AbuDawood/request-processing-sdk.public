using System.Security.Cryptography;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Translation;

/// <summary>Installs a fixed signal graph under an executable identity unique to the timed task profile.</summary>
internal sealed class TimedExecutable
{
    private readonly SimulationEvidence _evidence;
    private readonly byte[] _artifact;

    /// <summary>Builds and checks the executable from the trusted installation independently of storage.</summary>
    /// <param name="plan">Verified release and host authorities.</param>
    internal TimedExecutable(VerifiedTimedPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        (Definition, _evidence) = NativeDefinitionBuilder.Build(plan);
        _artifact = JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "workflow-core-timed/1",
            compiler = typeof(WorkflowCompiler).Module.ModuleVersionId,
            adapter = typeof(TimedExecutable).Module.ModuleVersionId,
            engine = typeof(WorkflowDefinition).Module.ModuleVersionId,
            manifest = plan.Manifest.Reference,
            policy = plan.Task.Policy.Digest,
            plan.Owner,
            plan.Producer,
            _evidence.ReleaseId,
            _evidence.ReleaseVersion,
            _evidence.ReleaseDigest,
            _evidence.DefinitionId,
            _evidence.DefinitionVersion,
            steps = _evidence.StateSteps.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray()
        });
        var executable = new ExecutableRef(_evidence.DefinitionId, _evidence.DefinitionVersion,
            Convert.ToHexStringLower(SHA256.HashData(_artifact)));
        Deployment = new DeploymentPin(plan.Manifest.Target, plan.Graph.Digest, plan.Manifest.Reference,
            "workflow-core", 1, executable);
        if (plan.Deployment is { } installed && installed != Deployment)
        {
            throw new ReleaseFailure("executable-mismatch");
        }
    }

    /// <summary>Gets the deployment independently derived for this installation.</summary>
    internal DeploymentPin Deployment
    {
        get;
    }

    /// <summary>Gets the private definition for the current exclusive host session.</summary>
    internal WorkflowDefinition Definition
    {
        get;
    }

    /// <summary>Registers the translation and binds observation to this allocation and exact graph.</summary>
    /// <param name="host">Fresh exclusive provider host.</param>
    /// <param name="store">Verified native store.</param>
    /// <returns>The provider start and committed milestone verifier.</returns>
    internal WorkflowCoreStart Register(IWorkflowHost host, SqlWorkflowStore store)
    {
        host.Registry.RegisterWorkflow(Definition);
        return new WorkflowCoreStart(host, store.Database, Definition, _evidence, _artifact,
            Deployment, store.FindAsync, SqlWorkflowStore.IsDeadlock, uniqueWait: true);
    }
}

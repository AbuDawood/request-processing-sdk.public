using System.Security.Cryptography;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Translation;

/// <summary>Builds the native definition and the exact installation evidence used by both provider ports.</summary>
internal sealed class EntryExecutable
{
    private readonly SimulationEvidence _evidence;
    private readonly byte[] _artifact;

    /// <summary>Derives the deployment independently of any deployment selected by the caller.</summary>
    /// <param name="plan">Verified source, registered operation and historical installation.</param>
    internal EntryExecutable(VerifiedEntryPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        (Definition, _evidence) = NativeDefinitionBuilder.Build(plan);
        _artifact = JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "workflow-core-entry/1",
            compiler = typeof(WorkflowCompiler).Module.ModuleVersionId,
            adapter = typeof(EntryExecutable).Module.ModuleVersionId,
            engine = typeof(WorkflowDefinition).Module.ModuleVersionId,
            manifest = plan.Manifest.Reference,
            descriptor = plan.Descriptor.Reference,
            plan.Descriptor.Policy,
            plan.Profile.DispatchUnit,
            plan.Profile.ResultUnit,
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
        if (plan.Profile.Deployment is { } installed && installed != Deployment)
        {
            throw new ReleaseFailure("executable-mismatch");
        }
    }

    /// <summary>Identifies the release, provider and executable needed during historical restoration.</summary>
    internal DeploymentPin Deployment
    {
        get;
    }

    /// <summary>Supplies the private definition for a single supervised host lifetime.</summary>
    internal WorkflowDefinition Definition
    {
        get;
    }

    /// <summary>Registers this translation and checks the definition retained by the host.</summary>
    /// <param name="host">Fresh host with trusted native SQL persistence.</param>
    /// <param name="store">Exclusive session for scoped identity lookups.</param>
    /// <returns>The verifier for creation and observation on this host.</returns>
    internal WorkflowCoreStart Register(IWorkflowHost host, SqlWorkflowStore store)
    {
        host.Registry.RegisterWorkflow(Definition);
        return new WorkflowCoreStart(host, store.Database, Definition, _evidence, _artifact,
            Deployment, store.FindAsync, SqlWorkflowStore.IsDeadlock);
    }
}

using System.Security.Cryptography;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Translation;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>Checks one installed article graph and translates its initial committed wait into portable evidence.</summary>
internal sealed class WorkflowCoreStart
{
    private readonly IWorkflowHost _host;
    private readonly string _allocation;
    private readonly WorkflowDefinition _definition;
    private readonly DeploymentPin _deployment;
    private readonly Func<string, Task<string[]>> _matches;
    private readonly bool _uniqueWait;
    private readonly Func<Exception, bool> _isDeadlock;

    /// <summary>Requires the exact installed translation and registration before creation or observation.</summary>
    /// <param name="host">Private native host for the approved allocation.</param>
    /// <param name="allocation">Stable private identity of the provider store.</param>
    /// <param name="definition">Native graph built from the installed release.</param>
    /// <param name="evidence">Release and definition identities from that translation.</param>
    /// <param name="artifact">Installed artifact including binary provenance and step mapping.</param>
    /// <param name="deployment">Historical deployment authorized by the catalog.</param>
    /// <param name="matches">Lookup of at most two instances by reference in this provider store.</param>
    /// <param name="isDeadlock">Provider-specific deadlock classification for checkpoint reads only.</param>
    /// <param name="uniqueWait">Require a unique open subscription on the initial signal wait.</param>
    internal WorkflowCoreStart(IWorkflowHost host, string allocation, WorkflowDefinition definition,
        SimulationEvidence evidence, byte[] artifact, DeploymentPin deployment, Func<string, Task<string[]>> matches,
        Func<Exception, bool> isDeadlock, bool uniqueWait = false)
    {
        var executable = deployment.Executable;
        if (deployment.Provider != "workflow-core" || deployment.ProviderVersion != 1 ||
            deployment.Target != new ReleaseKey(evidence.ReleaseId, evidence.ReleaseVersion) ||
            deployment.ReleaseDigest != evidence.ReleaseDigest || executable.Id != evidence.DefinitionId ||
            executable.Version != evidence.DefinitionVersion || executable.Digest != Digest(artifact) ||
            definition.Id != executable.Id || definition.Version != NativeDefinitionVersion.Parse(executable.Version) ||
            host.Registry.GetDefinition(definition.Id, definition.Version) != definition)
        {
            throw new ReleaseFailure("executable-mismatch");
        }
        _host = host;
        _allocation = allocation;
        _definition = definition;
        _deployment = deployment;
        _matches = matches;
        _isDeadlock = isDeadlock;
        _uniqueWait = uniqueWait;
    }

    /// <summary>Submits the one authorized creation and waits for evidence of its first committed visit.</summary>
    /// <param name="reference">Stable scoped reference retained before this call.</param>
    /// <returns>Completion only after verifying the original instance and its open subscription.</returns>
    internal async Task StartAsync(string reference)
    {
        if (await FindAsync(reference) is not null)
        {
            throw new ReleaseFailure("previous-start");
        }
        var id = await _host.StartWorkflow(_definition.Id, _definition.Version, new object(), reference);
        if (await ObserveAsync(reference, id) is null)
        {
            throw new ReleaseFailure("start-uncertain");
        }
    }

    /// <summary>Recovers a unique committed initial wait without starting the host or advancing an instance.</summary>
    /// <param name="reference">Original scoped reference, independent of the worker and lease.</param>
    /// <param name="expected">Private creation result when observing in the original process.</param>
    /// <returns>Opaque visit evidence, or null when a committed checkpoint is unavailable.</returns>
    internal async Task<StartConfirmation?> ObserveAsync(string reference, string? expected = null)
    {
        var id = await FindAsync(reference, expected);
        if (id is null)
        {
            return null;
        }
        var reader = Reader(id, reference);
        var chain = await reader.ObserveAsync(_host.PersistenceStore, 1, TimeSpan.FromSeconds(20),
            _uniqueWait ? (key, ct) => CommittedMilestoneReader.UniqueWaitAsync(_host.PersistenceStore,
                CommittedMilestoneReader.EventFor(_definition), key, ct) : null);
        if (chain is null)
        {
            return null;
        }
        if (chain.Facts is not [{ Kind: "entry", Position: 1 } first] ||
            chain.Subscription is null || chain.Completed is not null || await FindAsync(reference, id) != id)
        {
            throw new ReleaseFailure("conflicting-start");
        }
        var visit = Visit(reference, first);
        var digest = Digest(JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "workflow-core-start/1",
            deployment = _deployment,
            reference,
            visit,
            first.State,
            chain.Subscription
        }));
        return new(reference, first.State, visit, digest);
    }

    /// <summary>Projects an exact committed entry using the original public start visit encoding.</summary>
    /// <param name="reference">Stable scoped provider reference.</param>
    /// <param name="entry">Verified native entry occurrence.</param>
    /// <returns>Opaque public identity independent of the current worker.</returns>
    internal static string Visit(string reference, CommittedMilestone entry) =>
        Digest(JsonSerializer.SerializeToUtf8Bytes(new
        {
            reference,
            entry.Identity
        }));

    /// <summary>Creates a read-only observer bound to the checked graph and store.</summary>
    /// <param name="id">Private instance found by scoped reference.</param>
    /// <param name="reference">Original authorized reference.</param>
    /// <returns>A fresh reader with the same bounded deadlock policy.</returns>
    internal CommittedMilestoneReader Reader(string id, string reference) =>
        new(_definition, _allocation, id, reference, _isDeadlock);

    /// <summary>Resolves a unique instance and checks for changes since a prior observation.</summary>
    /// <param name="reference">Stable authorized reference.</param>
    /// <param name="expected">Prior instance, if already known.</param>
    /// <returns>Exact private identifier or null on absence.</returns>
    internal async Task<string?> FindAsync(string reference, string? expected = null)
    {
        if (reference.Length != 32 || !reference.All(char.IsAsciiHexDigitLower))
        {
            throw new ReleaseFailure("invalid-reference");
        }
        return Resolve(await _matches(reference), expected);
    }

    /// <summary>Refuses ambiguous, malformed or conflicting provider identities without selecting a winner.</summary>
    /// <param name="matches">Scoped reference lookup results.</param>
    /// <param name="expected">Exact instance expected after a creation or a previous read.</param>
    /// <returns>The unique provider identifier, or null for an absent reference.</returns>
    internal static string? Resolve(string[] matches, string? expected = null) => matches switch
    {
        [] => null,
        [var id] when Guid.TryParse(id, out var value) && value != Guid.Empty && (expected is null || expected == id) => id,
        _ => throw new ReleaseFailure("conflicting-start")
    };

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Definitions;

namespace RequestProcessing.Core.Workflow.Releases;

/// <summary>Carries the original source and a versioned description of its linked graph across a storage boundary.</summary>
/// <param name="Scope">Catalog that owns both identities.</param>
/// <param name="Key">Immutable release revision.</param>
/// <param name="Digest">Compiler's release identity.</param>
/// <param name="MachineId">Machine family.</param>
/// <param name="MachineVersion">Positive revision of that machine.</param>
/// <param name="MachineDigest">Digest of the referenced machine revision.</param>
/// <param name="Reader">Encoding version for the linked plan.</param>
/// <param name="Graph">Reader 1 stores a service-free graph. Reader 2 retains the entry graph and its portable dependencies.</param>
/// <param name="Source">Exact submitted text.</param>
/// <param name="Format">Original syntax.</param>
/// <param name="SourceDigest">Integrity check of the original UTF-8 text.</param>
/// <param name="Publisher">Trusted publisher identity.</param>
/// <param name="Reason">Reason for first publication.</param>
/// <param name="AtUtc">First publication time.</param>
public sealed record ReleaseArtifact(ReleaseScope Scope, ReleaseKey Key, string Digest,
    string MachineId, int MachineVersion, string MachineDigest, int Reader, string Graph,
    string Source, string Format, string SourceDigest, string Publisher, string Reason, DateTimeOffset AtUtc)
{
    /// <summary>Captures the service-free plan without changing compiler identity.</summary>
    /// <param name="scope">Trusted publication scope.</param>
    /// <param name="plan">Validated compiler output.</param>
    /// <param name="source">Exact first submission.</param>
    /// <param name="format">Submitted syntax.</param>
    /// <param name="publisher">Authenticated actor.</param>
    /// <param name="reason">Publication reason.</param>
    /// <param name="atUtc">Publication time in UTC.</param>
    /// <returns>Version one of the durable representation.</returns>
    internal static ReleaseArtifact Create(ReleaseScope scope, WorkflowPlan plan, string source,
        string format, string publisher, string reason, DateTimeOffset atUtc)
    {
        var graph = JsonSerializer.Serialize(new
        {
            language = "workflow/1",
            dependencies = new
            {
            },
            plan.ReleaseId,
            plan.ReleaseVersion,
            plan.MachineId,
            plan.MachineVersion,
            plan.Start,
            states = plan.States.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new
            {
                name = p.Key,
                edges = p.Value.Transitions.OrderBy(edge => edge.Key, StringComparer.Ordinal)
            })
        });
        var checksum = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
        return new(scope, new(plan.ReleaseId, plan.ReleaseVersion), plan.Digest, plan.MachineId,
            plan.MachineVersion, plan.MachineDigest, 1, graph, source, format, checksum, publisher, reason, atUtc);
    }

    /// <summary>Checks a stored artifact without resolving a route or interpreting stored type names.</summary>
    /// <param name="compiler">Compiler implementing the pinned language.</param>
    /// <param name="scope">Requested catalog.</param>
    /// <param name="key">Requested release.</param>
    /// <returns>The verified publication and reconstructed immutable plan.</returns>
    internal VerifiedRelease Verify(WorkflowCompiler compiler, ReleaseScope scope, ReleaseKey key)
    {
        if (Reader != 1)
        {
            throw new ReleaseFailure("unsupported-reader");
        }
        if (Key != key || Scope != scope || Format is not ("yaml" or "json") || Source is null ||
            string.IsNullOrWhiteSpace(Publisher) || string.IsNullOrWhiteSpace(Reason) || AtUtc.Offset != TimeSpan.Zero ||
            compiler.Compile(Source, Format).Plan is not { } plan ||
            this != Create(scope, plan, Source, Format, Publisher, Reason, AtUtc))
        {
            throw new ReleaseFailure("corrupt-artifact");
        }
        return new(this, plan);
    }
}

/// <summary>Combines verified storage data with the freshly linked plan.</summary>
/// <param name="Artifact">Original immutable publication.</param>
/// <param name="Plan">Validated executable graph.</param>
public sealed record VerifiedRelease(ReleaseArtifact Artifact, WorkflowPlan Plan);

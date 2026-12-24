using RequestProcessing.Core.Workflow.Definitions;

namespace RequestProcessing.Core.Workflow.Releases;

/// <summary>Identifies an exact release within the catalog's environment and namespace.</summary>
/// <param name="Id">Case-sensitive release family name.</param>
/// <param name="Version">Positive revision within that family.</param>
public sealed record ReleaseKey(string Id, int Version);

/// <summary>Retains the first accepted source and immutable plan for an exact release.</summary>
public sealed class PublishedRelease
{
    /// <summary>Captures the original source and the plan compiled from it.</summary>
    /// <param name="plan">Validated graph shared by all admissions of this release.</param>
    /// <param name="source">First accepted document, including original formatting.</param>
    /// <param name="format">Syntax used by that document.</param>
    internal PublishedRelease(WorkflowPlan plan, string source, string format)
    {
        Key = new ReleaseKey(plan.ReleaseId, plan.ReleaseVersion);
        Plan = plan;
        Source = source;
        Format = format;
    }

    /// <summary>Identifies the immutable release in its publication scope.</summary>
    public ReleaseKey Key
    {
        get;
    }

    /// <summary>Provides the validated plan and its release and machine digests.</summary>
    public WorkflowPlan Plan
    {
        get;
    }

    /// <summary>Preserves the exact text first accepted for this key.</summary>
    public string Source
    {
        get;
    }

    /// <summary>Identifies the syntax of the retained source as json or yaml.</summary>
    public string Format
    {
        get;
    }
}

/// <summary>Reports an accepted publication or the reason a submission was rejected.</summary>
public sealed class PublicationResult
{
    /// <summary>Reports a newly published or previously accepted release.</summary>
    /// <param name="release">Original immutable publication for the submitted content.</param>
    internal PublicationResult(PublishedRelease release)
    {
        Release = release;
        Diagnostics = Array.Empty<WorkflowDiagnostic>();
    }

    /// <summary>Reports a rejected submission without exposing a partial publication.</summary>
    /// <param name="diagnostics">Validation or identity conflicts the author must resolve.</param>
    internal PublicationResult(IReadOnlyList<WorkflowDiagnostic> diagnostics)
    {
        Diagnostics = diagnostics;
    }

    /// <summary>Provides the accepted release, or null on rejection.</summary>
    public PublishedRelease? Release
    {
        get;
    }

    /// <summary>Describes the rejection, or is empty for a successful publication.</summary>
    public IReadOnlyList<WorkflowDiagnostic> Diagnostics
    {
        get;
    }
}

/// <summary>Publishes immutable machine and release revisions within one in-memory rehearsal scope.</summary>
public sealed class ReleaseCatalog
{
    private readonly WorkflowCompiler compiler;
    private readonly Lock gate = new();
    private readonly Dictionary<ReleaseKey, PublishedRelease> releases = new();
    private readonly Dictionary<(string Id, int Version), string> machineDigests = new();

    /// <summary>Creates an empty catalog isolated from other rehearsal scopes.</summary>
    /// <param name="compiler">Compiler enforcing the supported workflow profile before publication.</param>
    public ReleaseCatalog(WorkflowCompiler compiler)
    {
        ArgumentNullException.ThrowIfNull(compiler);
        this.compiler = compiler;
    }

    /// <summary>Publishes both identities atomically without activating the release on any route.</summary>
    /// <param name="source">One complete authored document, retained as submitted on first acceptance.</param>
    /// <param name="format">Source syntax, either <c>json</c> or <c>yaml</c>.</param>
    /// <returns>The original publication on an equivalent retry, or diagnostics on invalid or conflicting content.</returns>
    /// <exception cref="ArgumentNullException">Source or format is null.</exception>
    public PublicationResult Publish(string source, string format)
    {
        var compilation = compiler.Compile(source, format);
        if (compilation.Plan is not { } plan)
        {
            return new PublicationResult(compilation.Diagnostics);
        }

        var candidate = new PublishedRelease(plan, source, format);
        var machine = (plan.MachineId, plan.MachineVersion);
        PublishedRelease? existing;
        lock (gate)
        {
            if (releases.TryGetValue(candidate.Key, out existing))
            {
                if (existing.Plan.Digest == plan.Digest)
                {
                    return new PublicationResult(existing);
                }
            }
            else if (!machineDigests.TryGetValue(machine, out var digest) || digest == plan.MachineDigest)
            {
                machineDigests.TryAdd(machine, plan.MachineDigest);
                releases.Add(candidate.Key, candidate);
                return new PublicationResult(candidate);
            }
        }

        // Only a conflict needs the rejected source's locations. Recover them outside the lock.
        var reader = new WorkflowDocumentReader();
        reader.Read(source, format);
        var conflict = existing != null
            ? reader.Error("release-conflict", "/releases/0/version", "This release revision already identifies different content.",
                "Use a fresh release revision or submit the original content.")
            : reader.Error("machine-conflict", "/machine/version", "This machine revision already identifies a different graph.",
                "Use a fresh machine revision and update the release reference.");
        return new PublicationResult(Array.AsReadOnly(new[] { conflict.Diagnostic }));
    }

    /// <summary>Resolves a published key without changing any route.</summary>
    /// <param name="key">Exact release sought in this scope.</param>
    /// <returns>The publication retained for the lifetime of the catalog.</returns>
    /// <exception cref="InvalidOperationException">No release with this key has been published here.</exception>
    internal PublishedRelease Resolve(ReleaseKey key)
    {
        lock (gate)
        {
            return releases.TryGetValue(key, out var release)
                ? release
                : throw new InvalidOperationException("The requested release has not been published in this scope.");
        }
    }
}

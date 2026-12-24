using System.Collections.Frozen;
using RequestProcessing.Core.Workflow.Data;

namespace RequestProcessing.Core.Workflow.Capabilities;

/// <summary>Rejects an invalid binding without exposing caller values, service types or provider exceptions.</summary>
/// <param name="code">Stable reason for refusal.</param>
/// <param name="path">Metadata location using only known names.</param>
public sealed class BindingFailure(string code, string path) : Exception($"{code} at {path}")
{
    /// <summary>Identifies the reason independently of display text.</summary>
    public string Code { get; } = code;

    /// <summary>Locates the failed check without copying untrusted values.</summary>
    public string Path { get; } = path;
}

/// <summary>Identifies immutable capability metadata by exact revision and lowercase SHA-256.</summary>
public sealed record CapabilityRef
{
    /// <summary>Validates the complete identity, with no version ranges or implicit normalization.</summary>
    /// <param name="id">Case-sensitive workflow name.</param>
    /// <param name="version">Exact positive revision up to 999999999.</param>
    /// <param name="digest">Lowercase SHA-256 of the trusted descriptor.</param>
    public CapabilityRef(string id, int version, string digest)
    {
        Id = Name(id);
        Version = Revision(version);
        Digest = digest is { Length: 64 } && digest.All(char.IsAsciiHexDigitLower)
            ? digest : throw new BindingFailure("invalid-digest", "/digest");
    }

    /// <summary>Names the descriptor within its kind and scope.</summary>
    public string Id
    {
        get;
    }

    /// <summary>Distinguishes revisions of the named descriptor.</summary>
    public int Version
    {
        get;
    }

    /// <summary>Detects descriptor drift under an unchanged key.</summary>
    public string Digest
    {
        get;
    }

    /// <summary>Enforces the complete workflow name syntax.</summary>
    /// <param name="value">Untrusted candidate name.</param>
    /// <returns>The unmodified, valid name.</returns>
    internal static string Name(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 80 || !char.IsAsciiLetter(value[0])
            || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
        {
            throw new BindingFailure("invalid-name", "/name");
        }
        return value;
    }

    /// <summary>Refuses missing or out-of-range revisions.</summary>
    /// <param name="value">Candidate exact revision.</param>
    /// <returns>The validated revision.</returns>
    internal static int Revision(int value) => value is >= 1 and <= 999999999
        ? value : throw new BindingFailure("invalid-version", "/version");

    /// <summary>Copies a complete name map without silently overwriting duplicate entries.</summary>
    /// <typeparam name="T">Immutable metadata value.</typeparam>
    /// <param name="items">Entries supplied by the caller.</param>
    /// <param name="path">Trusted collection location.</param>
    /// <returns>A frozen, ordinal index.</returns>
    internal static FrozenDictionary<string, T> Index<T>(IEnumerable<KeyValuePair<string, T>> items,
        string path) where T : class
    {
        var map = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var (name, item) in items ?? throw new BindingFailure("missing-metadata", path))
        {
            if (item is null || !map.TryAdd(Name(name), item))
            {
                throw new BindingFailure("invalid-entry", path);
            }
        }
        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }
}

/// <summary>Describes a portable operation and its trusted local typed input and named result bindings.</summary>
public sealed class ServiceContract
{
    /// <summary>Validates each schema role and fingerprints the exact operation shape.</summary>
    /// <param name="id">Operation contract name, independent of the service name.</param>
    /// <param name="version">Exact contract revision.</param>
    /// <param name="mode">One of entry, authorize, interactive or background.</param>
    /// <param name="input">Typed argument schema for this operation.</param>
    /// <param name="outcomes">Complete set of named result schemas.</param>
    public ServiceContract(string id, int version, string mode, WorkflowDataContract input,
        IEnumerable<KeyValuePair<string, WorkflowDataContract>> outcomes)
    {
        if (mode is not ("entry" or "authorize" or "interactive" or "background")
            || input?.Role != WorkflowDataRole.OperationInput)
        {
            throw new BindingFailure("contract-mismatch", "/contract");
        }
        Mode = mode;
        Input = input;
        Outcomes = CapabilityRef.Index(outcomes, "/outcomes");
        if (Outcomes.Values.Any(s => s.Role != WorkflowDataRole.OperationResult))
        {
            throw new BindingFailure("contract-mismatch", "/outcomes");
        }
        Reference = ManifestEncoding.Contract(CapabilityRef.Name(id), CapabilityRef.Revision(version), this);
    }

    /// <summary>Identifies the complete portable operation definition.</summary>
    public CapabilityRef Reference
    {
        get;
    }

    /// <summary>Restricts how the operation may be used.</summary>
    public string Mode
    {
        get;
    }

    /// <summary>Identifies the declared arguments.</summary>
    public WorkflowDataContract Input
    {
        get;
    }

    /// <summary>Maps each permitted result name to its evidence schema.</summary>
    public IReadOnlyDictionary<string, WorkflowDataContract> Outcomes
    {
        get;
    }

    /// <summary>Checks local CLR value types in addition to portable descriptor equality.</summary>
    /// <param name="other">Contract to compare with this slot.</param>
    /// <returns>True only for identical portable metadata and compatible typed schemas.</returns>
    internal bool Matches(ServiceContract other) => Reference == other.Reference
        && Input.GetType() == other.Input.GetType()
        && Outcomes.All(o => o.Value.GetType() == other.Outcomes[o.Key].GetType());
}

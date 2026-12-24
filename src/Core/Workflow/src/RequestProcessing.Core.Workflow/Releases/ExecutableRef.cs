using System.Text;
using RequestProcessing.Core.Workflow.Capabilities;

namespace RequestProcessing.Core.Workflow.Releases;

/// <summary>Identifies the exact graph and its digest independently of business and provider revisions.</summary>
public sealed record ExecutableRef
{
    /// <summary>Captures the provider's registration key and the trusted translation digest.</summary>
    /// <param name="id">Bounded graph name scoped to the provider binding.</param>
    /// <param name="version">Nonempty, losslessly encodable text compared ordinally.</param>
    /// <param name="digest">Lowercase hexadecimal SHA-256 of the reviewed artifact.</param>
    public ExecutableRef(string id, string version, string digest)
    {
        Id = CapabilityRef.Name(id);
        Version = RequireVersion(version);
        Digest = digest is { Length: 64 } && digest.All(char.IsAsciiHexDigitLower)
            ? digest : throw new BindingFailure("invalid-digest", "/executable/digest");
    }

    /// <summary>Names the registered graph without interpreting its contents.</summary>
    public string Id
    {
        get;
    }

    /// <summary>Preserves the exact provider-supplied version, including case and leading zeroes.</summary>
    public string Version
    {
        get;
    }

    /// <summary>Detects changed artifacts under an unchanged registration key.</summary>
    public string Digest
    {
        get;
    }

    private static readonly UTF8Encoding Strict = new(false, true);

    /// <summary>Rejects empty or ill-formed text before JSON encoding could replace characters.</summary>
    /// <param name="value">The proposed executable version.</param>
    /// <returns>The original text without normalization.</returns>
    internal static string RequireVersion(string value)
    {
        try
        {
            if (!string.IsNullOrEmpty(value) && Strict.GetByteCount(value) > 0)
            {
                return value;
            }
        }
        catch (EncoderFallbackException)
        {
            throw new BindingFailure("invalid-version", "/executable/version");
        }
        throw new BindingFailure("invalid-version", "/executable/version");
    }
}

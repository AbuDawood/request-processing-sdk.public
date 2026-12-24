using System.Text;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Admissions;

/// <summary>Identifies a stable host-owned subject independently of today's selection and placement.</summary>
public sealed record CaseIdentity
{
    private static readonly UTF8Encoding Strict = new(false, true);

    /// <summary>Freezes validated ordinal coordinates without normalizing the opaque subject.</summary>
    /// <param name="scope">Trusted environment and isolation scope.</param>
    /// <param name="owner">Business authority owning the subject.</param>
    /// <param name="subject">Stable identity with 1–128 strict UTF-8 bytes and no surrounding whitespace.</param>
    /// <param name="subjectNamespace">Stable namespace when the owner reuses IDs, otherwise absent.</param>
    public CaseIdentity(ReleaseScope scope, string owner, string subject, string? subjectNamespace = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        Scope = scope;
        Owner = ReleaseScope.Coordinate(owner);
        Subject = ValidateOpaque(subject);
        SubjectNamespace = subjectNamespace is null ? null : ReleaseScope.Coordinate(subjectNamespace);
    }

    /// <summary>Bounds this identity to one authorized environment and catalog.</summary>
    public ReleaseScope Scope
    {
        get;
    }

    /// <summary>Names the authority for this subject.</summary>
    public string Owner
    {
        get;
    }

    /// <summary>Gives the unmodified opaque subject key.</summary>
    public string Subject
    {
        get;
    }

    /// <summary>Disambiguates reused IDs when present.</summary>
    public string? SubjectNamespace
    {
        get;
    }

    /// <summary>Enforces a lossless representation for case and producer keys.</summary>
    /// <param name="key">Opaque host key.</param>
    /// <returns>The original ordinal value.</returns>
    internal static string ValidateOpaque(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (key.Length > 128 || char.IsWhiteSpace(key[0]) || char.IsWhiteSpace(key[^1]) || Strict.GetByteCount(key) > 128)
        {
            throw new ArgumentException("Invalid opaque identity.", nameof(key));
        }
        return key;
    }
}

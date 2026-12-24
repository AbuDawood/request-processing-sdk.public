using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Ingress;

/// <summary>Authenticates a reply without executing, retaining or ordering it.</summary>
/// <typeparam name="T">Result shape required by the historical reader.</typeparam>
/// <param name="authority">Independent authenticated host binding.</param>
/// <param name="scopes">Allowed isolation assignments.</param>
/// <param name="history">Current callback rights and historical associations.</param>
/// <param name="observe">Optional redacted observer.</param>
public sealed class ReplyAuthorization<T>(IIngressAuthority authority, IngressScopes scopes, IReplyAuthority<T> history,
    Action<IngressObservation>? observe = null)
{
    /// <summary>Checks a protected reply reference and result against exactly one historical operation.</summary>
    /// <param name="control">UTF-8 JSON containing reference and optional diagnostic correlation and traceparent.</param>
    /// <param name="target">Claimed operation pins independent of the source's authentication.</param>
    /// <param name="result">Result envelope to decode using the original schema.</param>
    /// <param name="headers">Optional unmerged diagnostic fields.</param>
    /// <param name="cancellationToken">Cancels verification and disclosure.</param>
    /// <returns>A historical match only. Recheck authority before any later effect.</returns>
    public Task<ReplyMatch> VerifyAsync(ReadOnlyMemory<byte> control, ReplyTarget target, ReadOnlyMemory<byte> result,
        IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken cancellationToken = default) =>
        IngressDiagnostics.RunAsync("Reply", observe, async () =>
        {
            var meta = new IngressMetadata(control, headers, "reference");
            var verified = await CheckAsync(meta, result, target ?? throw Forbidden(), false, cancellationToken);
            return new ReplyMatch(target.Run, target.Visit, target.Operation, verified.Association.Correlation);
        }, cancellationToken);

    /// <summary>Authenticates the exact producer and typed outcome while retaining the live grant for guarded acceptance.</summary>
    /// <param name="meta">Strictly parsed control including the protected reference.</param>
    /// <param name="result">Untrusted result envelope to detach before reading history.</param>
    /// <param name="expected">Optional independent target assertion for the verification-only caller.</param>
    /// <param name="durable">Require the authenticated subject namespace and a canonical result for durable acceptance.</param>
    /// <param name="token">Cancels pending verification.</param>
    /// <returns>Verified permission, association and exact detached result bytes.</returns>
    internal async Task<(AdmissionAccess Grant, ReplyAssociation<T> Association, byte[] Bytes)> CheckAsync(
        IngressMetadata meta, ReadOnlyMemory<byte> result, ReplyTarget? expected, bool durable, CancellationToken token)
    {
        var reference = CaseIdentity.ValidateOpaque(meta["reference"]);
        var session = new IngressSession(authority, scopes, meta.Correlation);
        if (result.Length is 0 or > 65536)
        {
            throw Forbidden();
        }
        var bytes = result.ToArray();
        var grant = Grant(session, reference, token);
        if (durable && grant.SubjectNamespace != session.Identity.SubjectNamespace)
        {
            throw Forbidden();
        }
        var matches = await history.FindAsync(grant, reference, token);
        token.ThrowIfCancellationRequested();
        if (matches is not { Count: 1 } || matches[0] is not { } row ||
            !MatchesSource(row, reference, grant, session) || expected != null && row.Target != expected ||
            !Valid(row.Target) || !MatchesResult(row, bytes, durable) || Grant(session, reference, token) != grant)
        {
            throw Forbidden();
        }
        return (grant, row, bytes);
    }

    private static bool MatchesSource(ReplyAssociation<T> row, string reference, AdmissionAccess grant,
        IngressSession session) =>
        row.Reference == reference && row.Scope == grant.Scope && row.Owner == grant.Owner &&
        row.Tenant == grant.Tenant && row.Producer == grant.Producer &&
        IngressMetadata.ValidId(row.Correlation) && row.Cause == session.Identity.Cause &&
        (session.Correlation == null || session.Correlation == row.Correlation);

    private static bool MatchesResult(ReplyAssociation<T> row, byte[] bytes, bool requireCanonical)
    {
        var reader = row.Reader;
        var schema = row.ResultSchema;
        if (string.IsNullOrWhiteSpace(row.Outcome) || reader?.Role != WorkflowDataRole.OperationResult ||
            schema == null || reader.Id != schema.Id || reader.Version != schema.Version || reader.Digest != schema.Digest)
        {
            return false;
        }
        var decoded = WorkflowDataCodec.Decode(bytes, reader);
        if (requireCanonical && !bytes.AsSpan().SequenceEqual(decoded.ToArray()))
        {
            throw new ReleaseFailure("invalid-ingress");
        }
        return decoded.Outcome == row.Outcome;
    }

    private AdmissionAccess Grant(IngressSession session, string reference, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var grant = history.AuthorizeReply(reference) ?? throw Forbidden();
        grant.Verify(null, AdmissionAction.Reply);
        session.Check(grant);
        token.ThrowIfCancellationRequested();
        return grant;
    }

    private static bool Valid(ReplyTarget target) => target is
    {
        OwnerRevision: > 0, Placement: not null,
        Contract: not null, InputDigest.Length: 64
    } && target.Run != Guid.Empty &&
        target.InputDigest.All(char.IsAsciiHexDigitLower) && !string.IsNullOrWhiteSpace(target.Visit) &&
        !string.IsNullOrWhiteSpace(target.Operation) && !string.IsNullOrWhiteSpace(target.Key);

    private static ReleaseFailure Forbidden() => new("admission-forbidden");
}

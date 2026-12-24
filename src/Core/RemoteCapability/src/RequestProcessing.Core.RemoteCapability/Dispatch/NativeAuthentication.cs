using System.Net.Http.Headers;
using System.Security.Claims;

namespace RequestProcessing.Core.RemoteCapability;

/// <summary>Native service scheme chosen by trusted business composition. A failed scheme cannot fall back to SDK credentials.</summary>
/// <param name="Scheme">Named service authentication handler configured by the host.</param>
/// <param name="VerifiedServer">Maps its validated service principal to a stable enrolled server, or returns null.</param>
public sealed record RemoteNativeScheme(string Scheme, Func<ClaimsPrincipal, string?> VerifiedServer);

/// <summary>Outbound credential scoped to one approved destination and grant.</summary>
/// <param name="Environment">Deployment environment.</param>
/// <param name="Server">Stable server ID.</param>
/// <param name="Address">Canonical predeclared business address.</param>
/// <param name="Grant">The exact operation and permission.</param>
public sealed record RemoteTokenTarget(string Environment, string Server, Uri Address, RemoteGrant Grant);

/// <summary>A native host credential. Only its non-secret version is used for refresh coordination.</summary>
public sealed class RemoteServiceToken
{
    /// <summary>Gets the provider's non-secret credential version.</summary>
    public string Version
    {
        get;
    }
    /// <summary>Gets the absolute expiration from the native service provider.</summary>
    public DateTimeOffset ExpiresAt
    {
        get;
    }
    /// <summary>Gets the header solely for sending to the approved destination.</summary>
    internal AuthenticationHeaderValue Authorization
    {
        get;
    }

    /// <summary>Captures the result of the host's credential provider without logging the bearer value.</summary>
    /// <param name="version">Stable non-secret generation ID.</param>
    /// <param name="expiresAt">Expiry from the verified issuer.</param>
    /// <param name="authorization">The host's outbound authorization header.</param>
    public RemoteServiceToken(string version, DateTimeOffset expiresAt, AuthenticationHeaderValue authorization)
    {
        if (string.IsNullOrWhiteSpace(version) || version.Length > 128 || string.IsNullOrWhiteSpace(authorization?.Parameter))
            throw new RemoteFailure(RemoteError.Invalid);
        Version = version;
        ExpiresAt = expiresAt;
        Authorization = authorization;
    }

    /// <summary>Suppresses token values in ordinary formatting.</summary>
    /// <returns>A constant label.</returns>
    public override string ToString() => "Native service credential";
}

/// <summary>Native issuer seam. Use a separate provider instance per client, authority and audience policy.</summary>
public interface IRemoteTokenSource
{
    /// <summary>Obtains a service credential for exactly this trusted target.</summary>
    /// <param name="target">Local registration with address and scope.</param>
    /// <param name="rejectedVersion">Generation rejected before execution, if any.</param>
    /// <param name="cancellationToken">Original caller deadline.</param>
    /// <returns>Credential suitable only for this target and grant.</returns>
    Task<RemoteServiceToken> AcquireAsync(RemoteTokenTarget target, string? rejectedVersion, CancellationToken cancellationToken);
}

/// <summary>Shares refresh among simultaneous callers of a host provider with one audience policy.</summary>
/// <param name="source">Trusted issuer integration, registered once per authority and client.</param>
/// <param name="clock">Optional host clock for testing expiry.</param>
public sealed class RemoteTokenCache(IRemoteTokenSource source, TimeProvider? clock = null)
{
    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public RemoteServiceToken? Current
        {
            get; set;
        }
        public string? Rejected
        {
            get; set;
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<RemoteTokenTarget, Entry> entries = new();
    private readonly TimeProvider time = clock ?? TimeProvider.System;

    /// <summary>Retires a rejected generation even when the operation may not be repeated.</summary>
    /// <param name="target">Registered issuer destination.</param>
    /// <param name="version">Version rejected before dispatch.</param>
    /// <param name="ct">Original deadline.</param>
    /// <returns>Completion without issuing another credential.</returns>
    internal async Task RejectAsync(RemoteTokenTarget target, string version, CancellationToken ct)
    {
        if (!entries.TryGetValue(target, out var entry))
            return;
        await entry.Gate.WaitAsync(ct);
        try
        {
            if (entry.Current?.Version == version)
            {
                entry.Rejected = version;
                entry.Current = null;
            }
        }
        finally { entry.Gate.Release(); }
    }

    /// <summary>Serializes refresh per registered target and preserves a newer generation on late rejection.</summary>
    /// <param name="target">Exact predeclared destination.</param>
    /// <param name="rejected">Version rejected by the private endpoint, if any.</param>
    /// <param name="ct">Caller deadline.</param>
    /// <returns>Current usable credential.</returns>
    internal async Task<RemoteServiceToken> ResolveAsync(RemoteTokenTarget target, string? rejected, CancellationToken ct)
    {
        var entry = entries.GetOrAdd(target, _ => new());
        await entry.Gate.WaitAsync(ct);
        try
        {
            var existing = entry.Current;
            if (existing != null && existing.Version != rejected && existing.ExpiresAt > time.GetUtcNow().AddSeconds(10))
                return existing;
            if (rejected != null && existing?.Version == rejected)
            {
                entry.Current = null;
                entry.Rejected = rejected;
            }
            if (rejected != null && existing == null)
                throw new RemoteFailure(RemoteError.Unauthorized);
            var credential = await source.AcquireAsync(target, entry.Rejected, ct);
            if (credential == null || credential.Version == entry.Rejected || credential.ExpiresAt <= time.GetUtcNow().AddSeconds(10))
                throw new RemoteFailure(RemoteError.Unauthorized);
            entry.Current = credential;
            entry.Rejected = null;
            return credential;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { throw new RemoteFailure(RemoteError.Unauthorized); }
        finally { entry.Gate.Release(); }
    }
}

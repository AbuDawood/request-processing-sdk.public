using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace RequestProcessing.Core.RemoteCapability;

/// <summary>Identifies the host that alone controls this copy of the relationship.</summary>
public enum RemoteSide
{
    /// <summary>The workflow catalog and caller.</summary>
    Workflow,
    /// <summary>The enrolled application server.</summary>
    Business
}

/// <summary>Specifies the only permitted direction of a credential or grant.</summary>
public enum RemoteDirection
{
    /// <summary>From the business server to Workflow.</summary>
    ToWorkflow,
    /// <summary>From Workflow to the business server.</summary>
    ToBusiness
}

/// <summary>Names an exact authority within one predeclared environment and server.</summary>
/// <param name="Application">Business application identifier.</param>
/// <param name="ServiceId">Required service within the application, or null only for application discovery.</param>
/// <param name="Direction">Permitted direction of dispatch.</param>
/// <param name="Scope">Purpose such as invocation, publication or receipt reading.</param>
/// <param name="Operation">Declared operation identifier.</param>
/// <param name="Version">Exact positive contract version.</param>
public sealed record RemoteGrant(string Application, string? ServiceId, RemoteDirection Direction, string Scope,
    string Operation, int Version);

/// <summary>Records an operator decision without request material or credentials.</summary>
/// <param name="AtUtc">Local authority time.</param>
/// <param name="Actor">Operator or authenticated peer responsible for the change.</param>
/// <param name="Action">Kind of relationship change.</param>
/// <param name="Id">Enrollment or rotation identifier.</param>
/// <param name="KeyId">Public key identifier when changing a credential.</param>
/// <param name="Outcome">Observed lifecycle outcome.</param>
public sealed record RemoteTrustEvent(DateTimeOffset AtUtc, string Actor, string Action, Guid Id, Guid? KeyId, string Outcome);

/// <summary>Reports a bounded trust failure without sensitive peer or storage details.</summary>
public sealed class RemoteTrustException : Exception
{
    /// <summary>Creates a refusal with a fixed protocol code.</summary>
    /// <param name="code">Safe diagnostic identifier.</param>
    internal RemoteTrustException(string code) : base(code) => Code = code;

    /// <summary>Gets the safe refusal code.</summary>
    public string Code
    {
        get;
    }
}

/// <summary>Transfers a single enrollment secret through an operator's protected channel.</summary>
public sealed class RemoteInvitation
{
    private readonly string _token;

    /// <summary>Loads a token issued by the trusted Workflow operator.</summary>
    /// <param name="token">Complete protected invitation, obtained outside workflow messages.</param>
    public RemoteInvitation(string token)
    {
        Id = RemoteTrust.ParseToken(token).Id;
        _token = token;
    }

    /// <summary>Identifies the invitation without disclosing the credential.</summary>
    public Guid Id
    {
        get;
    }

    /// <summary>Reveals the one-use secret for protected delivery to the intended server.</summary>
    /// <returns>The secret invitation. Never log this value.</returns>
    public string Export() => _token;

    /// <summary>Formats the public identifier only.</summary>
    /// <returns>Public invitation identifier.</returns>
    public override string ToString() => Id.ToString("N");
}

/// <summary>Enforces enrollment and live application grants for one side of a registered server.</summary>
/// <remarks>Use separate private directories and key rings on each host. Local disk is a single storage authority.</remarks>
public sealed partial class RemoteTrust
{
    private readonly TrustStore _store;
    private readonly string _binding;
    private readonly RemoteDirection _outbound;

    /// <summary>Opens the exact protected relationship or initializes a new inactive one.</summary>
    /// <param name="directory">Dedicated absolute private directory under host-controlled permissions.</param>
    /// <param name="protection">Host-owned durable, isolated data protection provider.</param>
    /// <param name="side">This process's side of the relationship.</param>
    /// <param name="environment">Environment shared by the two peers.</param>
    /// <param name="server">Stable identity of the business server.</param>
    /// <param name="workflow">Predeclared HTTPS Workflow service and path prefix.</param>
    /// <param name="business">Predeclared HTTPS business service and path prefix.</param>
    /// <param name="grants">Approved dispatches. Both hosts must agree on the entire set.</param>
    /// <param name="manifestDigest">Lowercase SHA-256 of the independently approved declarations.</param>
    /// <param name="clock">Trusted authority clock, or system time.</param>
    /// <param name="loopbackCertificateSha256">Uppercase peer certificate digest for a numeric loopback test only.</param>
    /// <param name="inbound">This listener's exact HTTPS base after any gateway rewrite. Defaults to its advertised base.</param>
    public RemoteTrust(string directory, IDataProtectionProvider protection, RemoteSide side, string environment, string server,
        Uri workflow, Uri business, IEnumerable<RemoteGrant> grants, string manifestDigest, TimeProvider? clock = null,
        string? loopbackCertificateSha256 = null, Uri? inbound = null)
    {
        Environment = Name(environment);
        Server = Name(server);
        Side = side;
        Workflow = Canonical(workflow);
        Business = Canonical(business);
        Inbound = inbound == null ? (side == RemoteSide.Workflow ? Workflow : Business) : Canonical(inbound);
        _outbound = side == RemoteSide.Workflow ? RemoteDirection.ToBusiness : RemoteDirection.ToWorkflow;
        ManifestDigest = manifestDigest;
        LoopbackCertificateSha256 = loopbackCertificateSha256;
        var exact = grants?.Take(4097).ToArray();
        if (!Enum.IsDefined(side) || Workflow == Business || !IsDigest(manifestDigest) || exact is not { Length: > 0 and <= 4096 }
            || exact.Any(g => g == null || !Enum.IsDefined(g.Direction) || g.Version < 1
                || !ValidName(g.Application) || !ValidName(g.Scope) || !ValidName(g.Operation)
                || !ValidService(g))
            || exact.Distinct().Count() != exact.Length || loopbackCertificateSha256 != null &&
                (loopbackCertificateSha256.Length != 64 || !loopbackCertificateSha256.All(char.IsAsciiHexDigitUpper)
                || !IPAddress.TryParse(Peer.IdnHost, out var host) || !IPAddress.IsLoopback(host)))
        {
            throw new RemoteTrustException("trust-configuration");
        }
        Grants = Array.AsReadOnly(exact.OrderBy(g => g.Application, StringComparer.Ordinal)
            .ThenBy(g => g.ServiceId, StringComparer.Ordinal).ThenBy(g => g.Direction)
            .ThenBy(g => g.Scope, StringComparer.Ordinal).ThenBy(g => g.Operation, StringComparer.Ordinal)
            .ThenBy(g => g.Version).ToArray());
        _binding = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Environment,
            Server,
            Workflow,
            Business,
            Grants,
            ManifestDigest
        })));
        // Peers agree on advertised addresses. Only this host binds its protected state to its listener.
        _store = new TrustStore(directory, protection, side + "." + _binding + "." + Inbound.AbsoluteUri, clock ?? TimeProvider.System);
    }

    /// <summary>Gets the HTTPS origin and path prefix this host accepts on its private listener.</summary>
    public Uri Inbound
    {
        get;
    }

    /// <summary>Gets the installed environment.</summary>
    public string Environment
    {
        get;
    }

    /// <summary>Gets the stable business server identifier.</summary>
    public string Server
    {
        get;
    }

    /// <summary>Gets the local side.</summary>
    public RemoteSide Side
    {
        get;
    }

    /// <summary>Gets the configured Workflow base including its path prefix.</summary>
    public Uri Workflow
    {
        get;
    }

    /// <summary>Gets the configured business base including its path prefix.</summary>
    public Uri Business
    {
        get;
    }

    /// <summary>Gets the sole allowed outbound base address.</summary>
    public Uri Peer => Side == RemoteSide.Workflow ? Business : Workflow;

    /// <summary>Gets the independently pinned declaration digest.</summary>
    public string ManifestDigest
    {
        get;
    }

    /// <summary>Gets the optional test-only peer certificate pin.</summary>
    public string? LoopbackCertificateSha256
    {
        get;
    }

    /// <summary>Lists possible grants. Always demand current authority before use.</summary>
    public IReadOnlyList<RemoteGrant> Grants
    {
        get;
    }

    /// <summary>Indicates completed enrollment. Directional credentials have independent expiration times.</summary>
    public bool Active => _store.Access((state, _) => state.Phase == "active");

    /// <summary>Reads the protected operator journal from this host.</summary>
    /// <returns>A detached sequence without credential material.</returns>
    public IReadOnlyList<RemoteTrustEvent> History() => _store.Access((state, _) => state.Events.ToArray());

    /// <summary>Checks the configured raw URL before normalizing a single final slash.</summary>
    /// <param name="address">Trusted HTTPS service and optional lowercase path prefix.</param>
    /// <returns>The canonical registered base.</returns>
    public static Uri Canonical(Uri address)
    {
        if (address is not { IsAbsoluteUri: true, Scheme: "https", Query: "", Fragment: "", UserInfo: "", Port: > 0 }
            || address.GetType() != typeof(Uri) || !address.IsWellFormedOriginalString()
            || address.Host.EndsWith('.') || address.Host.Contains("..", StringComparison.Ordinal)
            || address.Host != address.IdnHost && address.HostNameType != UriHostNameType.IPv6
            || address.OriginalString != address.AbsoluteUri && address.OriginalString != "https://" + address.Authority
            || address.AbsolutePath.Contains("//", StringComparison.Ordinal))
        {
            throw new RemoteTrustException("trust-configuration");
        }
        if (address.AbsolutePath.Length > 1)
        {
            CheckPath(address.AbsolutePath[1..].TrimEnd('/'));
        }
        return new Uri(address.AbsolutePath.EndsWith('/') ? address.AbsoluteUri : address.AbsoluteUri + "/");
    }

    /// <summary>Resolves a fixed private route under the registered peer prefix.</summary>
    /// <param name="relative">Unescaped lower-case route segments, without a leading slash.</param>
    /// <returns>The final HTTPS address to use without redirection.</returns>
    public Uri Target(string relative)
    {
        CheckPath(relative);
        return new Uri(Peer, relative);
    }

    private static void CheckPath(string relative)
    {
        if (relative is not { Length: > 0 and <= 2048 } || relative.Split('/').Any(part => !ValidName(part)))
        {
            throw new RemoteTrustException("trust-configuration");
        }
    }

    private static bool ValidService(RemoteGrant grant) => grant.Scope == "manifest"
        ? grant is { ServiceId: null, Direction: RemoteDirection.ToBusiness, Operation: "manifest", Version: 1 }
        : ValidName(grant.ServiceId);

    private static bool ValidName(string? value) => value is { Length: > 0 and <= 128 } && char.IsAsciiLetterOrDigit(value[0]) && value[^1] != '.'
        && !value.Contains("..", StringComparison.Ordinal) && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '.');

    private static string Name(string value) => ValidName(value) ? value : throw new RemoteTrustException("trust-configuration");

    /// <summary>Checks the current local server and application permissions for either direction.</summary>
    /// <param name="grant">Exact installed dispatch grant.</param>
    public void Demand(RemoteGrant grant) => _store.Access((state, _) => Allowed(state, grant));

    /// <summary>Checks an independent trusted host's verified inbound identity and current grant.</summary>
    /// <param name="verifiedServer">Identity mapped to this enrollment by the authenticated host, never a message field.</param>
    /// <param name="grant">Exact inbound grant.</param>
    public void CheckPeer(string verifiedServer, RemoteGrant grant)
    {
        Require(verifiedServer == Server && grant != null && grant.Direction != _outbound);
        Demand(grant);
    }

    /// <summary>Resolves the current presenter credential only for a permitted outbound request.</summary>
    /// <param name="grant">Exact outbound grant.</param>
    /// <returns>Sensitive header to install only at the final pinned destination.</returns>
    public AuthenticationHeaderValue Credential(RemoteGrant grant) => _store.Access((state, now) =>
    {
        Require(Allowed(state, grant) && grant.Direction == _outbound);
        return Bearer(state.Outgoing!, now);
    });

    /// <summary>Authenticates the incoming SDK credential and authorizes the exact application operation.</summary>
    /// <param name="header">Single bearer credential from the private request.</param>
    /// <param name="grant">Exact inbound grant.</param>
    public void Authenticate(AuthenticationHeaderValue? header, RemoteGrant grant) => _store.Access((state, now) =>
    {
        Require(Allowed(state, grant) && grant.Direction != _outbound);
        Verify(state.Incoming, header, now);
        return true;
    });

    private bool Allowed(Relationship state, RemoteGrant grant)
    {
        Require(state.Phase == "active" && Grants.Contains(grant) && !state.Disabled.Contains(grant.Application));
        return true;
    }

    /// <summary>Disables one application immediately on this host, including after reopening the store.</summary>
    /// <param name="application">Registered application identifier.</param>
    /// <param name="actor">Authenticated operator.</param>
    public void DisableApplication(string application, string actor) => _store.Access((state, now) =>
    {
        Require(Grants.Any(g => g.Application == application));
        if (state.Disabled.Add(application))
        {
            state.Events.Add(new(now, Name(actor), "disable", state.Enrollment, null, application));
        }
        return true;
    }, update: true);

    /// <summary>Revokes the enrollment, its pending exchange and both directions on this host.</summary>
    /// <param name="actor">Authenticated operator.</param>
    public void Revoke(string actor) => _store.Access((state, now) =>
    {
        state.Phase = "revoked";
        state.Invitation = null;
        state.Incoming = state.Outgoing = null;
        if (state.Sending != null)
        {
            state.Retire(true, now, "revoked");
        }
        if (state.Receiving != null)
        {
            state.Retire(false, now, "revoked");
        }
        state.Events.Add(new(now, Name(actor), "revoke", state.Enrollment, null, "revoked"));
        return true;
    }, update: true);

    private static void Require([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool valid, string code = "trust-denied")
    {
        if (!valid)
        {
            throw new RemoteTrustException(code);
        }
    }

    private static string Secret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
    private static string Verifier(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(value)));
    private static Key NewKey(DateTimeOffset expiry) => new(Guid.NewGuid(), Secret(), expiry);
    private static Key Public(Key value) => value with { Value = Verifier(value.Value) };

    private static AuthenticationHeaderValue Bearer(Key key, DateTimeOffset now)
    {
        Require(key.Expires > now, "trust-unauthorized");
        return new("Bearer", $"{key.Id:N}.{key.Value}");
    }

    /// <summary>Validates canonical token syntax without using it as an enrollment decision.</summary>
    /// <param name="token">Opaque private token.</param>
    /// <returns>Identifier and secret material for immediate verification.</returns>
    internal static (Guid Id, string Secret) ParseToken(string? token)
    {
        Require(token is { Length: 97 } && token[32] == '.' && IsDigest(token[33..]), "trust-unauthorized");
        Require(Guid.TryParseExact(token[..32], "N", out var id) && id != Guid.Empty
            && token[..32] == id.ToString("N"), "trust-unauthorized");
        return (id, token[33..]);
    }

    private static void Verify(Key? key, AuthenticationHeaderValue? header, DateTimeOffset now)
    {
        Require(header?.Scheme == "Bearer" && key != null && key.Expires > now, "trust-unauthorized");
        var (id, value) = ParseToken(header.Parameter);
        Require(id == key.Id && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(key.Value),
            Convert.FromHexString(Verifier(value))), "trust-unauthorized");
    }
}

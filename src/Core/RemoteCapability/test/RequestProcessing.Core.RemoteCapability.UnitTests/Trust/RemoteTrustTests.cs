using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace RequestProcessing.Core.RemoteCapability.UnitTests.Trust;

/// <summary>Exercises real, private HTTPS requests with independent presenter and verifier directories.</summary>
public sealed class RemoteTrustTests
{
    private static readonly RemoteGrant Publish = new("attendance", "presence", RemoteDirection.ToWorkflow, "publish", "presence.referred", 1);
    private static readonly RemoteGrant Apply = new("attendance", "presence", RemoteDirection.ToBusiness, "invoke", "presence.apply", 1);
    private static readonly RemoteGrant Approve = new("leave", "requests", RemoteDirection.ToBusiness, "invoke", "request.approve", 1);
    private static readonly RemoteGrant Expenses = Approve with { Application = "expenses" };
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Life = TimeSpan.FromHours(1);
    private const string Actor = "operator";

    /// <summary>Refuses unregistered aliases, ambiguous paths, redirects embedded in a path and non-private schemes.</summary>
    /// <param name="value">Raw address to reject before network use.</param>
    [Theory]
    [InlineData("http://example.test")]
    [InlineData("https://user:password@example.test")]
    [InlineData("https://example.test/../outside")]
    [InlineData("https://example.test/a%2fb")]
    [InlineData("https://example.test/path?target=other")]
    [InlineData("https://example.test/path#redirect")]
    [InlineData("https://example.test//prefix")]
    [InlineData("https://example.test./prefix")]
    [InlineData("https://example.test:443/prefix")]
    [InlineData("https://EXAMPLE.test/prefix")]
    [InlineData("https://127.1/path")]
    public void RejectNoncanonicalOrigins(string value) =>
        Assert.Throws<RemoteTrustException>(() => RemoteTrust.Canonical(new(value)));

    /// <summary>Only the application manifest can omit a service, and it cannot masquerade as a service operation.</summary>
    /// <returns>Completion after the private test directories have been removed.</returns>
    [Fact]
    public async Task ServiceIsMandatoryExceptForDiscovery()
    {
        await using var hosts = new Hosts();
        var manifest = new RemoteGrant("attendance", null, RemoteDirection.ToBusiness, "manifest", "manifest", 1);
        foreach (var bad in new[]
        {
            Apply with { ServiceId = null }, Publish with { ServiceId = "" }, Apply with { ServiceId = "Invalid" },
            manifest with { ServiceId = "presence" }, manifest with { Direction = RemoteDirection.ToWorkflow },
            manifest with { Version = 2 }, manifest with { Operation = "different" }
        })
            Assert.Throws<RemoteTrustException>(() => new RemoteTrust(hosts.Directory.CreateSubdirectory("scope").FullName, new EphemeralDataProtectionProvider(),
                RemoteSide.Workflow, "test", "people", new("https://workflow.example/"), new("https://people.example/"),
                [bad], new string('a', 64)));
    }

    /// <summary>Verifies a single invitation, durable app-specific denials, isolated peers and independent directions.</summary>
    /// <returns>Completion after both servers are reopened and a revoked server loses access.</returns>
    [Fact]
    public async Task EnrollmentAndGrantsRemainScopedAcrossRestart()
    {
        await using var hosts = new Hosts();
        hosts.Finance = new Endpoint();
        var workflow = hosts.Open(RemoteSide.Workflow);
        var business = hosts.Open(RemoteSide.Business);
        var finance = hosts.Open(RemoteSide.Workflow, "finance");
        var accounts = hosts.Open(RemoteSide.Business, "finance");
        await hosts.StartAsync();
        Assert.False(workflow.Active);
        Assert.Equal("https://example.test/", RemoteTrust.Canonical(new("https://example.test")).OriginalString);
        Assert.Throws<RemoteTrustException>(() => workflow.Demand(Apply));
        Assert.Equal(hosts.Business.Address.AbsoluteUri + "people/remote/v1/attendance/presence/presence.apply/1/invoke",
            workflow.Target(RemoteEndpoints.PathFor(Apply)).AbsoluteUri);
        foreach (var path in new[] { "https://other", "/origin", "../other", "a//b", "a%2fb", "a?b", "a#b", "a\\b" })
        {
            Assert.Throws<RemoteTrustException>(() => workflow.Target(path));
        }
        var invite = workflow.Invite(Actor, Window, Life);
        Assert.Equal(invite.Id.ToString("N"), invite.ToString());
        Assert.Throws<RemoteTrustException>(() => workflow.Invite(Actor, Window, Life));
        await Task.WhenAll(business.PairAsync(new RemoteInvitation(invite.Export())),
            accounts.PairAsync(finance.Invite(Actor, Window, Life)));
        Assert.True(business.Active && workflow.Active && finance.Active && accounts.Active);

        var duplicate = hosts.Open(RemoteSide.Business, folder: "replica");
        await Assert.ThrowsAsync<RemoteTrustException>(() => duplicate.PairAsync(invite));
        Assert.False(duplicate.Active);
        Assert.Single(workflow.History(), e => e.Outcome == "active");
        var incoming = business.Credential(Publish);
        var outgoing = workflow.Credential(Apply);
        workflow.Authenticate(incoming, Publish);
        business.Authenticate(outgoing, Apply);
        business.Authenticate(workflow.Credential(Approve), Approve);
        accounts.Authenticate(finance.Credential(Expenses), Expenses);
        Assert.Throws<RemoteTrustException>(() => accounts.Authenticate(outgoing, Expenses));
        Assert.Throws<RemoteTrustException>(() => workflow.Authenticate(outgoing, Publish));
        Assert.Throws<RemoteTrustException>(() => workflow.Credential(Publish));
        Assert.Throws<RemoteTrustException>(() => business.Authenticate(outgoing, Publish));
        Assert.Throws<RemoteTrustException>(() => business.Authenticate(outgoing, Apply with { Version = 2 }));
        Assert.Throws<RemoteTrustException>(() => business.Authenticate(outgoing, Apply with { Operation = "unknown" }));
        Assert.Throws<RemoteTrustException>(() => business.Authenticate(outgoing, Expenses));
        Assert.Throws<RemoteTrustException>(() => business.Authenticate(outgoing, Apply with { Scope = "receipt" }));
        Assert.Throws<RemoteTrustException>(() => business.CheckPeer("finance", Apply));
        Assert.Throws<RemoteTrustException>(() => hosts.Open(RemoteSide.Business, digest: new string('e', 64)));
        Assert.Throws<RemoteTrustException>(() => hosts.Open(RemoteSide.Business, folder: "duplicate", duplicate: true));

        var fresh = hosts.Open(RemoteSide.Business);
        fresh.Authenticate(outgoing, Apply);
        fresh.DisableApplication("leave", Actor);
        Assert.Throws<RemoteTrustException>(() => business.Authenticate(outgoing, Approve));
        Assert.Throws<RemoteTrustException>(() => business.CheckPeer("people", Approve));
        fresh.Authenticate(outgoing, Apply);
        fresh.CheckPeer("people", Apply);
        Assert.Throws<RemoteTrustException>(() => hosts.Open(RemoteSide.Business, serviceId: "sibling"));
        Assert.Equal(fresh.Business, fresh.Inbound);
        Assert.Throws<RemoteTrustException>(() => fresh.Authenticate(outgoing, Apply with { ServiceId = "sibling" }));
        Assert.Throws<RemoteTrustException>(() => hosts.Open(RemoteSide.Business, inbound: new Uri("https://other.example/")));
        Assert.Throws<RemoteTrustException>(() => hosts.Open(RemoteSide.Business, inbound: new Uri("http://localhost/")));
        workflow.Authenticate(fresh.Credential(Publish), Publish);
        hosts.Open(RemoteSide.Workflow).Revoke(Actor);
        Assert.Throws<RemoteTrustException>(() => workflow.CheckPeer("people", Publish));
        Assert.Throws<RemoteTrustException>(() => workflow.Authenticate(incoming, Publish));
        Assert.Throws<RemoteTrustException>(() => workflow.Credential(Apply));
        accounts.Authenticate(finance.Credential(Expenses), Expenses);

        var audit = JsonSerializer.Serialize(fresh.History());
        foreach (var secret in new[] { incoming.Parameter!, outgoing.Parameter!, invite.Export() })
        {
            Assert.DoesNotContain(secret[33..], audit);
            foreach (var file in hosts.Directory.GetFiles("relationship.bin", SearchOption.AllDirectories))
            {
                Assert.Equal(-1, File.ReadAllBytes(file.FullName).AsSpan().IndexOf(Encoding.ASCII.GetBytes(secret[33..])));
            }
        }
    }

    /// <summary>Requires a valid unconsumed invitation, trusted digest, private callback and exact enrollment address.</summary>
    /// <returns>Completion once each denied enrollment has left both sides inactive.</returns>
    [Fact]
    public async Task FailedPairingRequiresProtectedRecoveryAndNeverFollowsARedirect()
    {
        await using var hosts = new Hosts();
        await hosts.StartAsync();
        var workflow = hosts.Workflow.Trust;
        var business = hosts.Business.Trust;
        var expired = workflow.Invite(Actor, Window, Life);
        hosts.Clock.Advance(Window);
        await Assert.ThrowsAsync<RemoteTrustException>(() => business.PairAsync(expired));
        Assert.False(workflow.Active || business.Active);
        business.Revoke(Actor);
        var invitation = workflow.Invite(Actor, Window, Life);
        var mismatch = hosts.Open(RemoteSide.Business, folder: "different", digest: new string('b', 64));
        await Assert.ThrowsAsync<RemoteTrustException>(() => mismatch.PairAsync(invitation));
        Assert.False(mismatch.Active);
        hosts.Business.Fault = "redirect";
        await Assert.ThrowsAsync<RemoteTrustException>(() => business.PairAsync(invitation));
        Assert.Equal(0, hosts.Business.Redirects);
        Assert.False(workflow.Active || business.Active);
        Assert.Throws<RemoteTrustException>(() => workflow.Invite(Actor, Window, Life));
        workflow.Revoke(Actor);
        business.Revoke(Actor);
        hosts.Business.Fault = "";
        await business.PairAsync(workflow.Invite(Actor, Window, Life));
        Assert.True(workflow.Active && business.Active);
    }

    /// <summary>Requires possession of the candidate and resumes a lost promotion acknowledgement using the same key.</summary>
    /// <returns>Completion after promotion, expiry, direction isolation and replay checks.</returns>
    [Fact]
    public async Task RotationSurvivesAnInterruptedHandoverWithoutAnotherSuccessor()
    {
        await using var hosts = new Hosts();
        await hosts.StartAsync();
        var workflow = hosts.Workflow.Trust;
        var business = hosts.Business.Trust;
        await business.PairAsync(workflow.Invite(Actor, Window, Life));
        var original = business.Credential(Publish);
        var opposite = workflow.Credential(Apply);
        var change = Guid.NewGuid();
        hosts.Workflow.Fault = "wrong-proof";
        await Assert.ThrowsAsync<RemoteTrustException>(() => business.RotateAsync(change, Actor, Window, Life));
        workflow.Authenticate(original, Publish);
        Assert.Equal("rotation-conflict", (await Assert.ThrowsAsync<RemoteTrustException>(() =>
            business.RotateAsync(Guid.NewGuid(), Actor, Window, Life))).Code);
        await Assert.ThrowsAsync<RemoteTrustException>(() => business.RotateAsync(change, "another", Window, Life));

        hosts.Workflow.Fault = "lose-confirm";
        await Assert.ThrowsAsync<RemoteTrustException>(() => hosts.Open(RemoteSide.Business).RotateAsync(change, Actor, Window, Life));
        Assert.Throws<RemoteTrustException>(() => workflow.Authenticate(original, Publish));
        business.Authenticate(opposite, Apply);
        hosts.Clock.Advance(Window + TimeSpan.FromSeconds(1));
        hosts.Workflow.Fault = "";
        var fresh = hosts.Open(RemoteSide.Business);
        await fresh.RotateAsync(change, Actor, Window, Life);
        var next = fresh.Credential(Publish);
        Assert.False(next.Parameter == original.Parameter);
        hosts.Open(RemoteSide.Workflow).Authenticate(next, Publish);
        await business.RotateAsync(change, Actor, Window, Life);
        Assert.True(next.Parameter == business.Credential(Publish).Parameter);
        foreach (var side in new[] { workflow, business })
        {
            var history = side.History().Where(x => x.Id == change).ToArray();
            Assert.Equal(["pending", "confirmed"], history.Select(x => x.Outcome));
            Assert.Single(history.Select(x => x.KeyId).Distinct());
        }
        await workflow.RotateAsync(Guid.NewGuid(), Actor, Window, Life);
        Assert.Throws<RemoteTrustException>(() => business.Authenticate(opposite, Apply));
        business.Authenticate(workflow.Credential(Apply), Apply);
        workflow.Authenticate(next, Publish);
    }

    /// <summary>Exercises competing commands, unconfirmed expiry and independent original deadlines.</summary>
    /// <returns>Completion after proving the old key cannot outlive its original lifetime.</returns>
    [Fact]
    public async Task PendingKeyNeverExtendsAnExistingCredential()
    {
        await using var hosts = new Hosts();
        await hosts.StartAsync();
        var workflow = hosts.Workflow.Trust;
        var business = hosts.Business.Trust;
        await business.PairAsync(workflow.Invite(Actor, Window, Life));
        var original = business.Credential(Publish);
        var change = Guid.NewGuid();
        hosts.Workflow.Fault = "lose-stage";
        await Assert.ThrowsAsync<RemoteTrustException>(() => business.RotateAsync(change, Actor, Window, Life));
        await Assert.ThrowsAsync<RemoteTrustException>(() => hosts.Open(RemoteSide.Business)
            .RotateAsync(Guid.NewGuid(), Actor, Window, Life));
        hosts.Clock.Advance(Window);
        hosts.Workflow.Fault = "";
        Assert.Equal("rotation-expired", (await Assert.ThrowsAsync<RemoteTrustException>(() =>
            business.RotateAsync(change, Actor, Window, Life))).Code);
        workflow.Authenticate(original, Publish);
        Assert.Contains(workflow.History(), row => row.Id == change && row.Outcome == "expired");
        Assert.Contains(business.History(), row => row.Id == change && row.Outcome == "expired");
        hosts.Clock.Advance(Life - Window);
        Assert.Throws<RemoteTrustException>(() => business.Credential(Publish));
        Assert.Throws<RemoteTrustException>(() => workflow.Authenticate(original, Publish));
        await Assert.ThrowsAsync<RemoteTrustException>(() => business.RotateAsync(Guid.NewGuid(), Actor, Window, Life));
    }

    /// <summary>Revokes the receiver between a permitted offer and its proof while a second command races it.</summary>
    /// <returns>Completion once the in-flight key cannot become an active credential.</returns>
    [Fact]
    public async Task RevocationWinsAgainstAnOutstandingConfirmation()
    {
        await using var hosts = new Hosts();
        await hosts.StartAsync();
        var workflow = hosts.Workflow.Trust;
        var business = hosts.Business.Trust;
        await business.PairAsync(workflow.Invite(Actor, Window, Life));
        var original = business.Credential(Publish);
        var change = Guid.NewGuid();
        hosts.Workflow.Fault = "pause";
        var pending = business.RotateAsync(change, Actor, Window, Life);
        try
        {
            await hosts.Workflow.Confirming.Task.WaitAsync(TimeSpan.FromSeconds(10));
            workflow.Authenticate(original, Publish);
            var competing = hosts.Open(RemoteSide.Business);
            Assert.Equal("rotation-conflict", (await Assert.ThrowsAsync<RemoteTrustException>(() =>
                competing.RotateAsync(Guid.NewGuid(), Actor, Window, Life))).Code);
            hosts.Open(RemoteSide.Workflow).Revoke(Actor);
        }
        finally
        {
            hosts.Workflow.Release.TrySetResult();
        }
        await Assert.ThrowsAsync<RemoteTrustException>(() => pending);
        Assert.False(workflow.Active);
        Assert.Throws<RemoteTrustException>(() => workflow.Authenticate(original, Publish));
        Assert.DoesNotContain(workflow.History(), row => row.Id == change && row.Outcome == "confirmed");
        business.Revoke(Actor);
        hosts.Workflow.Fault = "";
        await business.PairAsync(workflow.Invite(Actor, Window, Life));
        await Assert.ThrowsAsync<RemoteTrustException>(() => business.RotateAsync(change, Actor, Window, Life));
        workflow.Authenticate(business.Credential(Publish), Publish);
        Assert.Throws<RemoteTrustException>(() => workflow.Authenticate(original, Publish));
    }

    private sealed class ControlledClock : TimeProvider
    {
        private long _ticks = DateTimeOffset.UtcNow.UtcTicks;
        /// <inheritdoc/>
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        /// <summary>Advances both authorities without sleeping.</summary>
        /// <param name="delta">Elapsed test interval.</param>
        public void Advance(TimeSpan delta) => Interlocked.Add(ref _ticks, delta.Ticks);
    }

    private sealed class Hosts : IAsyncDisposable
    {
        /// <summary>Owns all temporary state and key rings for one independent test.</summary>
        public DirectoryInfo Directory { get; } = System.IO.Directory.CreateTempSubdirectory("remote-trust-");
        /// <summary>Hosts the enrollment authority for this trial.</summary>
        public Endpoint Workflow { get; } = new();
        /// <summary>Hosts two applications within a single enrollment.</summary>
        public Endpoint Business { get; } = new();
        /// <summary>Hosts a second server and certificate for isolation tests.</summary>
        public Endpoint? Finance
        {
            get; set;
        }
        /// <summary>Supplies the same deterministic UTC authority to both peers.</summary>
        public ControlledClock Clock { get; } = new();

        /// <summary>Reopens a host with its own original key ring and persisted state.</summary>
        /// <param name="side">Local direction of verification.</param>
        /// <param name="server">Independent business identity.</param>
        /// <param name="folder">Optional fresh replica folder.</param>
        /// <param name="digest">Optional conflicting installation digest.</param>
        /// <param name="duplicate">Whether to offer an ambiguous grant.</param>
        /// <param name="inbound">Optional host-local listener for a restart check.</param>
        /// <param name="serviceId">Override only the service ID of the application grant on restart.</param>
        /// <returns>The reopened local registration.</returns>
        public RemoteTrust Open(RemoteSide side, string server = "people", string? folder = null, string? digest = null,
            bool duplicate = false, Uri? inbound = null, string? serviceId = null)
        {
            var peer = server == "finance" ? Finance! : Business;
            var prefix = server == "alias" ? "people" : server;
            var path = Directory.CreateSubdirectory(folder ?? $"{side}-{server}");
            var keys = DataProtectionProvider.Create(path.CreateSubdirectory("keys"));
            return new RemoteTrust(path.CreateSubdirectory("trust").FullName, keys, side, "test", server,
                new(Workflow.Address, "private/"), new(peer.Address, prefix + "/"),
                server == "finance" ? [Expenses] : duplicate ? [Apply, Apply] :
                    [Apply with { ServiceId = serviceId ?? Apply.ServiceId }, Approve, Publish],
                digest ?? new string('a', 64), Clock, side == RemoteSide.Workflow ? peer.Pin : Workflow.Pin, inbound);
        }

        /// <summary>Starts the independently registered peers on private listeners.</summary>
        /// <returns>Completion when all enrollment routes are ready.</returns>
        public async Task StartAsync()
        {
            await Workflow.StartAsync(Open(RemoteSide.Workflow), Finance == null ? null : Open(RemoteSide.Workflow, "finance"),
                Open(RemoteSide.Workflow, "alias"));
            await Business.StartAsync(Open(RemoteSide.Business));
            if (Finance != null)
            {
                await Finance.StartAsync(Open(RemoteSide.Business, "finance"));
            }
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            await Workflow.DisposeAsync();
            await Business.DisposeAsync();
            if (Finance != null)
            {
                await Finance.DisposeAsync();
            }
            Directory.Delete(recursive: true);
        }
    }

    private sealed class Endpoint : IAsyncDisposable
    {
        private readonly TcpListener _reserved = new(IPAddress.Loopback, 0);
        private readonly CngKey? _key;
        private readonly X509Certificate2 _certificate;
        private WebApplication? _application;

        /// <summary>Reserves an ephemeral port and a private short-lived test key.</summary>
        public Endpoint()
        {
            _reserved.Start();
            Address = new Uri($"https://127.0.0.1:{((IPEndPoint)_reserved.LocalEndpoint).Port}/");
            if (OperatingSystem.IsWindows())
            {
                _key = CngKey.Create(CngAlgorithm.ECDsaP256, "rps-trust-" + Guid.NewGuid().ToString("N"),
                    new CngKeyCreationParameters { KeyUsage = CngKeyUsages.Signing, ExportPolicy = CngExportPolicies.None });
            }
            using var signer = _key == null || !OperatingSystem.IsWindows()
                ? ECDsa.Create(ECCurve.NamedCurves.nistP256) : new ECDsaCng(_key);
            var request = new CertificateRequest("CN=127.0.0.1", signer, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            _certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(15));
        }

        /// <summary>Gets the private loopback listener address.</summary>
        public Uri Address
        {
            get;
        }
        /// <summary>Reads the SHA-256 digest of this listener’s certificate.</summary>
        public string Pin => _certificate.GetCertHashString(HashAlgorithmName.SHA256);
        /// <summary>Holds the primary enrollment on this listener.</summary>
        public RemoteTrust Trust { get; private set; } = null!;
        /// <summary>Selects at most one intentional transport fault.</summary>
        public string Fault { get; set; } = "";
        /// <summary>Counts unwanted attempts to follow a redirect.</summary>
        public int Redirects
        {
            get; private set;
        }

        /// <summary>Signals a proof waiting at the receiver before dispatch.</summary>
        public TaskCompletionSource Confirming { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>Resumes the blocked proof after the operator intervention.</summary>
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Exercises real TLS and the installed enrollment routes.</summary>
        /// <param name="trust">Primary peer on this listener.</param>
        /// <param name="other">Optional second independent server registration.</param>
        /// <param name="alias">Optional conflicting declaration of a registered address.</param>
        /// <returns>Completion when Kestrel is accepting private requests.</returns>
        public async Task StartAsync(RemoteTrust trust, RemoteTrust? other = null, RemoteTrust? alias = null)
        {
            Trust = trust;
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, Address.Port, x => x.UseHttps(_certificate)));
            _application = builder.Build();
            _application.Use(async (context, next) =>
            {
                var path = context.Request.Path.Value!;
                if (path == "/forbidden")
                {
                    Redirects++;
                    context.Response.StatusCode = 204;
                    return;
                }
                if (Fault == "redirect" && path.EndsWith("/callback", StringComparison.Ordinal))
                {
                    context.Response.Redirect("/forbidden", false, true);
                    return;
                }
                if (Fault == "pause" && path.EndsWith("/confirm", StringComparison.Ordinal))
                {
                    Confirming.TrySetResult();
                    await Release.Task.WaitAsync(context.RequestAborted);
                }
                if (Fault == "wrong-proof" && path.EndsWith("/confirm", StringComparison.Ordinal))
                {
                    context.Request.Headers.Authorization = "Bearer " + Guid.NewGuid().ToString("N") + "." + new string('b', 64);
                }
                await next(context);
                if (context.Response.StatusCode == 204 && Fault == "lose-" + path.Split('/')[^1])
                {
                    context.Response.StatusCode = 503;
                }
            });
            _application.MapRemoteEnrollment(trust);
            if (other != null)
            {
                _application.MapRemoteEnrollment(other);
            }
            Assert.Throws<RemoteTrustException>(() => _application.MapRemoteEnrollment(trust));
            if (alias != null)
            {
                Assert.Throws<RemoteTrustException>(() => _application.MapRemoteEnrollment(alias));
            }
            _reserved.Stop();
            await _application.StartAsync();
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            _reserved.Dispose();
            if (_application != null)
            {
                await _application.DisposeAsync();
            }
            _certificate.Dispose();
            if (OperatingSystem.IsWindows() && _key != null)
            {
                _key.Delete();
                _key.Dispose();
            }
        }
    }
}

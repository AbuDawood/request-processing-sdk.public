using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace RequestProcessing.Core.RemoteCapability.UnitTests.Dispatch;

/// <summary>Exercises the native credential boundary through two independently enrolled HTTPS listeners.</summary>
public sealed class InvocationTests
{
    private const string App = "leave";
    private const string Service = "requests";
    private const string Server = "people";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private static RemoteCall Call() => new("request-1", Guid.NewGuid().ToString("N"), Guid.NewGuid(),
        Guid.NewGuid(), "submit-1", "trace-1");
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Two otherwise identical services must acquire independent native credentials.</summary>
    /// <returns>Completion after both credentials have been acquired and the first has been reused.</returns>
    [Fact]
    public async Task TokenCachePartitionsSiblingServices()
    {
        var issuer = new Issuer();
        var cache = new RemoteTokenCache(issuer, issuer);
        var first = new RemoteTokenTarget("test", Server, new Uri("https://people.example/"), Grant("search"));
        var other = first with
        {
            Grant = first.Grant with
            {
                ServiceId = "exceptions"
            }
        };
        var original = await cache.ResolveAsync(first, null, default);
        Assert.NotSame(original, await cache.ResolveAsync(other, null, default));
        Assert.Same(original, await cache.ResolveAsync(first, null, default));
        Assert.Equal([first, other], issuer.Requests.Select(r => r.Target));
    }

    /// <summary>A late challenge cannot reopen a failed generation after the replacement also failed.</summary>
    /// <returns>Completion after confirming only a new independent request can acquire a third credential.</returns>
    [Fact]
    public async Task LateChallengeAfterFinalRefusalCannotCauseAnotherRefresh()
    {
        var issuer = new Issuer();
        var cache = new RemoteTokenCache(issuer, issuer);
        var target = new RemoteTokenTarget("test", Server, new Uri("https://people.example/"), Grant("search"));
        var original = await cache.ResolveAsync(target, null, default);
        var next = await cache.ResolveAsync(target, original.Version, default);
        await cache.RejectAsync(target, next.Version, default);
        await FailureAsync(RemoteError.Unauthorized, () => cache.ResolveAsync(target, original.Version, default));
        Assert.Equal(2, issuer.Requests.Count);
        Assert.Equal("v3", (await cache.ResolveAsync(target, null, default)).Version);
        Assert.Equal([null, "v1", "v2"], issuer.Requests.Select(r => r.Rejected));
    }

    /// <summary>Several calls reject the same generation, including one after the replacement is already in use.</summary>
    /// <returns>Completion after verifying each dispatched read against both transport frames.</returns>
    [Fact]
    public async Task ConcurrentRejectionsShareOneRefreshAndKeepTheNewerCredential()
    {
        await using var pair = new Pair();
        await pair.StartAsync();
        var arrived = Signal();
        var late = Signal();
        var count = 0;
        var calls = Enumerable.Range(0, 4).Select(_ => Call()).ToArray();
        pair.Issuer.Accept = async (version, ct) =>
        {
            if (version != "v1")
                return true;
            if (Interlocked.Increment(ref count) == calls.Length)
            {
                arrived.SetResult();
                await late.Task.WaitAsync(Limit, ct);
            }
            else
            {
                await arrived.Task.WaitAsync(Limit, ct);
            }
            return false;
        };

        var reads = calls.Select(c => pair.Client.InvokeAsync(pair.Read, "filter", c)).ToArray();
        try
        {
            await arrived.Task.WaitAsync(Limit);
            var first = await Task.WhenAny(reads).WaitAsync(Limit);
            Assert.Equal("filter", await first);
        }
        finally
        {
            late.TrySetResult();
        }
        Assert.All(await Task.WhenAll(reads), result => Assert.Equal("filter", result));
        Assert.Equal([null, "v1"], pair.Issuer.Requests.Select(x => x.Rejected));
        Assert.All(pair.Issuer.Requests, r => Assert.Equal(new RemoteTokenTarget("test", Server,
            pair.Workflow.Business, Grant("search")), r.Target));
        Assert.Equal(calls.Length * 2, pair.Issuer.Frames.Select(f => f.Delivery).Distinct().Count());
        foreach (var call in calls)
        {
            var frames = pair.Issuer.Frames.Where(f => f.Call == call).ToArray();
            Assert.Equal(2, frames.Length);
            Assert.Equal(frames[0].Digest, frames[1].Digest);
            Assert.Equal(frames[0].Body, frames[1].Body);
            var dispatched = Assert.Single(pair.Log.Invocations, i => i.Call == call);
            Assert.Equal(Service, dispatched.Caller.ServiceId);
            Assert.Equal(frames[1].Delivery, dispatched.DeliveryId);
            Assert.Equal(frames[1].Digest, dispatched.InputDigest);
        }
    }

    /// <summary>A repeated challenge ends a read. The client never replays a mutation, even before dispatch.</summary>
    /// <param name="write">Selects a mutation instead of a safe read.</param>
    /// <returns>Completion after a separate authorized operation acquires a new version.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectionStopsAndRetiresOnlyTheRejectedGeneration(bool write)
    {
        await using var pair = new Pair();
        await pair.StartAsync();
        var binding = write ? pair.Write : pair.Read;
        var rejected = Call();
        pair.Issuer.Accept = (_, _) => Task.FromResult(false);
        await FailureAsync(RemoteError.Unauthorized, () => pair.Client.InvokeAsync(binding, "first", rejected));
        Assert.Equal(write ? 1 : 2, pair.Issuer.Frames.Count);
        Assert.All(pair.Issuer.Frames, frame => Assert.Equal(rejected, frame.Call));
        Assert.Empty(pair.Log.Invocations);
        Assert.Equal(0, pair.Issuer.Foreign);

        pair.Issuer.Accept = (version, _) => Task.FromResult(version == (write ? "v2" : "v3"));
        var next = Call();
        Assert.Equal("next", await pair.Client.InvokeAsync(binding, "next", next));
        string?[] versions = write ? [null, "v1"] : [null, "v1", "v2"];
        Assert.Equal(versions, pair.Issuer.Requests.Select(r => r.Rejected));
        Assert.Equal(versions.Length, pair.Issuer.Frames.Count);
        Assert.Equal(next, Assert.Single(pair.Log.Invocations).Call);
    }

    /// <summary>A handler's 401 lacks the pre-dispatch proof. Only an independent receipt read may retry.</summary>
    /// <returns>Completion after reconciling a committed effect with the original digest and no second write.</returns>
    [Fact]
    public async Task DownstreamChallengeCannotRepeatAReadOrAnEffect()
    {
        await using var pair = new Pair();
        await pair.StartAsync();
        pair.Log.RejectAfterDispatch = true;
        await FailureAsync(RemoteError.Unauthorized, () => pair.Client.InvokeAsync(pair.Read, "filter", Call()));
        var call = Call();
        await FailureAsync(RemoteError.Unauthorized, () => pair.Client.InvokeAsync(pair.Write, "decision", call));
        Assert.Equal(2, pair.Log.Invocations.Count);
        Assert.Equal(2, pair.Issuer.Frames.Count);
        pair.Issuer.Accept = (version, _) => Task.FromResult(version != "v3");
        Assert.Equal("decision", await pair.Client.ReadReceiptAsync(pair.Write, "decision", call));
        Assert.Equal(["invoke", "invoke", "receipt", "receipt"], pair.Issuer.Requests.Select(x => x.Target.Grant.Scope));
        var lookups = pair.Issuer.Frames.Skip(2).ToArray();
        Assert.Equal(2, lookups.Length);
        Assert.All(lookups, f =>
        {
            Assert.Null(f.Body);
            Assert.Equal(call, f.Call);
            Assert.Equal(pair.Issuer.Frames.ElementAt(1).Digest, f.Digest);
        });
        Assert.NotEqual(lookups[0].Delivery, lookups[1].Delivery);
        await FailureAsync(RemoteError.Conflict, () => pair.Client.ReadReceiptAsync(pair.Write, "changed", call));
        Assert.Single(pair.Log.Invocations, i => i.Call == call);
    }

    /// <summary>A committed command with an oversized reply stays uncertain without repeating the effect.</summary>
    /// <param name="kibibytes">Result size exceeding the encoded envelope or the result body itself.</param>
    /// <returns>Completion after checking the original effect and single delivery over HTTPS.</returns>
    [Theory]
    [InlineData(100)]
    [InlineData(140)]
    public async Task OversizedReplyAfterCommitRequiresReconciliation(int kibibytes)
    {
        await using var pair = new Pair();
        await pair.StartAsync();
        pair.Log.CommandResult = new string('x', kibibytes * 1024);
        var call = Call();
        await FailureAsync(RemoteError.Unavailable, () => pair.Client.InvokeAsync(pair.Write, "decision", call));
        var effect = Assert.Single(pair.Log.Invocations);
        Assert.Equal(call, effect.Call);
        Assert.Equal(effect.DeliveryId, Assert.Single(pair.Issuer.Frames).Delivery);
        Assert.NotNull(pair.Log.Receipt);
        Assert.Equal(call.IdempotencyKey, pair.Log.Receipt.Key);
        Assert.Equal(kibibytes * 1024, pair.Log.Receipt.Result.Length);
    }

    /// <summary>Verifies native scheme exclusivity, authenticated peer identity and live revocation at both ends.</summary>
    /// <returns>Completion after proving a 403 does not renew credentials and a disabled grant cannot send.</returns>
    [Fact]
    public async Task WrongPeerAndRevokedApplicationNeverDowngradeOrRetry()
    {
        await using var pair = new Pair();
        await pair.StartAsync();
        using var builtIn = new RemoteClient(pair.Workflow);
        await FailureAsync(RemoteError.Unauthorized, () => builtIn.DiscoverAsync(App));
        Assert.Equal(1, pair.Issuer.Foreign);
        pair.Issuer.Peer = "finance";
        await FailureAsync(RemoteError.Forbidden, () => pair.Client.InvokeAsync(pair.Read, "filter", Call()));
        pair.Issuer.Peer = Server;
        pair.Business.DisableApplication(App, "operator");
        await FailureAsync(RemoteError.Forbidden, () => pair.Client.InvokeAsync(pair.Write, "decision", Call()));
        pair.Workflow.DisableApplication(App, "operator");
        await FailureAsync(RemoteError.Forbidden, () => pair.Client.InvokeAsync(pair.Write, "another", Call()));
        Assert.Equal(2, pair.Issuer.Requests.Count);
        Assert.Equal(2, pair.Issuer.Frames.Count);
        Assert.Equal(1, pair.Issuer.Foreign);
        Assert.Empty(pair.Log.Invocations);
    }

    /// <summary>Checks the sending grant after a renewal completes.</summary>
    /// <returns>Completion once revocation has prevented the second transport attempt.</returns>
    [Fact]
    public async Task RevocationDuringRefreshPreventsTransmission()
    {
        await using var pair = new Pair();
        await pair.StartAsync();
        pair.Issuer.Accept = (version, _) => Task.FromResult(version != "v1");
        pair.Issuer.BeforeIssue = (rejected, _) =>
        {
            if (rejected != null)
                pair.Workflow.DisableApplication(App, "operator");
            return Task.CompletedTask;
        };
        await FailureAsync(RemoteError.Forbidden, () => pair.Client.InvokeAsync(pair.Read, "filter", Call()));
        Assert.Equal(2, pair.Issuer.Requests.Count);
        Assert.Single(pair.Issuer.Frames);
        Assert.Empty(pair.Log.Invocations);
    }

    /// <summary>Rejects expired cached and replacement credentials, issuer failures and invalid token shapes.</summary>
    /// <returns>Completion once a fresh valid credential has restored service.</returns>
    [Fact]
    public async Task UnusableCredentialsNeverReachTheWire()
    {
        await using var pair = new Pair();
        await pair.StartAsync();
        Assert.Throws<RemoteFailure>(() => new RemoteServiceToken(" ", pair.Issuer.Now, new("Opaque", "invalid")));
        Assert.Throws<RemoteFailure>(() => new RemoteServiceToken("valid", pair.Issuer.Now, new("Opaque")));
        Assert.Equal("initial", await pair.Client.InvokeAsync(pair.Read, "initial", Call()));
        pair.Issuer.Now += pair.Issuer.Lifetime;
        pair.Issuer.Lifetime = TimeSpan.Zero;
        await FailureAsync(RemoteError.Unauthorized, () => pair.Client.InvokeAsync(pair.Read, "expired", Call()));
        pair.Issuer.BeforeIssue = (_, _) => throw new InvalidOperationException("issuer diagnostic");
        var failure = await Assert.ThrowsAsync<RemoteFailure>(() => pair.Client.InvokeAsync(pair.Read, "error", Call()));
        Assert.Equal(RemoteError.Unauthorized, failure.Error);
        Assert.DoesNotContain("issuer diagnostic", failure.ToString());
        Assert.Single(pair.Issuer.Frames);
        Assert.Equal(0, pair.Issuer.Foreign);
        pair.Issuer.BeforeIssue = null;
        pair.Issuer.Lifetime = TimeSpan.FromHours(1);
        Assert.Equal("renewed", await pair.Client.InvokeAsync(pair.Read, "renewed", Call()));
        Assert.Equal(4, pair.Issuer.Requests.Count);
        Assert.Equal(2, pair.Log.Invocations.Count);
    }

    /// <summary>A fresh opaque value cannot silently reuse the generation the peer just rejected.</summary>
    /// <returns>Completion after a denied refresh with no second delivery or alternate login.</returns>
    [Fact]
    public async Task ReissuedGenerationCannotAuthorizeAnotherDelivery()
    {
        await using var pair = new Pair();
        await pair.StartAsync();
        pair.Issuer.RepeatVersion = true;
        pair.Issuer.Accept = (_, _) => Task.FromResult(false);
        await FailureAsync(RemoteError.Unauthorized, () => pair.Client.InvokeAsync(pair.Read, "filter", Call()));
        Assert.Equal([null, "v1"], pair.Issuer.Requests.Select(r => r.Rejected));
        Assert.Single(pair.Issuer.Frames);
        Assert.Equal(0, pair.Issuer.Foreign);
        Assert.Empty(pair.Log.Invocations);
    }

    /// <summary>Discovery alone cannot select a reader, change a release pin or widen lookup permissions.</summary>
    /// <returns>Completion after denied approvals and malformed calls have left no invocation traffic.</returns>
    [Fact]
    public async Task InvalidSelectionCannotReachTheIssuer()
    {
        await using var pair = new Pair();
        await pair.StartAsync();
        var manifest = await pair.Client.DiscoverAsync(App);
        var pin = pair.Read.Pin;
        var bindings = new RemoteBindings();
        Assert.Throws<RemoteFailure>(() => bindings.Approve<string, string>(pair.Workflow, manifest, pin, _ => false));
        Assert.Throws<RemoteFailure>(() => bindings.Approve<int, string>(pair.Workflow, manifest, pin, _ => true));
        Assert.Throws<RemoteFailure>(() => bindings.Approve<string, string>(pair.Workflow, manifest,
            pin with
            {
                Caller = pin.Caller with
                {
                    Application = "other"
                }
            }, _ => true));
        Assert.Throws<RemoteFailure>(() => bindings.Approve<string, string>(pair.Workflow, manifest,
            pin with
            {
                Address = new Uri(pair.Workflow.Business, "other/")
            }, _ => true));
        Assert.Equal(RemoteError.Conflict, Assert.Throws<RemoteFailure>(() =>
            bindings.Approve<string, string>(pair.Workflow, manifest,
                pin with
                {
                    Caller = pin.Caller with
                    {
                        ServiceId = "another"
                    }
                }, _ => true)).Error);
        Assert.Null(bindings.At(pin.Caller, pin.Revision));
        bindings.Approve<string, string>(pair.Workflow, manifest, pin, _ => true);
        Assert.Throws<RemoteFailure>(() => bindings.Approve<string, string>(pair.Workflow, manifest,
            pin with
            {
                Publisher = "other"
            }, _ => true));
        Assert.Equal(pin, bindings.At(pin.Caller, pin.Revision));
        await FailureAsync(RemoteError.Invalid, () => pair.Client.InvokeAsync(pair.Read, "filter",
            Call() with
            {
                AttemptId = Guid.Empty
            }));
        await FailureAsync(RemoteError.Forbidden, () => pair.Client.ReadReceiptAsync(pair.Read, "filter", Call()));
        Assert.Empty(pair.Issuer.Requests);
        Assert.Empty(pair.Issuer.Frames);
    }

    /// <summary>Canceling one waiter cannot leak a login or block the next authorized acquisition.</summary>
    /// <returns>Completion once the issuer and canceled waiter have relinquished the cache entry.</returns>
    [Fact]
    public async Task CancellationWhileIssuingOrWaitingLeavesNoDispatch()
    {
        await using var pair = new Pair();
        await pair.StartAsync();
        using var owner = new CancellationTokenSource(Limit);
        using var waiter = new CancellationTokenSource(Limit);
        var entered = Signal();
        pair.Issuer.BeforeIssue = (_, ct) =>
        {
            entered.TrySetResult();
            return Task.Delay(Timeout.Infinite, ct);
        };
        var pending = pair.Client.InvokeAsync(pair.Read, "first", Call(), owner.Token);
        await entered.Task.WaitAsync(Limit);
        var queued = pair.Client.InvokeAsync(pair.Read, "queued", Call(), waiter.Token);
        waiter.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.False(pending.IsCompleted);
        owner.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Single(pair.Issuer.Requests);
        Assert.Empty(pair.Issuer.Frames);
        pair.Issuer.BeforeIssue = null;
        Assert.Equal("new", await pair.Client.InvokeAsync(pair.Read, "new", Call()));
    }

    private static async Task FailureAsync(RemoteError expected, Func<Task> action) =>
        Assert.Equal(expected, (await Assert.ThrowsAsync<RemoteFailure>(action)).Error);

    private static RemoteGrant Grant(string operation, string scope = "invoke") =>
        new(App, scope == "manifest" ? null : Service, RemoteDirection.ToBusiness, scope, operation, 1);

    private sealed class Journal
    {
        public ConcurrentQueue<RemoteInvocation> Invocations { get; } = new();
        public bool RejectAfterDispatch
        {
            get; set;
        }
        public string? CommandResult
        {
            get; set;
        }
        public ReceiptLookup<string>? Receipt
        {
            get; set;
        }
    }

    private sealed class Handler(Journal log) : IRemoteHandler<string, string>, IRemoteReceiptReader<string>
    {
        public Task<string> HandleAsync(string input, RemoteInvocation call, CancellationToken cancellationToken)
        {
            log.Invocations.Enqueue(call);
            if (call.Caller.Operation == "decide")
            {
                input = log.CommandResult ?? input;
                log.Receipt = new(call.IdempotencyKey, call.InputDigest, input);
            }
            if (log.RejectAfterDispatch)
                throw new RemoteFailure(RemoteError.Unauthorized);
            return Task.FromResult(input);
        }

        public Task<ReceiptLookup<string>?> ReadAsync(ReceiptRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(log.Receipt);
    }

    private sealed class Issuer : TimeProvider, IRemoteTokenSource
    {
        private sealed record Ticket(RemoteTokenTarget Target, string Peer, string Version, DateTimeOffset Until);
        private readonly ConcurrentDictionary<string, Ticket> tickets = new();
        private int version;
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
        public TimeSpan Lifetime { get; set; } = TimeSpan.FromHours(1);
        public string Peer { get; set; } = Server;
        public bool RepeatVersion
        {
            get; set;
        }
        public int Foreign;
        public ConcurrentQueue<(RemoteTokenTarget Target, string? Rejected)> Requests { get; } = new();
        public ConcurrentQueue<RemoteFrame> Frames { get; } = new();
        public Func<string, CancellationToken, Task<bool>> Accept { get; set; } = (_, _) => Task.FromResult(true);
        public Func<string?, CancellationToken, Task>? BeforeIssue
        {
            get; set;
        }

        public async Task<RemoteServiceToken> AcquireAsync(RemoteTokenTarget target, string? rejectedVersion,
            CancellationToken cancellationToken)
        {
            var generation = "manifest";
            if (target.Grant.Scope != "manifest")
            {
                Requests.Enqueue((target, rejectedVersion));
                if (BeforeIssue != null)
                    await BeforeIssue(rejectedVersion, cancellationToken);
                generation = RepeatVersion && rejectedVersion != null ? rejectedVersion : "v" + Interlocked.Increment(ref version);
            }
            var value = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var token = new RemoteServiceToken(generation, Now + Lifetime, new("Opaque", value));
            tickets[value] = new(target, Peer, generation, token.ExpiresAt);
            return token;
        }

        public async Task<string?> ValidateAsync(HttpRequest request, CancellationToken ct)
        {
            var header = request.Headers.Authorization.ToString();
            if (!header.StartsWith("Opaque ", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Foreign);
                return null;
            }
            if (!tickets.TryGetValue(header[7..], out var ticket))
                return null;
            var target = ticket.Target;
            if (ticket.Until <= Now || target.Environment != "test" || target.Server != Server ||
                target.Address.Authority != request.Host.Value || target.Grant.Direction != RemoteDirection.ToBusiness ||
                target.Address.AbsolutePath + RemoteEndpoints.PathFor(target.Grant) != request.Path.Value)
                return null;
            if (target.Grant.Scope == "invoke")
            {
                request.EnableBuffering();
                Frames.Enqueue(RemoteJson.Read<RemoteFrame>(await RemoteEndpoints.ReadAsync(request.Body, ct)));
                request.Body.Position = 0;
            }
            else if (target.Grant.Scope == "receipt")
            {
                Frames.Enqueue(RemoteJson.Read<RemoteFrame>(Convert.FromBase64String(request.Headers["X-Remote-Receipt"].ToString())));
            }
            return await Accept(ticket.Version, ct) ? ticket.Peer : null;
        }
    }

    private sealed class Native(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder, Issuer issuer) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Path.StartsWithSegments("/people/remote/v1/leave"))
                return AuthenticateResult.NoResult();
            var peer = await issuer.ValidateAsync(Request, Context.RequestAborted);
            if (peer == null)
                return AuthenticateResult.Fail("Credential rejected");
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, peer)], Scheme.Name));
            return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
        }
    }

    private sealed class Pair : IAsyncDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("rc-invoke-");
        private readonly Site workflow = new();
        private readonly Site business = new();
        public Issuer Issuer { get; } = new();
        public Journal Log { get; } = new();
        public RemoteTrust Workflow { get; private set; } = null!;
        public RemoteTrust Business { get; private set; } = null!;
        public RemoteClient Client { get; private set; } = null!;
        public RemoteBinding<string, string> Read { get; private set; } = null!;
        public RemoteBinding<string, string> Write { get; private set; } = null!;

        public async Task StartAsync()
        {
            var services = business.Builder.Services;
            services.AddSingleton(Issuer);
            services.AddSingleton(Log);
            services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, Native>("opaque", _ => { });
            var catalogue = services.AddRemoteCapability("test", Server, host => host.AddApplication(App, application => application.AddService(Service, app =>
            {
                app.Query<string, string, Handler>("search", 1, RestOperation.Search);
                app.Command<string, string, Handler, Handler>("decide", 1, RestOperation.Execute);
            })));
            RemoteTrust Open(RemoteSide side, string pin) => new(directory.CreateSubdirectory(side.ToString()).FullName,
                new EphemeralDataProtectionProvider(), side, "test", Server,
                new Uri(workflow.Address, "private/"), new Uri(business.Address, "people/"),
                [Grant("manifest", "manifest"), Grant("search"), Grant("decide"), Grant("decide", "receipt")],
                catalogue.Digest, loopbackCertificateSha256: pin);
            Workflow = Open(RemoteSide.Workflow, business.Pin);
            Business = Open(RemoteSide.Business, workflow.Pin);
            await workflow.StartAsync(Workflow);
            await business.StartAsync(Business);
            await Business.PairAsync(Workflow.Invite("operator", TimeSpan.FromMinutes(5), TimeSpan.FromHours(1)));
            Client = new RemoteClient(Workflow, new RemoteTokenCache(Issuer, Issuer));
            var manifest = await Client.DiscoverAsync(App);
            var bindings = new RemoteBindings();
            RemoteBinding<string, string> Bind(string operation)
            {
                var description = manifest.Operations.Single(d => d.Operation == operation);
                var pin = new RemotePin(new("test", Server, App, Service, operation, 1), Workflow.Business,
                    manifest.Digest, description.Digest, 1, "publisher");
                return bindings.Approve<string, string>(Workflow, manifest, pin, p => p == pin);
            }
            Read = Bind("search");
            Write = Bind("decide");
        }

        public async ValueTask DisposeAsync()
        {
            Client?.Dispose();
            await business.DisposeAsync();
            await workflow.DisposeAsync();
            directory.Delete(recursive: true);
        }
    }

    private sealed class Site : IAsyncDisposable
    {
        private readonly TcpListener reservation = new(IPAddress.Loopback, 0);
        private readonly CngKey? key;
        private readonly X509Certificate2 certificate;
        private WebApplication? application;
        public WebApplicationBuilder Builder { get; } = WebApplication.CreateSlimBuilder();
        public Uri Address
        {
            get;
        }
        public string Pin => certificate.GetCertHashString(HashAlgorithmName.SHA256);

        public Site()
        {
            reservation.Start();
            Address = new Uri($"https://127.0.0.1:{((IPEndPoint)reservation.LocalEndpoint).Port}/");
            if (OperatingSystem.IsWindows())
                key = CngKey.Create(CngAlgorithm.ECDsaP256, "rc-invoke-" + Guid.NewGuid().ToString("N"),
                    new CngKeyCreationParameters { KeyUsage = CngKeyUsages.Signing, ExportPolicy = CngExportPolicies.None });
            using var signer = key == null || !OperatingSystem.IsWindows()
                ? ECDsa.Create(ECCurve.NamedCurves.nistP256) : new ECDsaCng(key);
            var request = new CertificateRequest("CN=127.0.0.1", signer, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(15));
            Builder.Logging.ClearProviders();
            Builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, Address.Port, x => x.UseHttps(certificate)));
        }

        public async Task StartAsync(RemoteTrust trust)
        {
            application = Builder.Build();
            application.MapRemoteEnrollment(trust);
            if (trust.Side == RemoteSide.Business)
                application.MapRemoteCapabilityEndpoints(trust, new("opaque", principal => principal.Identity?.Name));
            reservation.Stop();
            await application.StartAsync();
        }

        public async ValueTask DisposeAsync()
        {
            reservation.Dispose();
            if (application != null)
                await application.DisposeAsync();
            certificate.Dispose();
            if (OperatingSystem.IsWindows() && key != null)
            {
                key.Delete();
                key.Dispose();
            }
        }
    }
}

using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace RequestProcessing.Core.RemoteCapability.UnitTests.Dispatch;

/// <summary>Exercises the public SDK through a fixed HTTPS gateway and two separately pinned HTTPS backends.</summary>
public sealed class GatewayTests
{
    private const string WorkflowEdge = "/integration/inbox/";
    private const string BusinessEdge = "/integration/staff/";
    private const string Enrollment = "remote/enrollment/v1/test/people/";
    private const string Manifest = "remote/v1/attendance/manifest";
    private const string Hours = "remote/v1/attendance/hours/approve/1/";
    private const string Payroll = "remote/v1/attendance/payroll/approve/1/";

    /// <summary>Pairs, rotates both ways and recovers the exact service's receipt after a lost gateway response.</summary>
    /// <returns>Completion after the three isolated HTTPS listeners and private trust files are removed.</returns>
    [Fact]
    public async Task AdvertisedPrefixesRouteToIndependentBackendsWithoutChangingServiceIdentity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = timeout.Token;
        var root = Directory.CreateTempSubdirectory("rc-gateway-");
        try
        {
            await using var edge = new Listener("/", host: "127.0.0.1");
            await using var inbox = new Listener("/internal/workflows/");
            await using var people = new Listener("/private/application/");
            var owner = new Owner();
            people.Builder.Services.AddSingleton(owner);
            var captured = new CallLog();
            people.Builder.Services.AddSingleton<ILogger<RemoteCatalogue>>(captured);
            var catalogue = people.Builder.Services.AddRemoteCapability("test", "people", server =>
                server.AddApplication("attendance", app =>
                {
                    foreach (var name in new[] { "hours", "payroll" })
                        app.AddService(name, service => service.Command<string, string, Handler, Handler>(
                            "approve", 1, RestOperation.Execute));
                }));

            RemoteGrant[] grants =
            [
                new("attendance", null, RemoteDirection.ToBusiness, "manifest", "manifest", 1),
                new("attendance", "hours", RemoteDirection.ToBusiness, "invoke", "approve", 1),
                new("attendance", "hours", RemoteDirection.ToBusiness, "receipt", "approve", 1),
                new("attendance", "payroll", RemoteDirection.ToBusiness, "invoke", "approve", 1),
                new("attendance", "payroll", RemoteDirection.ToBusiness, "receipt", "approve", 1)
            ];
            var workflowKeys = new EphemeralDataProtectionProvider();
            RemoteTrust Open(RemoteSide side, IDataProtectionProvider keys, Uri inbound) =>
                new(root.CreateSubdirectory(side.ToString()).FullName, keys, side, "test", "people",
                    new(edge.Address, WorkflowEdge), new(edge.Address, BusinessEdge), grants, catalogue.Digest,
                    loopbackCertificateSha256: edge.Pin, inbound: inbound);
            var workflow = Open(RemoteSide.Workflow, workflowKeys, inbox.Address);
            var business = Open(RemoteSide.Business, new EphemeralDataProtectionProvider(), people.Address);
            Assert.NotEqual(workflow.Business.Host, business.Inbound.Host);
            Assert.NotEqual(workflow.Workflow.Host, workflow.Inbound.Host);
            Assert.Equal(inbox.Address, workflow.Inbound);
            Assert.Equal(people.Address, business.Inbound);
            Assert.Equal(new Uri(edge.Address, BusinessEdge + Manifest), workflow.Target(Manifest));

            await inbox.StartAsync(app => app.MapRemoteEnrollment(workflow), ct);
            await people.StartAsync(app =>
            {
                app.MapRemoteEnrollment(business);
                app.MapRemoteCapabilityEndpoints(business);
            }, ct);
            using var toInbox = inbox.Connect();
            using var toPeople = people.Connect();
            var gateway = new Gateway(edge.Address, toInbox, toPeople);
            await edge.StartAsync(app => app.Run(gateway.ForwardAsync), ct);
            using var conflict = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            conflict.ExclusiveAddressUse = true;
            var collision = Assert.Throws<SocketException>(() => conflict.Bind(new IPEndPoint(IPAddress.Loopback, edge.Address.Port)));
            Assert.True(collision.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied);

            var window = TimeSpan.FromMinutes(2);
            var life = TimeSpan.FromHours(1);
            await business.PairAsync(workflow.Invite("operator", window, life), ct);
            Assert.True(workflow.Active && business.Active);
            Assert.Contains(WorkflowEdge + Enrollment + "pair", gateway.Forwarded);
            Assert.Contains(BusinessEdge + Enrollment + "callback", gateway.Forwarded);
            foreach (var peer in new[] { workflow, business })
            {
                var rotation = Guid.NewGuid();
                gateway.Next = peer == workflow ? Fault.WrongHost : Fault.WrongTarget;
                await Assert.ThrowsAsync<RemoteTrustException>(() => peer.RotateAsync(rotation, "operator", window, life, ct));
                Assert.Equal(HttpStatusCode.Forbidden, gateway.LastStatus);
                await peer.RotateAsync(rotation, "operator", window, life, ct);
            }
            Assert.Contains(WorkflowEdge + Enrollment + "confirm", gateway.Forwarded);
            Assert.Contains(BusinessEdge + Enrollment + "confirm", gateway.Forwarded);

            using var caller = new RemoteClient(workflow);
            foreach (var fault in new[] { Fault.WrongHost, Fault.WrongTarget })
            {
                gateway.Next = fault;
                await RejectAsync(RemoteError.Forbidden, () => caller.DiscoverAsync("attendance", ct));
            }
            gateway.Next = Fault.WrongPrefix;
            await RejectAsync(RemoteError.Unavailable, () => caller.DiscoverAsync("attendance", ct));
            Assert.Equal(HttpStatusCode.NotFound, gateway.LastStatus);
            gateway.Next = Fault.Redirect;
            await RejectAsync(RemoteError.Unavailable, () => caller.DiscoverAsync("attendance", ct));
            Assert.Equal(0, gateway.Unexpected);

            var manifest = await caller.DiscoverAsync("attendance", ct);
            var bindings = new RemoteBindings();
            RemoteBinding<string, string> Select(string service)
            {
                var description = manifest.Operations.Single(op => op.ServiceId == service && op.Operation == "approve");
                var pin = new RemotePin(new("test", "people", "attendance", service, "approve", 1),
                    workflow.Business, manifest.Digest, description.Digest, 1, "operator");
                return bindings.Approve<string, string>(workflow, manifest, pin, candidate => candidate == pin);
            }

            var hours = Select("hours");
            var payroll = Select("payroll");
            Assert.NotEqual(hours.Pin.Contract, payroll.Pin.Contract);
            Assert.Equal(new Uri(edge.Address, BusinessEdge), hours.Pin.Address);
            var call = new RemoteCall("private-employee", "private-key", Guid.NewGuid(), Guid.NewGuid(),
                "private-review", "private-trace");
            foreach (var fault in new[] { Fault.WrongHost, Fault.WrongTarget })
            {
                gateway.Next = fault;
                await RejectAsync(RemoteError.Forbidden, () => caller.InvokeAsync(hours, "private-input", call, ct));
                gateway.Next = fault;
                await RejectAsync(RemoteError.Forbidden, () => caller.ReadReceiptAsync(hours, "private-input", call, ct));
                Assert.Equal(HttpStatusCode.Forbidden, gateway.LastStatus);
            }
            Assert.Empty(owner.Calls);
            Assert.Empty(owner.Reads);
            Assert.Empty(captured.Messages);
            gateway.Next = Fault.WrongService;
            await RejectAsync(RemoteError.Conflict, () => caller.InvokeAsync(hours, "private-input", call, ct));
            Assert.Empty(owner.Calls);

            gateway.Next = Fault.LostReply;
            await RejectAsync(RemoteError.Unavailable, () => caller.InvokeAsync(hours, "private-input", call, ct));
            Assert.Equal(HttpStatusCode.OK, gateway.LastStatus);
            Assert.Equal("hours", Assert.Single(owner.Calls).ServiceId);
            await RejectAsync(RemoteError.Pending, () => caller.ReadReceiptAsync(payroll, "private-input", call, ct));
            Assert.Equal("payroll:private-input", await caller.InvokeAsync(payroll, "private-input", call, ct));

            Assert.Throws<RemoteTrustException>(() => Open(RemoteSide.Workflow, workflowKeys, new(inbox.Address, "wrong/")));
            var reopened = Open(RemoteSide.Workflow, workflowKeys, inbox.Address);
            using var restored = new RemoteClient(reopened);
            var history = new RemoteBindings([hours.Pin, payroll.Pin]);
            var current = await restored.DiscoverAsync("attendance", ct);
            foreach (var pin in new[] { hours.Pin, payroll.Pin })
            {
                var binding = history.Approve<string, string>(reopened, current, pin, candidate => candidate == pin);
                Assert.Equal(pin.Caller.ServiceId + ":private-input", await restored.ReadReceiptAsync(binding, "private-input", call, ct));
            }
            gateway.Next = Fault.WrongService;
            await RejectAsync(RemoteError.Conflict, () => restored.ReadReceiptAsync(hours, "private-input", call, ct));
            Assert.Equal(new[] { "hours", "payroll" }, owner.Calls.Select(c => c.ServiceId));
            Assert.Equal(new[] { "payroll", "hours", "payroll" }, owner.Reads.Select(r => r.ServiceId));
            Assert.Contains(captured.Messages, message => message.Contains("attendance hours approve v1 invoke", StringComparison.Ordinal));
            Assert.Contains(captured.Messages, message => message.Contains("attendance payroll approve v1 receipt", StringComparison.Ordinal));
            Assert.All(captured.Messages, message => Assert.DoesNotContain("private-", message));
            Assert.Contains(BusinessEdge + Hours + "receipt", gateway.Forwarded);
            Assert.Contains(BusinessEdge + Payroll + "receipt", gateway.Forwarded);
            Assert.Equal(0, gateway.Unexpected);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task RejectAsync(RemoteError expected, Func<Task> action)
    {
        var failure = await Assert.ThrowsAsync<RemoteFailure>(action);
        Assert.Equal(expected, failure.Error);
        Assert.DoesNotContain("private-", failure.ToString());
    }

    private sealed class CallLog : ILogger<RemoteCatalogue>
    {
        /// <summary>Captures SDK scopes and rendered operation events for the synthetic calls.</summary>
        public ConcurrentQueue<string> Messages { get; } = new();

        /// <inheritdoc />
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            Messages.Enqueue(state.ToString()!);
            return null;
        }

        /// <inheritdoc />
        public bool IsEnabled(LogLevel logLevel) => true;

        /// <inheritdoc />
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception));
    }

    private sealed class Owner
    {
        /// <summary>Records the service identity seen by each actual command handler.</summary>
        public ConcurrentQueue<RemoteCaller> Calls { get; } = new();
        /// <summary>Records authorized receipt reads separately from attempted calls.</summary>
        public ConcurrentQueue<RemoteCaller> Reads { get; } = new();
        /// <summary>Keeps distinct results even when both services see the same owner key.</summary>
        public ConcurrentDictionary<(RemoteCaller, string), ReceiptLookup<string>> Results { get; } = new();
    }

    private sealed class Handler(Owner owner) : IRemoteHandler<string, string>, IRemoteReceiptReader<string>
    {
        /// <inheritdoc />
        public Task<string> HandleAsync(string input, RemoteInvocation call, CancellationToken cancellationToken)
        {
            owner.Calls.Enqueue(call.Caller);
            var result = call.Caller.ServiceId + ":" + input;
            owner.Results.TryAdd((call.Caller, call.IdempotencyKey), new(call.IdempotencyKey, call.InputDigest, result));
            return Task.FromResult(result);
        }

        /// <inheritdoc />
        public Task<ReceiptLookup<string>?> ReadAsync(ReceiptRequest request, CancellationToken cancellationToken)
        {
            owner.Reads.Enqueue(request.Caller);
            owner.Results.TryGetValue((request.Caller, request.Call.IdempotencyKey), out var receipt);
            return Task.FromResult(receipt);
        }
    }

    private enum Fault
    {
        None, WrongHost, WrongTarget, WrongPrefix, WrongService, Redirect, LostReply
    }

    // The test gateway can forward only these literal SDK paths. Faults apply to the next exchange only.
    private sealed class Gateway(Uri address, HttpClient inbox, HttpClient people)
    {
        private static readonly HashSet<string> Routes =
        [
            WorkflowEdge + Enrollment + "pair", BusinessEdge + Enrollment + "callback",
            WorkflowEdge + Enrollment + "stage", WorkflowEdge + Enrollment + "confirm",
            BusinessEdge + Enrollment + "stage", BusinessEdge + Enrollment + "confirm",
            BusinessEdge + Manifest, BusinessEdge + Hours + "invoke", BusinessEdge + Hours + "receipt",
            BusinessEdge + Payroll + "invoke", BusinessEdge + Payroll + "receipt"
        ];

        private int unexpected;
        /// <summary>Counts requests to an unregistered destination, including any followed redirect.</summary>
        public int Unexpected => unexpected;
        /// <summary>Collects public paths only, without credentials, receipt frames or payloads.</summary>
        public ConcurrentQueue<string> Forwarded { get; } = new();
        /// <summary>Applies one deliberately incorrect gateway behavior to a single request.</summary>
        public volatile Fault Next;
        /// <summary>Exposes the real backend status before any simulated loss.</summary>
        public HttpStatusCode LastStatus
        {
            get; private set;
        }

        /// <summary>Forwards the original method, authentication, content and receipt header to one pinned backend.</summary>
        /// <param name="context">Incoming HTTPS exchange at the advertised address.</param>
        /// <returns>Completion after forwarding the response or a deliberate test failure.</returns>
        public async Task ForwardAsync(HttpContext context)
        {
            var request = context.Request;
            var response = context.Response;
            var path = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
            if (!request.IsHttps || request.Host.Value != address.Authority || path == null || !Routes.Contains(path))
            {
                Interlocked.Increment(ref unexpected);
                response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            var fault = Next;
            Next = Fault.None;
            if (fault == Fault.Redirect)
            {
                response.Redirect("/unregistered", permanent: false, preserveMethod: true);
                return;
            }

            var prefix = path.StartsWith(WorkflowEdge, StringComparison.Ordinal) ? WorkflowEdge : BusinessEdge;
            var backend = prefix == WorkflowEdge ? inbox : people;
            var target = path[prefix.Length..];
            var receipt = target.EndsWith("/receipt", StringComparison.Ordinal);
            var read = receipt || target == Manifest;
            if (request.Method != (read ? "GET" : "POST") || request.Headers.Authorization.Count != 1 ||
                request.Headers["X-Remote-Receipt"].Count != (receipt ? 1 : 0))
            {
                response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            if (fault == Fault.WrongPrefix)
                target = "wrong/" + target;
            if (fault == Fault.WrongTarget)
                target += "?extra=1";
            if (fault == Fault.WrongService)
                target = target.Replace("/hours/", "/payroll/", StringComparison.Ordinal);

            using var outgoing = new HttpRequestMessage(new HttpMethod(request.Method), target);
            if (fault == Fault.WrongHost)
            {
                outgoing.Headers.Host = address.Authority;
                outgoing.Headers.Add("X-Forwarded-Host", backend.BaseAddress!.Authority);
                outgoing.Headers.Add("X-Forwarded-Proto", "https");
            }
            outgoing.Headers.TryAddWithoutValidation("Authorization", request.Headers.Authorization.ToString());
            if (receipt)
                outgoing.Headers.Add("X-Remote-Receipt", request.Headers["X-Remote-Receipt"].ToString());
            var ct = context.RequestAborted;
            if (!read)
            {
                var length = request.ContentLength;
                if (length is not (> 0 and <= 131072) || request.ContentType != "application/json")
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }
                var bytes = new byte[length.Value];
                await request.Body.ReadExactlyAsync(bytes, ct);
                outgoing.Content = new ByteArrayContent(bytes);
                outgoing.Content.Headers.ContentType = new("application/json");
            }
            using var result = await backend.SendAsync(outgoing, ct);
            Forwarded.Enqueue(path);
            LastStatus = result.StatusCode;
            if (fault == Fault.LostReply)
            {
                response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }
            response.StatusCode = (int)result.StatusCode;
            if (result.Content.Headers.ContentType != null)
                response.ContentType = result.Content.Headers.ContentType.ToString();
            if (result.StatusCode != HttpStatusCode.NoContent)
                await result.Content.CopyToAsync(response.Body, ct);
        }
    }

    private sealed class Listener : IAsyncDisposable
    {
        private readonly TcpListener reservation = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2 certificate;
        private WebApplication? application;

        /// <summary>Reserves a private port and creates a short-lived certificate without changing machine trust.</summary>
        /// <param name="prefix">Fixed path on this listener.</param>
        /// <param name="host">Loopback name or numeric address to advertise for this listener.</param>
        public Listener(string prefix, string host = "localhost")
        {
            reservation.Start();
            Address = new Uri($"https://{host}:{((IPEndPoint)reservation.LocalEndpoint).Port}{prefix}");
            using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=127.0.0.1", signer, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            names.AddDnsName("localhost");
            request.CertificateExtensions.Add(names.Build());
            using var issued = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
            var bytes = issued.Export(X509ContentType.Pfx);
            try
            {
                certificate = X509CertificateLoader.LoadPkcs12(bytes, null, X509KeyStorageFlags.UserKeySet);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
            Builder.Configuration.Sources.Clear();
            Builder.Logging.ClearProviders();
            Builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, Address.Port, x => x.UseHttps(certificate)));
        }

        /// <summary>Exposes this host's independent service registrations.</summary>
        public WebApplicationBuilder Builder { get; } = WebApplication.CreateSlimBuilder();
        /// <summary>Gets the exact loopback HTTPS address and prefix.</summary>
        public Uri Address
        {
            get;
        }
        /// <summary>Gets the one allowed certificate fingerprint.</summary>
        public string Pin => certificate.GetCertHashString(HashAlgorithmName.SHA256);

        /// <summary>Creates a client for only the configured test backend certificate.</summary>
        /// <returns>A pinned HTTPS client without proxy, cookies or redirects.</returns>
        public HttpClient Connect()
        {
            var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false };
            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 &&
                cert?.GetCertHashString(HashAlgorithmName.SHA256) == Pin;
            return new HttpClient(handler) { BaseAddress = Address, Timeout = TimeSpan.FromSeconds(10) };
        }

        /// <summary>Starts this real HTTPS endpoint after attaching all of its private routes.</summary>
        /// <param name="configure">Listener-specific route declarations.</param>
        /// <param name="ct">Setup deadline.</param>
        /// <returns>Completion after Kestrel binds the reserved port.</returns>
        public async Task StartAsync(Action<WebApplication> configure, CancellationToken ct)
        {
            application = Builder.Build();
            configure(application);
            reservation.Stop();
            await application.StartAsync(ct);
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            reservation.Dispose();
            try
            {
                if (application != null)
                    await application.DisposeAsync();
            }
            finally
            {
                certificate.Dispose();
            }
        }
    }
}

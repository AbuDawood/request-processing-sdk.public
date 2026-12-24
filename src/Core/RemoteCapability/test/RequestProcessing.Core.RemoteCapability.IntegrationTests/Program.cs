using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace RequestProcessing.Core.RemoteCapability.IntegrationTests;

/// <summary>Runs the standalone package consumer against a modular application and a restarted HTTPS service.</summary>
internal static partial class Program
{
    private sealed record Hosts(Uri Workflow, Uri Business, string WorkflowPin, string BusinessPin, string Manifest);
    private sealed record Retained(RemotePin Pin, RemoteCall Call, Decision Input);

    private static void Require(bool condition, [CallerLineNumber] int line = 0, [CallerFilePath] string path = "")
    {
        if (!condition)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} {line}");
        }
    }

    private static async Task<int> Main(string[] args)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            Require(args.Length is 1 or 2 && Path.IsPathFullyQualified(args[0]));
            var directory = new DirectoryInfo(args[0]);
            Require(directory.Parent != null && !directory.FullName.StartsWith(@"\\", StringComparison.Ordinal));
            for (var node = directory; node != null; node = node.Parent)
            {
                Require(node.LinkTarget == null && (!node.Exists || (node.Attributes & FileAttributes.ReparsePoint) == 0));
            }
            if (args.Length == 2)
            {
                Require(args[1] is "serve" or "recover" && Console.IsInputRedirected);
                await ServeAsync(directory.FullName, args[1], timeout.Token);
                return 0;
            }
            directory.Create();
            Require(!directory.EnumerateFileSystemInfos().Any());
            using var guard = new FileStream(Path.Combine(directory.FullName, "trial.lock"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await VerifyAsync(directory.FullName, timeout.Token);
            return 0;
        }
        catch (Exception error)
        {
            // A child must never echo the invitation, owner data, credential or path in its diagnostic.
            var frame = new StackTrace(error, true).GetFrames().FirstOrDefault(x =>
                x.GetMethod()?.Name != nameof(Require) && Path.GetFileName(x.GetFileName()) is "Program.cs" or "DecisionService.cs");
            Console.Error.WriteLine($"FAIL consumer error={error.GetType().Name} line={frame?.GetFileLineNumber()}");
            return 1;
        }
    }

    private static void Save<T>(string path, IDataProtector protector, T data)
    {
        var encrypted = protector.Protect(JsonSerializer.SerializeToUtf8Bytes(data));
        var temp = path + ".pending";
        using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(encrypted);
            file.Flush(true);
        }
        File.Move(temp, path, overwrite: true);
    }

    private static T Load<T>(string path, IDataProtector protector) =>
        JsonSerializer.Deserialize<T>(protector.Unprotect(File.ReadAllBytes(path))) ?? throw new InvalidDataException();

    private static IDataProtectionProvider Keys(string path) => DataProtectionProvider.Create(
        Directory.CreateDirectory(Path.Combine(path, "keys")), settings =>
        {
            settings.SetApplicationName("remote-consumer");
            if (OperatingSystem.IsWindows())
            {
                settings.ProtectKeysWithDpapi();
            }
        });

    private static X509Certificate2 Certificate(string path, IDataProtectionProvider keys, bool create)
    {
        var file = Path.Combine(path, "identity.bin");
        var protector = keys.CreateProtector("example.identity");
        if (create)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(15));
            var pfx = certificate.Export(X509ContentType.Pfx);
            try
            {
                File.WriteAllBytes(file, protector.Protect(pfx));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pfx);
            }
        }
        var bytes = protector.Unprotect(File.ReadAllBytes(file));
        try
        {
            return X509CertificateLoader.LoadPkcs12(bytes, null, X509KeyStorageFlags.UserKeySet);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static WebApplicationBuilder Listener(int port, X509Certificate2 certificate)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Limits.MaxRequestBodySize = 128 * 1024;
            server.Listen(IPAddress.Loopback, port, endpoint => endpoint.UseHttps(certificate));
        });
        return builder;
    }

    private static RemoteTrust Trust(string path, IDataProtectionProvider keys, RemoteSide side, Hosts hosts) =>
        new(Path.Combine(path, "trust"), keys, side, Zone, Server, hosts.Workflow, hosts.Business, Grants(), hosts.Manifest,
            loopbackCertificateSha256: side == RemoteSide.Workflow ? hosts.BusinessPin : hosts.WorkflowPin);

    private static HttpClient PrivateClient(Uri address, string certificate)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
            (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 &&
            cert?.GetCertHashString(HashAlgorithmName.SHA256) == certificate;
        return new HttpClient(handler) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(5) };
    }

    private static (Owner Owner, FailingSink Sink) Configure(IServiceCollection services, string path,
        IDataProtectionProvider keys, Hosts hosts)
    {
        var owner = new Owner(path, keys);
        var sink = new FailingSink();
        services.AddSingleton(owner);
        services.AddSingleton<ILogger<RemoteCatalogue>>(sink);
        services.AddScoped(_ => PrivateClient(hosts.Workflow, hosts.WorkflowPin));
        Require(Declare(services).Digest == hosts.Manifest);
        return (owner, sink);
    }

    private static async Task ServeAsync(string root, string mode, CancellationToken ct)
    {
        var path = Path.Combine(root, "business");
        var keys = Keys(path);
        var hosts = Load<Hosts>(Path.Combine(path, "hosts.bin"), keys.CreateProtector("example.hosts"));
        using var certificate = Certificate(path, keys, false);
        Require(certificate.GetCertHashString(HashAlgorithmName.SHA256) == hosts.BusinessPin);
        var builder = Listener(hosts.Business.Port, certificate);
        var (owner, sink) = Configure(builder.Services, path, keys, hosts);
        var trust = Trust(path, keys, RemoteSide.Business, hosts);
        await using var app = builder.Build();
        int aborted = 0;
        var methods = new HashSet<string>(StringComparer.Ordinal);
        app.Use(async (context, next) =>
        {
            var route = context.Request.Path.Value!;
            if (route.StartsWith("/people/remote/v1/attendance/", StringComparison.Ordinal))
            {
                lock (methods)
                {
                    methods.Add(context.Request.Method);
                }
            }
            if (mode == "serve" && route == $"/people/remote/v1/{App}/{Reviews}/{Close}/1/invoke")
            {
                // Interrupt the real connection only after the completed owner and SDK response has been buffered.
                var response = context.Response;
                var body = response.Body;
                await using var buffered = new MemoryStream();
                response.Body = buffered;
                try
                {
                    await next(context);
                    Require(response.StatusCode == 200 && buffered.Length > 0 && owner.Current(LostSubject).Status == "closed");
                    Interlocked.Increment(ref aborted);
                    context.Abort();
                }
                finally
                {
                    response.Body = body;
                }
                return;
            }
            await next(context);
        });
        app.MapRemoteEnrollment(trust);
        app.MapRemoteCapabilityEndpoints(trust);
        await app.StartAsync(ct);
        if (mode == "serve")
        {
            Require(!trust.Active);
            var token = await Console.In.ReadLineAsync(ct) ?? throw new InvalidDataException();
            await trust.PairAsync(new RemoteInvitation(token), ct);
        }
        Require(trust.Active && trust.History().Count(e => e.Outcome == "active") == 1);
        Console.WriteLine("READY");
        Require(await Console.In.ReadLineAsync(ct) == "stop");
        await app.StopAsync(ct);
        Require(mode == "serve" ? aborted == 1 && methods.SetEquals(["GET", "POST", "PUT", "DELETE"])
            : aborted == 0 && methods.SetEquals(["GET"]));
        owner.Verify(mode, sink);
        Console.WriteLine("VERIFIED");
    }

    private static async Task<int> ChildAsync(string root, string mode, RemoteInvitation? invitation,
        Func<Task> trial, CancellationToken ct)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { typeof(Program).Assembly.Location, root, mode }
        };
        using var child = Process.Start(info) ?? throw new InvalidOperationException();
        var errors = child.StandardError.ReadToEndAsync(ct);
        try
        {
            if (invitation != null)
            {
                await child.StandardInput.WriteLineAsync(invitation.Export());
            }
            Require(await child.StandardOutput.ReadLineAsync(ct) == "READY");
            await trial();
            await child.StandardInput.WriteLineAsync("stop");
            Require(await child.StandardOutput.ReadLineAsync(ct) == "VERIFIED");
            await child.WaitForExitAsync(ct);
            Require(child.ExitCode == 0 && string.IsNullOrEmpty(await errors));
            return child.Id;
        }
        finally
        {
            if (!child.HasExited)
            {
                child.StandardInput.Close();
                if (!child.WaitForExit(3000))
                {
                    child.Kill();
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
            var error = (await errors).Trim();
            if (System.Text.RegularExpressions.Regex.IsMatch(error, @"\AFAIL consumer error=[A-Za-z0-9]+ line=[0-9]*\z"))
            {
                Console.Error.WriteLine(error);
            }
        }
    }

    private static async Task VerifyAsync(string root, CancellationToken ct)
    {
        var stamp = Stopwatch.StartNew();
        var path = Directory.CreateDirectory(Path.Combine(root, "workflow")).FullName;
        var ownerPath = Directory.CreateDirectory(Path.Combine(root, "business")).FullName;
        var keys = Keys(path);
        var businessKeys = Keys(ownerPath);
        using var certificate = Certificate(path, keys, true);
        using var peer = Certificate(ownerPath, businessKeys, true);
        using var workflowPort = new TcpListener(IPAddress.Loopback, 0);
        using var businessPort = new TcpListener(IPAddress.Loopback, 0);
        workflowPort.Start();
        businessPort.Start();
        var hosts = new Hosts(Address(workflowPort, "workflow"), Address(businessPort, "people"),
            certificate.GetCertHashString(HashAlgorithmName.SHA256), peer.GetCertHashString(HashAlgorithmName.SHA256),
            Declare(new ServiceCollection()).Digest);
        Save(Path.Combine(ownerPath, "hosts.bin"), businessKeys.CreateProtector("example.hosts"), hosts);
        var trust = Trust(path, keys, RemoteSide.Workflow, hosts);
        var builder = Listener(hosts.Workflow.Port, certificate);
        await using var app = builder.Build();
        app.MapRemoteEnrollment(trust);
        int notifications = 0;
        app.MapPost("/workflow/notify", () =>
        {
            Interlocked.Increment(ref notifications);
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        });
        workflowPort.Stop();
        await app.StartAsync(ct);
        using var conflict = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            conflict.ExclusiveAddressUse = true;
            conflict.Bind(new IPEndPoint(IPAddress.Loopback, hosts.Workflow.Port));
            throw new InvalidOperationException();
        }
        catch (SocketException error) when (error.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            Console.WriteLine("PASS private HTTPS listener rejects a competing bind");
        }
        var invitation = trust.Invite("operator", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
        var pinFile = Path.Combine(path, "approval.bin");
        businessPort.Stop();
        int initial = await ChildAsync(root, "serve", invitation, async () =>
        {
            Require(trust.Active);
            using var probe = PrivateClient(hosts.Business, hosts.BusinessPin);
            using var unauthorized = await probe.GetAsync("remote/v1/attendance/manifest", ct);
            Require(unauthorized.StatusCode == HttpStatusCode.Unauthorized);
            using var client = new RemoteClient(trust);
            var manifest = await ExerciseAsync(client, trust, "https", ct);
            Require(notifications == 1);
            var pin = Approve<Decision, Confirmation>(manifest, trust, Close).Pin;
            var retained = new Retained(pin, Call(LostSubject), new(LostSubject, 0, "private-decision"));
            Save(pinFile, keys.CreateProtector("example.selection"), retained);
            var binding = Restore(manifest, trust, pin);
            await Reject(RemoteError.Unavailable, () => client.InvokeAsync(binding, retained.Input, retained.Call, ct));
        }, ct);
        var journal = Path.Combine(ownerPath, "effects.bin");
        var before = SHA256.HashData(await File.ReadAllBytesAsync(journal, ct));
        int recovered = await ChildAsync(root, "recover", null, async () =>
        {
            var reopened = Keys(path);
            var original = Load<Retained>(pinFile, reopened.CreateProtector("example.selection"));
            var restored = Trust(path, reopened, RemoteSide.Workflow, hosts);
            using var client = new RemoteClient(restored);
            var manifest = await client.DiscoverAsync(App, ct);
            var approval = new RemoteBindings([original.Pin]);
            await Reject(RemoteError.Forbidden, () => Task.FromResult(
                approval.Approve<Decision, Confirmation>(restored, manifest, original.Pin, _ => false)));
            var changed = original.Pin with
            {
                Revision = original.Pin.Revision + 1,
                Contract = new string('a', 64)
            };
            await Reject(RemoteError.Conflict, () => Task.FromResult(new RemoteBindings([original.Pin, changed])));
            var binding = Restore(manifest, restored, original.Pin);
            var receipt = await client.ReadReceiptAsync(binding, original.Input, original.Call, ct);
            Require(receipt.Status == "closed" && receipt.Revision == 1 && receipt.ReceiptId != Guid.Empty);
        }, ct);
        var after = SHA256.HashData(await File.ReadAllBytesAsync(journal, ct));
        Require(before.SequenceEqual(after) && notifications == 1 && initial != recovered);
        Console.WriteLine($"PASS HTTPS application processes {initial} and {recovered}, protected approval, one lost response, receipt-only restart");

        var services = new ServiceCollection();
        var (owner, sink) = Configure(services, ownerPath, businessKeys, hosts);
        await using var rootServices = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var business = Trust(ownerPath, businessKeys, RemoteSide.Business, hosts);
        using var denied = new RemoteClient(trust, business, rootServices, () => "wrong-server");
        await Reject(RemoteError.Forbidden, () => denied.DiscoverAsync(App, ct));
        using var local = new RemoteClient(trust, business, rootServices, () => Server);
        var localManifest = await ExerciseAsync(local, trust, "local", ct);
        var close = Approve<Decision, Confirmation>(localManifest, trust, Close);
        var receipt = await local.InvokeAsync(close, new(LocalClosure, 0, "private-decision"), Call(LocalClosure), ct);
        Require(receipt.Revision == 1 && receipt.Status == "closed" && notifications == 2);
        owner.Verify("local", sink);

        // Suspend local principal verification between the sender and receiver's permission checks.
        var sent = sink.Entries.Count;
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var pending = new RemoteClient(trust, business, rootServices, () =>
        {
            checking.TrySetResult();
            Require(release.Wait(TimeSpan.FromSeconds(10), ct));
            return Server;
        });
        var request = Task.Run(() => pending.InvokeAsync(close, new(LocalClosure, 1, "private-change"), Call(LocalClosure), ct), ct);
        try
        {
            await checking.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            business.DisableApplication(App, "operator");
        }
        finally
        {
            release.Set();
        }
        await Reject(RemoteError.Forbidden, () => request);
        await Reject(RemoteError.Forbidden, () => local.DiscoverAsync(App, ct));
        Require(sink.Entries.Count == sent && owner.Current(LocalClosure).Revision == 1);
        Console.WriteLine("PASS revoked application before dispatch, no handler entry");
        await app.StopAsync(ct);
        Require(!AppDomain.CurrentDomain.GetAssemblies().Any(a =>
            a.GetName().Name?.Contains("WorkflowCore", StringComparison.OrdinalIgnoreCase) == true));
        Console.WriteLine($"PASS consumer sdk={typeof(RemoteTrust).Assembly.GetName().Version} runtime={Environment.Version} " +
            $"downstream503={notifications} scope=one-per-delivery sinkFailures=isolated elapsedMs={stamp.ElapsedMilliseconds}");

        static Uri Address(TcpListener listener, string name) => new($"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/{name}/");
    }

    private static RemoteBinding<Decision, Confirmation> Restore(RemoteManifest manifest, RemoteTrust trust, RemotePin pin)
    {
        var history = new RemoteBindings([pin]);
        Require(history.At(pin.Caller, pin.Revision) == pin && history.At(pin.Caller, pin.Revision + 1) == null);
        Require(pin.Caller.ServiceId == Reviews && history.At(pin.Caller with
        {
            ServiceId = Movements
        }, pin.Revision) == null);
        return history.Approve<Decision, Confirmation>(trust, manifest, pin, approved => approved == pin);
    }

    private static RemoteBinding<TIn, TOut> Approve<TIn, TOut>(RemoteManifest manifest, RemoteTrust trust, string operation)
    {
        var (serviceId, kind) = Operations[operation];
        var item = manifest.Operations.Single(d => d.ServiceId == serviceId && d.Operation == operation && d.Version == 1);
        var pin = new RemotePin(new(Zone, Server, App, serviceId, operation, 1), trust.Business, manifest.Digest, item.Digest, 7, "publisher");
        return new RemoteBindings().Approve<TIn, TOut>(trust, manifest, pin, approved =>
            approved.Publisher == "publisher" && approved.Manifest == trust.ManifestDigest && item.Kind == kind);
    }

    private static RemoteCall Call(string subject)
    {
        var id = Guid.NewGuid();
        return new(subject, "private-key-" + id.ToString("N"), id, Guid.NewGuid(),
            "private-cause-" + subject, "private-correlation-" + subject);
    }

    private static async Task Reject(RemoteError expected, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (RemoteFailure error) when (error.Error == expected)
        {
            return;
        }
        throw new InvalidOperationException();
    }

    private static async Task<RemoteManifest> ExerciseAsync(RemoteClient client, RemoteTrust trust, string mode, CancellationToken ct)
    {
        var subject = "private-" + mode;
        var manifest = await client.DiscoverAsync(App, ct);
        Require(manifest.Operations.Length == Operations.Count && manifest.Digest == trust.ManifestDigest &&
            manifest.Operations.All(d => Operations[d.Operation] == (d.ServiceId, d.Kind)));
        var search = Approve<Query, Snapshot>(manifest, trust, "movement.search");
        var selected = Approve<Query, Snapshot>(manifest, trust, "movement.read");
        await Reject(RemoteError.Forbidden, () => client.InvokeAsync(search, new("private-other", 1), Call(subject), ct));
        await Reject(RemoteError.Forbidden, () => client.InvokeAsync(search, new(subject, 100), Call(subject), ct));
        var first = await client.InvokeAsync(search, new(subject, 1), Call(subject), ct);
        Require(first == new Snapshot(subject, 0, "missing"));
        var create = Approve<Decision, Confirmation>(manifest, trust, "movement.create");
        var command = Call(subject);
        var createInput = new Decision(subject, 0, "private-original");
        var timer = Stopwatch.StartNew();
        var results = await Task.WhenAll(Enumerable.Range(0, ParallelCalls).Select(_ => client.InvokeAsync(create, createInput, command, ct)));
        Require(results.Distinct().Count() == 1 && results[0] is { Revision: 1, Status: "created" });
        Console.WriteLine($"PASS {mode} concurrent={ParallelCalls} exact owner receipts=1 elapsedMs={timer.ElapsedMilliseconds}");
        await Reject(RemoteError.Conflict, () => client.InvokeAsync(create, createInput with { Note = "private-change" }, command, ct));
        await Reject(RemoteError.Conflict, () => client.ReadReceiptAsync(create, createInput with { Note = "private-change" }, command, ct));
        await Reject(RemoteError.Forbidden, () => client.ReadReceiptAsync(create, createInput, Call("private-forbidden"), ct));
        await Reject(RemoteError.Pending, () => client.ReadReceiptAsync(create, createInput, Call(subject), ct));
        var lookup = command with
        {
            AttemptId = Guid.NewGuid()
        };
        Require(await client.ReadReceiptAsync(create, createInput, lookup, ct) == results[0]);
        var edit = Approve<Decision, Confirmation>(manifest, trust, "movement.edit");
        await Reject(RemoteError.Conflict, () => client.InvokeAsync(edit, new(subject, 0, "private-edit"), Call(subject), ct));
        foreach (var (operation, prior, outcome) in new[]
        {
            ("movement.edit", 1, "edited"), ("movement.unassign", 2, "unassigned"), ("presence.apply", 3, "approved"),
            ("presence.apply", 4, "recorded"), ("movement.delete", 5, "deleted")
        })
        {
            var binding = Approve<Decision, Confirmation>(manifest, trust, operation);
            var call = Call(subject);
            var input = new Decision(subject, prior, prior == 4 ? "private-notify" : "private-change");
            Confirmation result;
            if (prior == 4)
            {
                await Reject(RemoteError.Unavailable, () => client.InvokeAsync(binding, input, call, ct));
                result = await client.ReadReceiptAsync(binding, input, call, ct);
            }
            else
            {
                result = await client.InvokeAsync(binding, input, call, ct);
            }
            Require(result.Status == outcome && result.Revision == prior + 1 && result.ReceiptId != Guid.Empty);
            Require(await client.InvokeAsync(selected, new(subject, 1), Call(subject), ct) == new Snapshot(subject, prior + 1, outcome));
        }
        Console.WriteLine($"PASS {mode} search selected create edit unassign execute delete, conflicts, authorization and post-commit 503");
        return manifest;
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;

namespace RequestProcessing.Core.RemoteCapability;

/// <summary>Invokes only the installed server and its publisher-approved typed operations.</summary>
public sealed class RemoteClient : IDisposable
{
    private readonly RemoteTrust workflow;
    private readonly RemoteTokenCache? tokens;
    private readonly HttpClient? http;
    private readonly LocalHost? local;
    private sealed record LocalHost(RemoteTrust Trust, IServiceProvider Services, Func<string?> VerifiedServer);

    /// <summary>Uses the private HTTPS destination. Providing a native credential source disables built-in credentials.</summary>
    /// <param name="workflow">Workflow side of the enrolled pair.</param>
    /// <param name="tokens">Optional native provider for this specific issuer and audience.</param>
    public RemoteClient(RemoteTrust workflow, RemoteTokenCache? tokens = null)
    {
        if (workflow.Side != RemoteSide.Workflow)
            throw new RemoteFailure(RemoteError.Invalid);
        this.workflow = workflow;
        this.tokens = tokens;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ActivityHeadersPropagator = null,
            MaxResponseHeadersLength = 16,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.Zero
        };
        if (workflow.LoopbackCertificateSha256 is { } pin)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 &&
                certificate?.GetCertHashString(HashAlgorithmName.SHA256) == pin;
        }
        http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Uses an explicitly verified co-located service identity in place of a network login.</summary>
    /// <param name="workflow">Paired calling host.</param>
    /// <param name="business">Paired application host.</param>
    /// <param name="services">Application service root.</param>
    /// <param name="verifiedServer">Host authority for the current service principal, returning null on denial.</param>
    public RemoteClient(RemoteTrust workflow, RemoteTrust business, IServiceProvider services, Func<string?> verifiedServer)
    {
        if (workflow.Side != RemoteSide.Workflow || business.Side != RemoteSide.Business ||
            workflow.Environment != business.Environment || workflow.Server != business.Server ||
            workflow.ManifestDigest != business.ManifestDigest || workflow.Business != business.Business ||
            workflow.Workflow != business.Workflow || services == null || verifiedServer == null)
            throw new RemoteFailure(RemoteError.Invalid);
        this.workflow = workflow;
        local = new(business, services, verifiedServer);
    }

    /// <summary>Authenticates and verifies the requested application without activating a binding.</summary>
    /// <param name="application">Enrolled application identifier.</param>
    /// <param name="cancellationToken">Original deadline.</param>
    /// <returns>Only the application's authenticated declarations.</returns>
    public async Task<RemoteManifest> DiscoverAsync(string application, CancellationToken cancellationToken = default)
    {
        var grant = new RemoteGrant(RemoteJson.Name(application), null, RemoteDirection.ToBusiness, "manifest", "manifest", 1);
        var bytes = await ExchangeAsync(grant, HttpMethod.Get, null, true, cancellationToken);
        return new RemoteManifest(RemoteJson.Read<RemoteManifest.Document>(bytes), workflow, application);
    }

    /// <summary>Calls a declared operation. A command is never retried by this client.</summary>
    /// <typeparam name="TIn">Installed input.</typeparam>
    /// <typeparam name="TOut">Installed output.</typeparam>
    /// <param name="binding">Publisher-approved binding.</param>
    /// <param name="input">Typed input including the owner's preconditions.</param>
    /// <param name="call">Original logical request coordinates.</param>
    /// <param name="cancellationToken">Caller deadline.</param>
    /// <returns>The owner's typed result.</returns>
    public Task<TOut> InvokeAsync<TIn, TOut>(RemoteBinding<TIn, TOut> binding, TIn input, RemoteCall call,
        CancellationToken cancellationToken = default) => CallAsync(binding, input, call, false, cancellationToken);

    /// <summary>Reads the original keyed receipt without transmitting the request body again.</summary>
    /// <typeparam name="TIn">Original input type.</typeparam>
    /// <typeparam name="TOut">Original receipt type.</typeparam>
    /// <param name="binding">Original approved binding.</param>
    /// <param name="input">Retained typed input for verifying the original fingerprint.</param>
    /// <param name="call">Original logical coordinates.</param>
    /// <param name="cancellationToken">Caller deadline.</param>
    /// <returns>The matching authorized result, or a pending failure when unconfirmed.</returns>
    public Task<TOut> ReadReceiptAsync<TIn, TOut>(RemoteBinding<TIn, TOut> binding, TIn input, RemoteCall call,
        CancellationToken cancellationToken = default) => CallAsync(binding, input, call, true, cancellationToken);

    private async Task<TOut> CallAsync<TIn, TOut>(RemoteBinding<TIn, TOut> binding, TIn input, RemoteCall call, bool lookup, CancellationToken ct)
    {
        RemoteDispatcher.Validate(call);
        var pin = binding.Pin;
        var caller = pin.Caller;
        if (pin.Address != workflow.Business || pin.Manifest != workflow.ManifestDigest ||
            caller.Environment != workflow.Environment || caller.Server != workflow.Server || lookup && !binding.Description.Receipt)
            throw new RemoteFailure(RemoteError.Forbidden);
        var grant = new RemoteGrant(caller.Application, caller.ServiceId, RemoteDirection.ToBusiness, lookup ? "receipt" : "invoke",
            caller.Operation, caller.Version);
        var body = RemoteJson.Write(input);
        var digest = RemoteDispatcher.Digest(caller, pin.Contract, pin.Revision, call.Subject, body);
        var frame = new RemoteFrame(call, Guid.NewGuid(), pin.Contract, pin.Revision, digest, lookup ? null : body);
        var method = lookup ? HttpMethod.Get : RemoteEndpoints.Method(binding.Description.Kind);
        var safe = lookup || binding.Description.Kind is RestOperation.Search or RestOperation.Selected;
        var bytes = await ExchangeAsync(grant, method, frame, safe, ct);
        var reply = RemoteJson.Read<RemoteReply>(bytes);
        if (reply.Operation != call.OperationId || reply.Digest != digest || reply.Result == null)
            throw new RemoteFailure(RemoteError.Conflict);
        return RemoteJson.Read<TOut>(reply.Result);
    }

    private async Task<byte[]> ExchangeAsync(RemoteGrant grant, HttpMethod method, RemoteFrame? frame, bool safe, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        try
        {
            workflow.Demand(grant);
            if (local != null)
            {
                var server = local.VerifiedServer() ?? throw new RemoteFailure(RemoteError.Forbidden);
                local.Trust.CheckPeer(server, grant);
                var bytes = await RemoteDispatcher.DispatchAsync(local.Services, local.Trust, grant,
                    frame == null ? [] : RemoteJson.Write(frame), token);
                return CheckDelivery(frame, bytes);
            }

            var address = workflow.Target(RemoteEndpoints.PathFor(grant));
            var target = new RemoteTokenTarget(workflow.Environment, workflow.Server, workflow.Business, grant);
            string? rejected = null;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                workflow.Demand(grant);
                var credential = tokens == null ? null : await tokens.ResolveAsync(target, rejected, token);
                workflow.Demand(grant);
                using var request = new HttpRequestMessage(method, address)
                {
                    Version = HttpVersion.Version11,
                    VersionPolicy = HttpVersionPolicy.RequestVersionExact
                };
                request.Headers.Authorization = credential?.Authorization ?? workflow.Credential(grant);
                if (frame != null)
                {
                    var payload = RemoteJson.Write(frame);
                    if (grant.Scope == "receipt")
                        request.Headers.Add("X-Remote-Receipt", Convert.ToBase64String(payload));
                    else
                    {
                        request.Content = new ByteArrayContent(payload);
                        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    }
                }
                using var response = await http!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                if (response.StatusCode == HttpStatusCode.Unauthorized && credential != null &&
                    response.Headers.TryGetValues("X-Remote-Authentication", out var proof) &&
                    proof.SequenceEqual(["rejected-before-dispatch"]))
                {
                    if (!safe || rejected != null)
                    {
                        await tokens!.RejectAsync(target, credential.Version, token);
                        throw new RemoteFailure(RemoteError.Unauthorized);
                    }
                    rejected = credential.Version;
                    if (frame != null)
                        frame = frame with
                        {
                            Delivery = Guid.NewGuid()
                        };
                    continue;
                }
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new RemoteFailure(response.StatusCode switch
                    {
                        HttpStatusCode.Accepted => RemoteError.Pending,
                        HttpStatusCode.Unauthorized => RemoteError.Unauthorized,
                        HttpStatusCode.Forbidden => RemoteError.Forbidden,
                        HttpStatusCode.BadRequest => RemoteError.Invalid,
                        HttpStatusCode.Conflict => RemoteError.Conflict,
                        _ => RemoteError.Unavailable
                    });
                if (response.Content.Headers.ContentType?.MediaType != "application/json" ||
                    response.Content.Headers.ContentLength > RemoteJson.Limit)
                    throw new RemoteFailure(RemoteError.Invalid);
                await using var stream = await response.Content.ReadAsStreamAsync(token);
                return CheckDelivery(frame, await RemoteEndpoints.ReadAsync(stream, token));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (RemoteTrustException) { throw new RemoteFailure(RemoteError.Forbidden); }
        catch (RemoteFailure) { throw; }
        catch { throw new RemoteFailure(RemoteError.Unavailable); }
    }

    private static byte[] CheckDelivery(RemoteFrame? frame, byte[] bytes)
    {
        if (frame != null && RemoteJson.Read<RemoteReply>(bytes).Delivery != frame.Delivery)
            throw new RemoteFailure(RemoteError.Conflict);
        return bytes;
    }

    /// <summary>Disposes only the private transport owned by this client.</summary>
    public void Dispose() => http?.Dispose();
}

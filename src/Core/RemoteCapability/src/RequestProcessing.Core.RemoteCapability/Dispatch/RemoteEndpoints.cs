using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace RequestProcessing.Core.RemoteCapability;

/// <summary>Private, opt-in ASP.NET Core endpoints for declared contracts only.</summary>
public static class RemoteEndpoints
{
    /// <summary>Maps literal methods and paths to the same dispatcher used by local application callers.</summary>
    /// <param name="endpoints">Owning host.</param>
    /// <param name="trust">Business-side enrollment.</param>
    /// <param name="native">Optional verified service scheme, exclusive of built-in bearer authentication on these routes.</param>
    public static void MapRemoteCapabilityEndpoints(this IEndpointRouteBuilder endpoints, RemoteTrust trust,
        RemoteNativeScheme? native = null)
    {
        var catalogue = endpoints.ServiceProvider.GetRequiredService<RemoteCatalogue>();
        if (native != null && (string.IsNullOrWhiteSpace(native.Scheme) || native.VerifiedServer == null))
            throw new RemoteFailure(RemoteError.Invalid);
        foreach (var (app, routes) in catalogue.Applications)
        {
            _ = catalogue.Document(trust, app);
            Map(new(app, null, RemoteDirection.ToBusiness, "manifest", "manifest", 1), HttpMethod.Get);
            foreach (var route in routes.Where(r => r.Invoke != null))
            {
                var d = route.Description;
                var grant = new RemoteGrant(app, d.ServiceId, RemoteDirection.ToBusiness, "invoke", d.Operation, d.Version);
                Map(grant, Method(d.Kind));
                if (route.Lookup != null)
                    Map(grant with
                    {
                        Scope = "receipt"
                    }, HttpMethod.Get);
            }
        }

        void Map(RemoteGrant grant, HttpMethod method)
        {
            var path = trust.Inbound.AbsolutePath + PathFor(grant);
            endpoints.MapMethods(path, [method.Method], context => ServeAsync(context, trust, path, grant, native));
        }
    }

    /// <summary>Chooses the declared HTTP verb for a typed operation.</summary>
    /// <param name="kind">Approved method semantics.</param>
    /// <returns>Explicit private method.</returns>
    internal static HttpMethod Method(RestOperation kind) => kind switch
    {
        RestOperation.Search or RestOperation.Selected or RestOperation.Create or RestOperation.Execute => HttpMethod.Post,
        RestOperation.Edit => HttpMethod.Put,
        RestOperation.Delete or RestOperation.Unassign => HttpMethod.Delete,
        _ => throw new RemoteFailure(RemoteError.Invalid)
    };

    /// <summary>Derives a fixed relative path with no data or caller-selected address.</summary>
    /// <param name="grant">Approved operation context.</param>
    /// <returns>Application discovery path or service-specific operation path.</returns>
    internal static string PathFor(RemoteGrant grant)
    {
        var root = "remote/v1/" + RemoteJson.Name(grant.Application) + "/";
        return grant.Scope == "manifest" ? root + "manifest" :
            root + RemoteJson.Name(grant.ServiceId!) + "/" + RemoteJson.Name(grant.Operation) + "/" + grant.Version.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "/" + grant.Scope;
    }

    /// <summary>Reads a bounded response or request, including chunked content.</summary>
    /// <param name="stream">Protocol stream.</param>
    /// <param name="ct">Request cancellation.</param>
    /// <returns>Entire bounded body.</returns>
    internal static async Task<byte[]> ReadAsync(Stream stream, CancellationToken ct)
    {
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) != 0)
        {
            if (bytes.Length + read > RemoteJson.Limit)
                throw new RemoteFailure(RemoteError.Invalid);
            bytes.Write(buffer, 0, read);
        }
        return bytes.ToArray();
    }

    private static async Task ServeAsync(HttpContext context, RemoteTrust trust, string path, RemoteGrant grant, RemoteNativeScheme? native)
    {
        var request = context.Request;
        var response = context.Response;
        var ct = context.RequestAborted;
        response.Headers.CacheControl = "no-store";
        try
        {
            if (!request.IsHttps || !string.Equals(request.Host.Value, trust.Inbound.Authority, StringComparison.OrdinalIgnoreCase)
                || context.Features.Get<IHttpRequestFeature>()?.RawTarget != path)
                throw new RemoteFailure(RemoteError.Forbidden);

            if (native == null)
            {
                if (request.Headers.Authorization.Count != 1 ||
                    !AuthenticationHeaderValue.TryParse(request.Headers.Authorization.ToString(), out var auth))
                    throw new RemoteFailure(RemoteError.Unauthorized);
                trust.Authenticate(auth, grant);
            }
            else
            {
                var result = await context.AuthenticateAsync(native.Scheme);
                if (!result.Succeeded || result.Principal?.Identity?.IsAuthenticated != true)
                {
                    response.Headers["X-Remote-Authentication"] = "rejected-before-dispatch";
                    response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                var server = native.VerifiedServer(result.Principal);
                if (server == null)
                    throw new RemoteFailure(RemoteError.Forbidden);
                trust.CheckPeer(server, grant);
            }

            byte[] payload;
            if (grant.Scope == "invoke")
            {
                if (!request.HasJsonContentType() || request.ContentLength > RemoteJson.Limit ||
                    request.Headers.ContainsKey("X-Remote-Receipt"))
                    throw new RemoteFailure(RemoteError.Invalid);
                payload = await ReadAsync(request.Body, ct);
            }
            else
            {
                if (request.ContentLength is > 0 || request.Headers.ContainsKey("Transfer-Encoding"))
                    throw new RemoteFailure(RemoteError.Invalid);
                if (grant.Scope == "receipt")
                {
                    var values = request.Headers["X-Remote-Receipt"];
                    if (values.Count != 1 || values[0] is not { Length: > 0 and <= 4096 } encoded)
                        throw new RemoteFailure(RemoteError.Invalid);
                    try
                    {
                        payload = Convert.FromBase64String(encoded);
                    }
                    catch (FormatException) { throw new RemoteFailure(RemoteError.Invalid); }
                }
                else
                    payload = [];
            }
            var bytes = await RemoteDispatcher.DispatchAsync(context.RequestServices, trust, grant, payload, ct);
            response.ContentType = "application/json";
            await response.Body.WriteAsync(bytes, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { context.Abort(); }
        catch (Exception failure)
        {
            if (response.HasStarted)
            {
                context.Abort();
                return;
            }
            response.StatusCode = failure switch
            {
                RemoteTrustException { Code: "trust-unauthorized" } => 401,
                RemoteTrustException => 403,
                RemoteFailure { Error: RemoteError.Pending } => 202,
                RemoteFailure { Error: RemoteError.Invalid } => 400,
                RemoteFailure { Error: RemoteError.Unauthorized } => 401,
                RemoteFailure { Error: RemoteError.Forbidden } => 403,
                RemoteFailure { Error: RemoteError.Conflict } => 409,
                _ => 503
            };
        }
    }
}

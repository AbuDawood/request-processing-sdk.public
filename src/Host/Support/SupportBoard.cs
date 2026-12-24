using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Http.Features;

namespace RequestProcessing.Host.Support;

/// <summary>Serves two fixed synthetic observations on a dedicated local read-only listener.</summary>
internal static class SupportBoard
{
    /// <summary>Starts the example using only the startup profile and embedded evidence.</summary>
    /// <param name="args">Support command, loopback port and optional inspection profile.</param>
    /// <returns>Zero on shutdown or two for an invalid command.</returns>
    internal static async Task<int> RunAsync(string[] args)
    {
        var profile = args.Length == 3 ? args[2] : "full";
        if (args.Length is not (2 or 3) ||
            !ushort.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port < 1024 ||
            profile is not ("full" or "limited" or "incomplete" or "unavailable"))
        {
            Console.Error.WriteLine("Usage: support <port 1024–65535> [full|limited|incomplete|unavailable]");
            return 2;
        }

        var first = SupportEvidence.Create(profile, false);
        var later = SupportEvidence.Create(profile, true);
        var address = $"127.0.0.1:{port}";
        var origin = $"http://{address}";
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Services.AddRouting();
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            options.Limits.MaxRequestBodySize = 0;
            options.Limits.MaxConcurrentConnections = 32;
            options.AddServerHeader = false;
        });
        await using var app = builder.Build();

        app.Use(async (context, next) =>
        {
            var headers = context.Response.Headers;
            headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; object-src 'none'";
            headers.XContentTypeOptions = "nosniff";
            headers.CacheControl = "private, no-store";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Cross-Origin-Resource-Policy"] = "same-origin";
            var request = context.Request;
            if (request.Host.Value != address ||
                request.Headers.Origin.Count > 0 && request.Headers.Origin.ToString() != origin)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (!HttpMethods.IsGet(request.Method))
            {
                headers.Allow = "GET";
                context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                return;
            }
            if (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            await next(context);
        });

        app.MapGet("/health", () => Results.Ok());
        app.MapGet("/support", () => Results.Text(Resource("board.html"), "text/html"));
        app.MapGet("/board.css", () => Results.Text(Resource("board.css"), "text/css"));
        app.MapGet("/board.js", () => Results.Text(Resource("board.js"), "text/javascript"));
        app.MapGet("/inspection/{query}", async (HttpContext context, string query, CancellationToken ct) =>
        {
            var request = context.Request;
            var cut = request.Headers["X-Sample-Cut"].ToString();
            if (cut is not ("" or "initial" or "later"))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            if (query is not ("runs" or "run" or "visit" or "attempts" or "issues"))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var reader = cut == "later" ? later : first;
            using var read = new HttpRequestMessage(HttpMethod.Get, $"{origin}/inspection/{query}{request.QueryString}");
            using var response = await reader.ReadAsync(read, ct);
            context.Response.StatusCode = (int)response.StatusCode;
            context.Response.Headers["X-Sample-Access"] = profile == "limited" ? "limited" : "full";
            context.Response.ContentType = "application/json; charset=utf-8";
            await response.Content.CopyToAsync(context.Response.Body, ct);
        });
        Console.WriteLine($"Local synthetic workflow board {origin}/support");
        await app.RunAsync();
        return 0;
    }

    private static string Resource(string name)
    {
        using var stream = typeof(SupportBoard).Assembly.GetManifestResourceStream("Support." + name)
            ?? throw new InvalidOperationException("Support resource missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

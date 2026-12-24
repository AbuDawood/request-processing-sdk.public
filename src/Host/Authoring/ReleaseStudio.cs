using System.Net;
using System.Text;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

namespace RequestProcessing.Host.Authoring;

/// <summary>Hosts a local, service-free editor. No catalog or business service is registered.</summary>
internal static class ReleaseStudio
{
    private sealed record Review(string Source, string Format, string[] Signals);

    /// <summary>Runs the explicit studio command with its own loopback listener and embedded sample.</summary>
    /// <param name="args">Command name and unprivileged TCP port.</param>
    /// <returns>Zero at shutdown or two for invalid command arguments.</returns>
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [_, var portText] || !ushort.TryParse(portText, out var port) || port < 1024)
        {
            Console.Error.WriteLine("Usage: studio <port 1024–65535>");
            return 2;
        }

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Services.AddRouting();
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            options.Limits.MaxRequestBodySize = 256 * 1024;
            options.Limits.MaxConcurrentConnections = 16;
        });
        await using var app = builder.Build();
        var address = $"127.0.0.1:{port}";
        var article = Resource("publication.json");
        var baseline = new WorkflowCompiler().Compile(article, "json");
        using var engine = new SemaphoreSlim(1, 1);
        app.Use(async (context, next) =>
        {
            var headers = context.Response.Headers;
            headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            headers.XContentTypeOptions = "nosniff";
            headers.CacheControl = "no-store";
            var request = context.Request;
            if (request.Host.Value != address ||
                (HttpMethods.IsPost(request.Method) && (request.Headers.Origin != $"http://{address}" ||
                    request.Headers["X-Studio"] != "preview" || !request.HasJsonContentType())))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await next(context);
        });

        app.MapGet("/health", () => Results.Ok());
        app.MapGet("/studio", () => Results.Text(Resource("studio.html"), "text/html"));
        app.MapGet("/studio.css", () => Results.Text(Resource("studio.css"), "text/css"));
        app.MapGet("/studio.js", () => Results.Text(Resource("studio.js"), "text/javascript"));
        app.MapGet("/studio/article", () => Results.Text(article, "text/plain"));
        app.MapPost("/studio/{operation}", async Task<IResult> (string operation, HttpRequest request, CancellationToken ct) =>
        {
            if (operation is not ("validate" or "compare"))
            {
                return Results.NotFound();
            }
            Review? review;
            try
            {
                review = await request.ReadFromJsonAsync<Review>(ct);
            }
            catch (JsonException)
            {
                return Results.BadRequest();
            }
            if (review is not { Source.Length: <= 65536, Format: "json" or "yaml", Signals.Length: <= 16 } ||
                review.Signals.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 80))
            {
                return Results.BadRequest();
            }

            var compiled = new WorkflowCompiler().Compile(review.Source, review.Format);
            if (compiled.Plan is not { } plan)
            {
                return Results.Ok(new
                {
                    compiled.Diagnostics
                });
            }
            var graph = new
            {
                plan.ReleaseId,
                plan.ReleaseVersion,
                plan.Start,
                plan.Digest,
                States = plan.States.Select(x => new { Name = x.Key, x.Value.IsTerminal }).OrderBy(x => x.Name, StringComparer.Ordinal),
                Edges = ReleasePreview.Describe(plan)
            };
            if (operation == "validate")
            {
                return Results.Ok(new
                {
                    graph
                });
            }
            if (!await engine.WaitAsync(0, ct))
            {
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            }
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(TimeSpan.FromSeconds(30));
                var result = await WorkflowComparison.CompareAsync(baseline, compiled, review.Signals,
                    cancellationToken: budget.Token);
                static object Trace(ComparedExecution run) => new
                {
                    Status = run.Native.Status.ToString(),
                    Complete = run.Native.Status is SimulationStatus.Waiting or SimulationStatus.Completed,
                    run.Samples
                };
                return Results.Ok(new
                {
                    graph,
                    comparison = new
                    {
                        Before = Trace(result.Before),
                        After = Trace(result.After),
                        result.ScenarioDigest,
                        result.FirstDifference
                    }
                });
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
            }
            finally
            {
                engine.Release();
            }
        });
        Console.WriteLine($"Local SDK preview http://{address}/studio");
        await app.RunAsync();
        return 0;
    }

    private static string Resource(string name)
    {
        using var stream = typeof(ReleaseStudio).Assembly.GetManifestResourceStream("Studio." + name)
            ?? throw new InvalidOperationException("Studio resource missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using RequestProcessing.Core.Workflow.Inspection;

namespace RequestProcessing.Core.Workflow.Http;

/// <summary>Handles GET queries under /inspection for an already authenticated host caller.</summary>
/// <remarks>
/// Mount on a protected route. Resolve the reader grant from the host identity on every call.
/// Keep query strings out of access logs. Never take tenant, credentials or grants from the URL.
/// </remarks>
public sealed class WorkflowInspectionApi
{
    private readonly WorkflowReader reader;

    /// <summary>Installs a reader with an independent inspection grant.</summary>
    /// <param name="reader">The host-authorized read service.</param>
    public WorkflowInspectionApi(WorkflowReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        this.reader = reader;
    }

    /// <summary>Reads runs, run, visit, attempts or issues without exposing control actions.</summary>
    /// <param name="request">Bodyless absolute request with case-sensitive query keys.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>A non-cacheable scoped JSON response or a fixed refusal.</returns>
    public async Task<HttpResponseMessage> ReadAsync(HttpRequestMessage request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Method != HttpMethod.Get)
        {
            var response = Error(HttpStatusCode.MethodNotAllowed);
            response.Content.Headers.Allow.Add("GET");
            return response;
        }
        try
        {
            if (request.Content != null || request.RequestUri is not { IsAbsoluteUri: true } uri ||
                uri.Scheme is not ("http" or "https") || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0 ||
                uri.OriginalString.Length > 4096)
            {
                throw Invalid();
            }
            var values = Parse(uri);
            var limit = Number(values, "limit") ?? 25;
            string? Get(string name) => values.GetValueOrDefault(name);
            string Need(string name) => Get(name) ?? throw Invalid();
            string? cursor = Get("cursor");
            object? payload = uri.AbsolutePath switch
            {
                "/inspection/runs" => await reader.ListRunsAsync(new(Get("status"), Get("definition"), Get("release"),
                    Get("node"), Get("waitKind"), Seconds(values, "statusLongerThanSeconds"), Seconds(values, "waitLongerThanSeconds"),
                    Get("code"), Get("hasOpenIssue") switch
                    {
                        null => null,
                        "true" => true,
                        "false" => false,
                        _ => throw Invalid()
                    }, Get("runId"), Get("correlationId")), limit, cursor, cancellationToken),
                "/inspection/run" => await reader.InspectRunAsync(Need("runId"), cancellationToken),
                "/inspection/visit" => await reader.InspectVisitAsync(Need("runId"), Need("visitId"), cancellationToken),
                "/inspection/attempts" => await reader.ListAttemptsAsync(Need("runId"), Need("operationId"), limit, cursor, cancellationToken),
                "/inspection/issues" => await reader.ListIssuesAsync(Need("runId"), Get("visitId"), Get("issueId"), limit, cursor, cancellationToken),
                _ => null
            };
            return payload == null ? Error(HttpStatusCode.NotFound) : Reply(HttpStatusCode.OK, payload);
        }
        catch (InspectionFailure e)
        {
            return Error(e.Code switch
            {
                "forbidden" => HttpStatusCode.Forbidden,
                "unavailable" => HttpStatusCode.ServiceUnavailable,
                "restart-page" => HttpStatusCode.Conflict,
                _ => HttpStatusCode.BadRequest
            });
        }
    }

    /// <summary>Checks the query vocabulary separately on each route before accessing the reader.</summary>
    private static Dictionary<string, string> Parse(Uri uri)
    {
        string[] keys = uri.AbsolutePath switch
        {
            "/inspection/runs" => ["limit", "cursor", "status", "definition", "release", "node", "waitKind",
                "statusLongerThanSeconds", "waitLongerThanSeconds", "code", "hasOpenIssue", "runId", "correlationId"],
            "/inspection/run" => ["runId"],
            "/inspection/visit" => ["runId", "visitId"],
            "/inspection/attempts" => ["runId", "operationId", "limit", "cursor"],
            "/inspection/issues" => ["runId", "visitId", "issueId", "limit", "cursor"],
            _ => []
        };
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (uri.Query.Length != 0)
        {
            foreach (string pair in uri.Query[1..].Split('&'))
            {
                string[] parts = pair.Split('=', 2);
                if (parts.Length != 2 || parts[1].Length == 0 || !keys.Contains(parts[0]) ||
                    !result.TryAdd(parts[0], Uri.UnescapeDataString(parts[1])))
                {
                    throw Invalid();
                }
            }
        }
        return result;
    }

    /// <summary>Accepts only unsigned integer filter values.</summary>
    private static int? Number(Dictionary<string, string> values, string key)
    {
        if (!values.TryGetValue(key, out string? text))
        {
            return null;
        }
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : throw Invalid();
    }

    /// <summary>Decodes a lower age bound in whole seconds.</summary>
    private static TimeSpan? Seconds(Dictionary<string, string> values, string key) =>
        Number(values, key) is { } value ? TimeSpan.FromSeconds(value) : null;

    /// <summary>Returns a fixed validation failure.</summary>
    private static InspectionFailure Invalid() => new("invalid-query");

    /// <summary>Excludes source, run and permission details from every refusal.</summary>
    private static HttpResponseMessage Error(HttpStatusCode status) => Reply(status, new { status = (int)status });

    /// <summary>Prohibits storage by shared and private caches.</summary>
    private static HttpResponseMessage Reply(HttpStatusCode status, object value)
    {
        var response = new HttpResponseMessage(status) { Content = JsonContent.Create(value, value.GetType()) };
        response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true, Private = true };
        return response;
    }
}

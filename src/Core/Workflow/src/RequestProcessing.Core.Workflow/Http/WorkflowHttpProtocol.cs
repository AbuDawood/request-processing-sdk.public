using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Http;

/// <summary>Detaches validated application metadata and the original payload bytes before asynchronous authorization.</summary>
/// <param name="Control">Flat control object for the selected ingress action.</param>
/// <param name="Payload">Original workflow-data/1 JSON, empty for inspection.</param>
/// <param name="Headers">Permitted diagnostic fields using the neutral ingress names.</param>
internal sealed record WorkflowHttpProtocol(byte[] Control, byte[] Payload, List<KeyValuePair<string, string>> Headers)
{
    private const string Correlation = "X-Correlation-Id";
    private const int ControlLimit = 4096;
    private const int PayloadLimit = 65536;

    /// <summary>Applies the shared bounds and diagnostic context before calling one authenticated ingress action.</summary>
    /// <param name="request">Host-routed request with application headers preserved.</param>
    /// <param name="payload">Required payload field, absent for inspection.</param>
    /// <param name="fields">Only permitted business control names.</param>
    /// <param name="execute">Authorized operation returning a public projection or receipt.</param>
    /// <param name="token">Cancels reading and uncommitted work.</param>
    /// <returns>A non-cacheable public response without exception details or the original request.</returns>
    internal static async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, string? payload,
        string[] fields, Func<WorkflowHttpProtocol, Task<object?>> execute, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var call = await ReadAsync(request, payload, token);
            var metadata = new IngressMetadata(call.Control, call.Headers, fields);
            using var activity = new Activity("Workflow.Http.Ingress").SetIdFormat(ActivityIdFormat.W3C);
            if (call.Headers.FirstOrDefault(h => h.Key == "traceparent").Value is { } parent)
            {
                activity.SetParentId(parent);
            }
            activity.Start();
            token.ThrowIfCancellationRequested();
            var result = await execute(call);
            token.ThrowIfCancellationRequested();
            return result == null ? Error(HttpStatusCode.NotFound, "not-found") :
                Response(HttpStatusCode.OK, result, metadata.Correlation);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            token.ThrowIfCancellationRequested();
            return error switch
            {
                ReleaseFailure { Code: "admission-forbidden" } => Error(HttpStatusCode.Forbidden, "admission-forbidden"),
                ReleaseFailure { Code: "command-conflict" or "signal-conflict" or "reconciliation-required" } failure =>
                    Error(HttpStatusCode.Conflict, failure.Code),
                ReleaseFailure { Code: "parking-limit" or "commit-uncertain" or "admission-contended" } failure =>
                    Error(HttpStatusCode.ServiceUnavailable, failure.Code),
                ReleaseFailure { Code: "invalid-ingress" } or WorkflowDataException or JsonException or
                    InvalidOperationException or ArgumentException or HttpRequestException or FormatException =>
                    Error(HttpStatusCode.BadRequest, "invalid-ingress"),
                _ => Error(HttpStatusCode.ServiceUnavailable, "ingress-unavailable")
            };
        }
    }

    private static ReleaseFailure Invalid() => new("invalid-ingress");

    private static async Task<WorkflowHttpProtocol> ReadAsync(HttpRequestMessage request, string? payload, CancellationToken token)
    {
        if (request.Method != HttpMethod.Post || request.Content == null ||
            request.RequestUri?.OriginalString.IndexOfAny(['?', '#']) >= 0 ||
            request.RequestUri is { IsAbsoluteUri: true, UserInfo.Length: > 0 })
        {
            throw Invalid();
        }
        var headers = new List<KeyValuePair<string, string>>();
        var remaining = ControlLimit;
        foreach (var (name, values) in request.Headers.NonValidated)
        {
            var key = name.Equals(Correlation, StringComparison.OrdinalIgnoreCase) ? "correlation" :
                name.Equals("traceparent", StringComparison.OrdinalIgnoreCase) ? "traceparent" : throw Invalid();
            if (values.Count != 1 || values.Single() is not { Length: <= 64 } value)
            {
                throw Invalid();
            }
            remaining -= name.Length + Encoding.UTF8.GetByteCount(value);
            headers.Add(new(key, value));
        }
        // Envelope punctuation is bounded separately from the 4 KiB control and 64 KiB typed payload.
        var limit = payload == null ? remaining : remaining + PayloadLimit + 64;
        var content = request.Content;
        ValidateContent(content, limit);
        await content.LoadIntoBufferAsync(limit, token);
        var bytes = await content.ReadAsByteArrayAsync(token);
        if (bytes.Length == 0 || bytes.Length > limit ||
            content.Headers.ContentLength is long declared && declared != bytes.Length)
        {
            throw Invalid();
        }
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 3 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw Invalid();
        }
        var control = root;
        byte[] data = [];
        if (payload != null)
        {
            if (root.EnumerateObject().Count() != 2 || !root.TryGetProperty("control", out control) ||
                !root.TryGetProperty(payload, out var body) || body.ValueKind != JsonValueKind.Object)
            {
                throw Invalid();
            }
            // Never normalize duplicate keys, escaped names or result bytes before the historical reader.
            data = Encoding.UTF8.GetBytes(body.GetRawText());
        }
        if (control.ValueKind != JsonValueKind.Object || control.TryGetProperty("correlation", out _) ||
            control.TryGetProperty("traceparent", out _))
        {
            throw Invalid();
        }
        var fields = payload == null ? bytes : Encoding.UTF8.GetBytes(control.GetRawText());
        if (fields.Length > remaining || data.Length > PayloadLimit || bytes.Length - data.Length > remaining + 64)
        {
            throw Invalid();
        }
        return new(fields, data, headers);
    }

    private static void ValidateContent(HttpContent content, int limit)
    {
        var json = false;
        foreach (var (name, values) in content.Headers.NonValidated)
        {
            if (values.Count != 1 || values.Single() is not { Length: <= 128 } value)
            {
                throw Invalid();
            }
            if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                json = MediaTypeHeaderValue.TryParse(value, out var media) &&
                    string.Equals(media.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) &&
                    (media.Parameters.Count == 0 || media.Parameters.Count == 1 &&
                        string.Equals(media.CharSet?.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase));
            }
            else if (!name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var length) || length <= 0 || length > limit)
            {
                throw Invalid();
            }
        }
        if (!json || content.Headers.ContentLength > limit)
        {
            throw Invalid();
        }
    }

    private static HttpResponseMessage Error(HttpStatusCode status, string code) => Response(status, new { code }, null);

    private static HttpResponseMessage Response(HttpStatusCode status, object value, string? correlation)
    {
        var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(value)) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
        if (correlation != null)
        {
            response.Headers.Add(Correlation, correlation);
        }
        return response;
    }
}

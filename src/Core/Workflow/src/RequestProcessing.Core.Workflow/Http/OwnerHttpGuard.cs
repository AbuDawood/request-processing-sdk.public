using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Transactions;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Http;

/// <summary>Compares application messages with a private immutable request and authentic response.</summary>
internal sealed class OwnerHttpGuard : HttpMessageHandler
{
    private readonly OwnerHttpDestination _destination;
    private readonly CancellationToken _deadline;
    private readonly HttpMethod _method;
    private readonly Uri _uri;
    private readonly Dictionary<string, string> _headers;
    private readonly byte[]? _body;
    private readonly HttpContent? _input;
    private int _used;
    private HttpResponseMessage? _reply;
    private HttpContent? _output;
    private OwnerHttpResponse? _evidence;

    /// <summary>Freezes the approved wire mapping before giving a separate request to the host pipeline.</summary>
    /// <param name="destination">Sole authority for addresses and owner credentials.</param>
    /// <param name="context">The original verified invocation and its fresh delivery.</param>
    /// <param name="body">Canonical bytes only for the original mutation.</param>
    /// <param name="deadline">Independent deadline enforced even when application handlers discard cancellation.</param>
    internal OwnerHttpGuard(OwnerHttpDestination destination, LocalEntryInvocation context, byte[]? body, CancellationToken deadline)
    {
        if (!SignalDigest(context.Key) || !SignalDigest(context.OperationId) || !SignalDigest(context.InputDigest) ||
            !IngressMetadata.ValidId(context.CorrelationId) || !Guid.TryParseExact(context.Cause, "N", out var cause) ||
            cause == Guid.Empty || context.DeliveryId == Guid.Empty || context.AttemptId == Guid.Empty)
        {
            throw Blocked();
        }
        _destination = destination;
        _deadline = deadline;
        _method = context.IsLookup ? HttpMethod.Get : HttpMethod.Post;
        _uri = context.IsLookup ? destination.Lookup : destination.Submit;
        _headers = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Idempotency-Key"] = context.Key,
            ["X-Workflow-Operation"] = context.OperationId,
            ["X-Workflow-Input-Digest"] = context.InputDigest,
            ["X-Workflow-Attempt"] = context.AttemptId.ToString("N"),
            ["X-Workflow-Delivery"] = context.DeliveryId.ToString("N"),
            ["X-Workflow-Cause"] = context.Cause,
            ["X-Correlation-Id"] = context.CorrelationId
        };
        if (Activity.Current is { IdFormat: ActivityIdFormat.W3C, Id: { } trace })
        {
            _headers.Add("traceparent", trace);
        }
        _body = body?.ToArray();
        Request = Message();
        _input = Request.Content;
    }

    /// <summary>Supplies the uncredentialed application copy for this delivery only.</summary>
    internal HttpRequestMessage Request
    {
        get;
    }

    private static bool SignalDigest(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    private static ReleaseFailure Blocked() => new("entry-blocked");

    private HttpRequestMessage Message()
    {
        var request = new HttpRequestMessage(_method, _uri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        foreach (var (name, value) in _headers)
        {
            request.Headers.Add(name, value);
        }
        if (_body != null)
        {
            request.Content = Content(_body);
        }
        return request;
    }

    private static HttpContent Content(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes.ToArray());
        content.Headers.ContentLength = bytes.Length;
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    private static bool Single(HttpHeadersNonValidated fields, string name, string expected) =>
        fields.TryGetValues(name, out var values) && values.Count == 1 && values.Single() == expected;

    private static async Task<bool> Matches(HttpContent? content, byte[]? bytes, CancellationToken token)
    {
        if (bytes == null)
        {
            return content == null;
        }
        return content != null && content.Headers.NonValidated.Count == 2 &&
            Single(content.Headers.NonValidated, "Content-Length", bytes.Length.ToString(CultureInfo.InvariantCulture)) &&
            Single(content.Headers.NonValidated, "Content-Type", "application/json") &&
            (await content.ReadAsByteArrayAsync(token)).AsSpan().SequenceEqual(bytes);
    }

    private async Task VerifyRequestAsync(HttpRequestMessage request)
    {
        _deadline.ThrowIfCancellationRequested();
        var fields = request.Headers.NonValidated;
        if (!ReferenceEquals(request, Request) || request.Method.Method != _method.Method || request.RequestUri != _uri ||
            request.RequestUri?.OriginalString != _uri.OriginalString || request.Version != HttpVersion.Version11 ||
            request.VersionPolicy != HttpVersionPolicy.RequestVersionExact || request.Options.Any() ||
            fields.Count != _headers.Count || _headers.Any(pair => !Single(fields, pair.Key, pair.Value)) ||
            !ReferenceEquals(request.Content, _input) || !await Matches(request.Content, _body, _deadline))
        {
            throw Blocked();
        }
    }

    /// <summary>Denies synchronous transmission and poisons any attempted fallback.</summary>
    /// <param name="request">Application request.</param>
    /// <param name="cancellationToken">Caller deadline.</param>
    /// <returns>No synchronous delivery is supported.</returns>
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _used, 2);
        throw Blocked();
    }

    /// <summary>Spends one send right before validation and returns only a sanitized response copy.</summary>
    /// <param name="request">The unchanged application request.</param>
    /// <param name="cancellationToken">Additional cooperative host cancellation.</param>
    /// <returns>Original status and detached response without credentials, transport headers or addresses.</returns>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _used, 1, 0) != 0)
        {
            Interlocked.Exchange(ref _used, 2);
            throw Blocked();
        }
        await VerifyRequestAsync(request);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_deadline, cancellationToken);
        linked.Token.ThrowIfCancellationRequested();
        if (Transaction.Current != null)
        {
            throw Blocked();
        }
        try
        {
            return await ExchangeAsync(linked.Token);
        }
        catch (Exception)
        {
            // The outer pipeline must never receive exceptions from credentials or the private exchange.
            throw Blocked();
        }
    }

    private async Task<HttpResponseMessage> ExchangeAsync(CancellationToken token)
    {
        using var wire = Message();
        wire.Headers.Authorization = _destination.Authenticate();
        wire.Headers.ConnectionClose = true;
        using var client = _destination.Open();
        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _used) != 1 || Transaction.Current != null)
        {
            throw Blocked();
        }
        using var reply = await client.SendAsync(wire, HttpCompletionOption.ResponseContentRead, token);
        var status = reply.StatusCode;
        var bytes = status switch
        {
            HttpStatusCode.OK when Json(reply.Content.Headers) => await reply.Content.ReadAsByteArrayAsync(token),
            HttpStatusCode.Accepted or HttpStatusCode.NotFound => Array.Empty<byte>(),
            _ => throw Blocked()
        };
        _evidence = new(status, bytes);
        _output = Content(bytes);
        return _reply = new HttpResponseMessage(status) { Content = _output, ReasonPhrase = string.Empty };
    }

    private static bool Json(HttpContentHeaders headers) =>
        headers.NonValidated.TryGetValues("Content-Type", out var values) && values.Count == 1 &&
        !headers.Contains("Content-Encoding") && headers.ContentType is { } type &&
        string.Equals(type.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) &&
        (type.Parameters.Count == 0 || type.Parameters.Count == 1 &&
            string.Equals(type.CharSet?.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase));

    /// <summary>Requires one genuine response, unaltered on return through the entire host pipeline.</summary>
    /// <param name="reply">The response returned by the outermost application handler.</param>
    /// <returns>The private authenticated evidence, detached from all application-owned objects.</returns>
    internal async Task<OwnerHttpResponse> AcceptAsync(HttpResponseMessage reply)
    {
        await VerifyRequestAsync(Request);
        if (Interlocked.Exchange(ref _used, 2) != 1 || _evidence == null || !ReferenceEquals(reply, _reply) ||
            reply.StatusCode != _evidence.Status || reply.Version != HttpVersion.Version11 || reply.ReasonPhrase != "" ||
            reply.RequestMessage != null || reply.Headers.Any() || reply.TrailingHeaders.Any() ||
            !ReferenceEquals(_output, reply.Content) || !await Matches(reply.Content, _evidence.Body, _deadline))
        {
            throw Blocked();
        }
        _deadline.ThrowIfCancellationRequested();
        return _evidence;
    }

    /// <summary>Closes the send gate and releases detached copies even when a host discards the response.</summary>
    /// <param name="disposing">Whether to release managed messages.</param>
    protected override void Dispose(bool disposing)
    {
        Interlocked.Exchange(ref _used, 2);
        if (disposing)
        {
            Request.Dispose();
            _reply?.Dispose();
        }
        base.Dispose(disposing);
    }
}

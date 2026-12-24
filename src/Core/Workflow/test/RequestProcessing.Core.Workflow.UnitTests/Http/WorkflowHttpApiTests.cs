using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Http;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.UnitTests.Admissions;
using RequestProcessing.Core.Workflow.UnitTests.Ingress;
using RequestProcessing.Core.Workflow.UnitTests.Signals;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Ingress.IngressFixtures;

namespace RequestProcessing.Core.Workflow.UnitTests.Http;

/// <summary>Exercises authenticated HTTP requests through the existing admission and ordered reply coordinators.</summary>
public sealed class WorkflowHttpApiTests
{
    private const string Trace = "00-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa-bbbbbbbbbbbbbbbb-01";
    private const string Correlation = "X-Correlation-Id";

    private static WorkflowHttpApi<string> Api(IngressFixtures host) => new(host.Open(), WorkflowCaseTests.Input().Contract);

    private static HttpRequestMessage Post(string json) => new(HttpMethod.Post, "/mounted")
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static string Submission(string value = "one") => "{\"control\":" + Encoding.UTF8.GetString(Start) +
        ",\"input\":" + Encoding.UTF8.GetString(WorkflowCaseTests.Input().Contract.Capture(value).ToArray()) + "}";

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Null(response.RequestMessage);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        var value = JsonSerializer.Deserialize<T>(bytes)!;
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(value), bytes);
        return value;
    }

    private static async Task Refused(Task<HttpResponseMessage> call, HttpStatusCode status = HttpStatusCode.BadRequest,
        string code = "invalid-ingress")
    {
        using var response = await call;
        Assert.Equal(status, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.False(response.Headers.Contains(Correlation));
        Assert.Null(response.RequestMessage);
        Assert.Equal(JsonSerializer.Serialize(new
        {
            code
        }), await response.Content.ReadAsStringAsync());
    }

    /// <summary>Preserves the original keyed acceptance and separate case and run permissions across transports.</summary>
    /// <returns>Completion after checking public projections, conflict, absence and revoked access.</returns>
    [Fact]
    public async Task AdmissionAndInspectionNeverReturnTheHistoricalInput()
    {
        var host = await Create();
        var api = Api(host);
        using var submit = Post(Submission());
        submit.Headers.Add(Correlation, "original");
        using var accepted = await api.StartAsync(submit);
        var receipt = await Read<AdmissionReceipt>(accepted);
        Assert.Equal("original", Assert.Single(accepted.Headers.GetValues(Correlation)));
        Assert.Equal("original", host.Winners[receipt.RunId].Correlation);
        Assert.Equal(receipt, await host.Submit());
        using var replay = Post(Submission());
        using var repeated = await api.StartAsync(replay);
        Assert.Equal(receipt, await Read<AdmissionReceipt>(repeated));
        using var changed = Post(Submission("changed"));
        await Refused(api.StartAsync(changed), HttpStatusCode.Conflict, "command-conflict");
        Assert.Single(host.Winners);

        var visible = new WorkflowInspection(receipt.RunId, receipt.AcceptedUtc, "review");
        using var byRun = Post(Encoding.UTF8.GetString(Run(receipt.RunId)));
        using var byCase = Post(Encoding.UTF8.GetString(Case));
        host.Allowed = [AdmissionAction.ReadCase];
        using var found = await api.InspectCaseAsync(byCase);
        Assert.Equal(visible, await Read<WorkflowInspection>(found));
        await Refused(api.InspectAsync(byRun), HttpStatusCode.Forbidden, "admission-forbidden");
        host.Allowed = [AdmissionAction.ReadRun];
        using var inspected = await api.InspectAsync(byRun);
        Assert.Equal(visible, await Read<WorkflowInspection>(inspected));
        await Refused(api.InspectCaseAsync(byCase), HttpStatusCode.Forbidden, "admission-forbidden");
        host.Identity = host.Identity with
        {
            Scope = new("test", "west"),
            Tenant = "tenantB"
        };
        await Refused(api.InspectAsync(byRun), HttpStatusCode.NotFound, "not-found");
        host.Revoked = true;
        await Refused(api.InspectAsync(byRun), HttpStatusCode.Forbidden, "admission-forbidden");
    }

    /// <summary>Rejects reserved, ambiguous or malformed diagnostic and authority controls before any lookup.</summary>
    /// <returns>Completion without a command permission check or case lookup.</returns>
    [Fact]
    public async Task HostMetadataCannotBeSuppliedOrOverriddenByTheCaller()
    {
        var host = new IngressFixtures();
        var api = Api(host);
        foreach (var name in new[] { "Authorization", "Cookie", "X-Tenant", "X-Actor", "X-Producer", "X-Cause",
            "X-Reply-Reference", "X-Destination", "Idempotency-Key", "baggage", "tracestate", "X-Forwarded-Host" })
        {
            using var request = Post(Submission());
            Assert.True(request.Headers.TryAddWithoutValidation(name, "private"));
            await Refused(api.StartAsync(request));
        }
        foreach (var (name, value) in new[] { (Correlation, "ok"), ("traceparent", Trace) })
        {
            using var duplicate = Post(Submission());
            duplicate.Headers.Add(name, value);
            duplicate.Headers.Add(name.ToUpperInvariant(), value);
            await Refused(api.StartAsync(duplicate));
        }
        foreach (var (name, value) in new[]
        {
            (Correlation, "one,two"), (Correlation, "bad\r\nvalue"), (Correlation, new string('x', 4097)),
            ("traceparent", Trace.ToUpperInvariant()), ("traceparent", Trace.Replace('a', '0'))
        })
        {
            using var invalid = Post(Submission());
            Assert.True(invalid.Headers.TryAddWithoutValidation(name, value));
            await Refused(api.StartAsync(invalid));
        }
        using var forged = Post(Submission());
        forged.Headers.Add(Correlation, "unapproved");
        host.AllowCorrelation = false;
        await Refused(api.StartAsync(forged), HttpStatusCode.Forbidden, "admission-forbidden");
        Assert.Empty(host.Calls);
    }

    /// <summary>Checks the exact body contract, decoded duplicates, UTF-8 validity, length and original schema.</summary>
    /// <returns>Completion without any admission effects.</returns>
    [Fact]
    public async Task InvalidBodiesFailBeforeAuthorization()
    {
        var host = new IngressFixtures();
        var api = Api(host);
        var sample = Submission();
        foreach (var json in new[]
        {
            "[]", sample + "{}", sample.Insert(1, "\"contr\\u006fl\":{},"),
            sample.Insert(1, "\"tenant\":\"east\","),
            sample.Replace("\"subject\":", "\"s\\u0075bject\":\"42\",\"subject\":"),
            sample.Replace("\"key\":", "\"cause\":\"private\",\"key\":"),
            sample.Replace("\"key\":", "\"correlation\":\"mixed\",\"key\":"),
            sample.Replace("\"42\"", "\"\\ud800\""),
            sample.Replace("\"entry\"", "\"other\""),
            sample.Replace("\"control\":{", "\"control\":{" + new string(' ', 4097)),
            sample.Replace("\"input\":{", "\"input\":{" + new string(' ', 65536))
        })
        {
            using var request = Post(json);
            await Refused(api.StartAsync(request));
        }
        using var wrongType = Post(sample);
        wrongType.Content!.Headers.ContentType!.CharSet = "utf-16";
        await Refused(api.StartAsync(wrongType));
        using var wrongLength = Post(sample);
        wrongLength.Content!.Headers.ContentLength = 1;
        await Refused(api.StartAsync(wrongLength));
        using var repeated = Post(sample);
        Assert.True(repeated.Content!.Headers.TryAddWithoutValidation("Content-Type", "application/json"));
        await Refused(api.StartAsync(repeated));
        var bytes = Encoding.UTF8.GetBytes(sample);
        bytes[bytes.AsSpan().IndexOf("42"u8)] = 0xff;
        using var invalidUtf8 = new HttpRequestMessage(HttpMethod.Post, "/mounted") { Content = new ByteArrayContent(bytes) };
        invalidUtf8.Content.Headers.ContentType = new("application/json");
        await Refused(api.StartAsync(invalidUtf8));
        var stream = new UnboundedBody();
        using var oversized = new HttpRequestMessage(HttpMethod.Post, "/mounted") { Content = stream };
        oversized.Content.Headers.ContentType = new("application/json");
        await Refused(api.StartAsync(oversized));
        Assert.False(stream.Finished);
        using var wrongMethod = Post(sample);
        wrongMethod.Method = HttpMethod.Get;
        await Refused(api.StartAsync(wrongMethod));
        using var query = Post(sample);
        query.RequestUri = new Uri("/mounted?tenant=west", UriKind.Relative);
        await Refused(api.StartAsync(query));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.StartAsync(query, new(true)));
        Assert.Empty(host.Calls);
    }

    /// <summary>Includes the original HTTP header names and values in the four KiB control budget.</summary>
    /// <returns>Completion after accepting the exact limit and rejecting one extra byte without a read.</returns>
    [Fact]
    public async Task DiagnosticHeadersShareTheControlBudget()
    {
        var host = await Create();
        var receipt = await host.Submit();
        var api = Api(host);
        var body = Encoding.UTF8.GetString(Run(receipt.RunId));
        HttpRequestMessage Inspect(int extra)
        {
            var length = 4096 - Correlation.Length - "ok".Length - "traceparent".Length - Trace.Length;
            var message = Post(body.PadRight(length + extra));
            message.Headers.Add(Correlation, "ok");
            message.Headers.Add("traceparent", Trace);
            return message;
        }
        using var exact = Inspect(0);
        using var response = await api.InspectAsync(exact);
        Assert.Equal(receipt.RunId, (await Read<WorkflowInspection>(response)).RunId);
        host.Calls.Clear();
        using var tooLong = Inspect(1);
        await Refused(api.InspectAsync(tooLong));
        Assert.Empty(host.Calls);
    }

    /// <summary>Separates approved correlation from trace ancestry across concurrent asynchronous callers.</summary>
    /// <returns>Completion after restoring the caller's activity and tolerating an unavailable diagnostic sink.</returns>
    [Fact]
    public async Task TraceAndCorrelationAreScopedToEachCall()
    {
        var previous = Activity.Current;
        async Task Check(bool west, string parent, string correlation)
        {
            var host = await Create(west);
            var observed = new List<string?>();
            host.Pause = async _ => await Task.Yield();
            var ingress = host.Open(_ =>
            {
                observed.Add(Activity.Current?.ParentId);
                throw new IOException("private");
            });
            var api = new WorkflowHttpApi<string>(ingress, WorkflowCaseTests.Input().Contract);
            using var request = Post(Submission());
            request.Headers.Add("traceparent", parent);
            request.Headers.Add(Correlation, correlation);
            using var response = await api.StartAsync(request);
            var receipt = await Read<AdmissionReceipt>(response);
            Assert.Equal(new[] { parent, parent }, observed);
            Assert.Equal(correlation, host.Winners[receipt.RunId].Correlation);
            Assert.Equal(correlation, Assert.Single(response.Headers.GetValues(Correlation)));
            Assert.False(response.Headers.Contains("traceparent"));
            Assert.Same(previous, Activity.Current);
        }
        await Task.WhenAll(Check(false, Trace, "east"), Check(true, Trace.Replace('a', 'c'), "west"));
    }

    private static string Signal(IngressFixtures host)
    {
        var reader = new WorkflowDataContract<string>("answer", 1, WorkflowDataRole.OperationResult,
            [new("value", WorkflowFieldType.String)], text => new Dictionary<string, object?> { ["value"] = text },
            fields => (string)fields["value"]!);
        var id = host.Identity;
        var target = new ReplyTarget(Guid.NewGuid(), $"start/{Guid.NewGuid():N}", "op", "key", new string('a', 64),
            new("group", 1), new("article", 1, new string('b', 64)), 1);
        host.History = [new("protected", id.Scope, id.Tenant, id.Owner, id.Producer, target, "original", null,
            "submit", new(reader.Id, reader.Version, reader.Digest), reader)];
        var payload = new OperationResult<string>("submit", reader, "private").Payload;
        return "{\"control\":{\"reference\":\"protected\",\"messageId\":\"m1\"},\"result\":" +
            Encoding.UTF8.GetString(payload.ToArray()) + "}";
    }

    /// <summary>Reconciles an uncertain terminal receipt under the same identity without a trace or provider call.</summary>
    /// <returns>Completion after checking canonical bytes, protected history, aliases and live revocation.</returns>
    [Fact]
    public async Task UncertainSignalKeepsItsOriginalAcceptanceAndRequiresFreshAuthority()
    {
        var host = new IngressFixtures();
        var store = new SignalProbe { Fault = "commit-uncertain" };
        var api = new WorkflowHttpSignals<string>(new(host, Scopes, host, store));
        var body = Signal(host);
        using var request = Post(body);
        await Refused(api.SignalAsync(request), HttpStatusCode.ServiceUnavailable, "commit-uncertain");
        Assert.Single(store.Inputs);
        store.Fault = null;
        using var replay = await api.SignalAsync(request);
        var original = await Read<SignalReceipt>(replay);
        Assert.Equal("parked", original.Disposition);
        Assert.Equal(host.History[0].Target.Run, original.RunId);
        Assert.False(replay.Headers.Contains(Correlation));
        using var alias = Post(body.Replace("\"m1\"", "\"m2\""));
        alias.Headers.Add(Correlation, "original");
        using var repeated = await api.SignalAsync(alias);
        Assert.Equal(original, await Read<SignalReceipt>(repeated));
        Assert.Equal("original", Assert.Single(repeated.Headers.GetValues(Correlation)));
        Assert.Single(store.Inputs.Select(i => i.Digest()).Distinct());
        using var changed = Post(body.Replace("\"private\"", "\"different\""));
        await Refused(api.SignalAsync(changed), HttpStatusCode.Conflict, "signal-conflict");
        var before = store.Inputs.Count;
        host.Revoked = true;
        await Refused(api.SignalAsync(request), HttpStatusCode.Forbidden, "admission-forbidden");
        Assert.Equal(before, store.Inputs.Count);
        Assert.Empty(store.Calls);
    }

    /// <summary>Rejects forged reply associations and noncanonical result evidence without storing any receipt.</summary>
    /// <returns>Completion once the guarded store remains untouched.</returns>
    [Fact]
    public async Task ReplyEvidenceCannotChooseItsOwnAuthorityOrOperation()
    {
        var host = new IngressFixtures();
        var store = new SignalProbe();
        var api = new WorkflowHttpSignals<string>(new(host, Scopes, host, store));
        var body = Signal(host);
        foreach (var invalid in new[]
        {
            body.Replace("\"messageId\":", "\"operation\":\"forged\",\"messageId\":"),
            body.Replace("\"messageId\":", "\"messageId\":\"duplicate\",\"messageId\":"),
            body.Replace("\"result\":{", "\"result\":{ "),
            body.Replace("\"answer\"", "\"other\"")
        })
        {
            using var request = Post(invalid);
            await Refused(api.SignalAsync(request));
        }
        using var wrong = Post(body.Replace("\"protected\"", "\"foreign\""));
        await Refused(api.SignalAsync(wrong), HttpStatusCode.Forbidden, "admission-forbidden");
        using var conflicting = Post(body);
        conflicting.Headers.Add(Correlation, "different");
        await Refused(api.SignalAsync(conflicting), HttpStatusCode.Forbidden, "admission-forbidden");
        using var request2 = Post(body);
        host.Identity = host.Identity with
        {
            Producer = "outsider"
        };
        await Refused(api.SignalAsync(request2), HttpStatusCode.Forbidden, "admission-forbidden");
        Assert.Empty(store.Inputs);
    }

    private sealed class UnboundedBody : HttpContent
    {
        /// <summary>Indicates that the receiver incorrectly buffered the entire oversized body.</summary>
        internal bool Finished
        {
            get; private set;
        }

        /// <summary>Simulates a body whose total size is unknown before reading.</summary>
        /// <param name="length">Unavailable length.</param>
        /// <returns>False to require bounded streaming.</returns>
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        /// <summary>Writes an oversized body with no declared content length.</summary>
        /// <param name="stream">Bounded receiving stream.</param>
        /// <param name="context">Optional HTTP transport context.</param>
        /// <returns>Completion only when unexpectedly accepted.</returns>
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(new byte[70000]);
            Finished = true;
        }
    }
}

using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using RequestProcessing.Core.Workflow.Http;
using RequestProcessing.Core.Workflow.Releases;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Http;

/// <summary>Challenges the application boundary with a credential provider that stops before network access.</summary>
public sealed class OwnerHttpTransportTests
{
    private static readonly Uri Submit = new("https://127.0.0.1:4443/reserve");
    private static readonly Uri Lookup = new("https://127.0.0.1:4443/receipt");
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);
    private const string Private = "credential-source-detail";
    private int _authenticated;

    private AuthenticationHeaderValue Credentials()
    {
        _authenticated++;
        throw new IOException(Private);
    }

    /// <summary>Allows only canonical, separate paths and restricts test certificates to numeric loopback.</summary>
    [Fact]
    public void DestinationRestrictsRoutingAndTestTrust()
    {
        var pin = new string('A', 64);
        _ = new OwnerHttpDestination(Submit, Lookup, Credentials, Budget, pin);
        var production = new Uri("https://owner.example/reserve");
        var receipt = new Uri(production, "/receipt");
        _ = new OwnerHttpDestination(production, receipt, Credentials, Budget);
        Assert.Throws<ArgumentException>(() => new OwnerHttpDestination(production, receipt, Credentials, Budget, pin));
        Assert.Throws<ArgumentException>(() => new OwnerHttpDestination(Submit, Lookup, Credentials, Budget, pin.ToLowerInvariant()));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OwnerHttpDestination(Submit, Lookup, Credentials, TimeSpan.Zero));
        foreach (var url in new[]
        {
            "reserve", "http://127.0.0.1:4443/reserve", "https://user:token@127.0.0.1:4443/reserve",
            "https://127.0.0.1:4444/reserve", "https://127.0.0.1:4443/Receipt", "https://127.0.0.1:4443/reserve?key=x",
            "https://127.0.0.1:4443/reserve#tag", "https://127.0.0.1:4443/reserve%2fother", "https://127.0.0.1:4443/a/../reserve"
        })
        {
            Assert.Throws<ArgumentException>(() => new OwnerHttpDestination(new Uri(url, UriKind.RelativeOrAbsolute),
                Lookup, Credentials, Budget));
        }
        Assert.Equal(0, _authenticated);
    }

    /// <summary>Both roles give the host only the approved fields and block replay after a private failure.</summary>
    /// <param name="read">Whether this is the authorized receipt lookup.</param>
    /// <returns>The guarded mutation or query exercise.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreservesIdentityAndSpendsOneDelivery(bool read)
    {
        var (descriptor, send, lookup) = await HttpEntryTests.ContextsAsync();
        using var activity = new Activity("owner").SetIdFormat(ActivityIdFormat.W3C).AddBaggage("hidden", Private).Start();
        var context = read ? lookup : send;
        var failures = new List<string>();
        var destination = new OwnerHttpDestination(Submit, Lookup, Credentials, Budget);
        var calls = 0;
        var matches = false;
        Dictionary<string, string>? fields = null;
        var transport = new OwnerHttpTransport(destination, terminal =>
            new Probe(request =>
            {
                calls++;
                matches = request.Method == (read ? HttpMethod.Get : HttpMethod.Post) &&
                    request.RequestUri == (read ? Lookup : Submit) && request.Version == HttpVersion.Version11 &&
                    request.VersionPolicy == HttpVersionPolicy.RequestVersionExact &&
                    (read ? request.Content == null : request.Content?.Headers.ContentType?.MediaType == "application/json");
                fields = request.Headers.ToDictionary(h => h.Key, h => h.Value.Single());
            }, failures)
            {
                InnerHandler = terminal
            });
        Task Invoke(OwnerHttpTransport current) => read
            ? new HttpReceiptQuery<string>(descriptor, current).LookupAsync(context, default)
            : new HttpEntryHandler<string, string>(descriptor, current).InvokeAsync(context, "", default);

        await Blocked(() => Invoke(transport));
        await Blocked(() => Invoke(new OwnerHttpTransport(destination)));
        Assert.Equal(1, calls);
        Assert.True(matches);
        Assert.Equal(new Dictionary<string, string>
        {
            ["Idempotency-Key"] = send.Key,
            ["X-Workflow-Operation"] = send.OperationId,
            ["X-Workflow-Input-Digest"] = send.InputDigest,
            ["X-Workflow-Attempt"] = send.AttemptId.ToString("N"),
            ["X-Workflow-Delivery"] = context.DeliveryId.ToString("N"),
            ["X-Workflow-Cause"] = send.Cause,
            ["X-Correlation-Id"] = send.CorrelationId,
            ["traceparent"] = activity.Id!
        }, fields);
        Assert.NotEqual(send.DeliveryId, lookup.DeliveryId);
        Assert.Equal(2, failures.Count);
        Assert.All(failures, error => Assert.DoesNotContain(Private, error));
        Assert.Equal(1, _authenticated);
    }

    /// <summary>Refuses rewritten controls before requesting even the destination credential.</summary>
    /// <param name="change">The host modification or attempted bypass.</param>
    /// <returns>The rejected pipeline execution.</returns>
    [Theory]
    [InlineData("host")]
    [InlineData("lookup-write")]
    [InlineData("key")]
    [InlineData("extra")]
    [InlineData("authorization")]
    [InlineData("options")]
    [InlineData("body")]
    [InlineData("content-type")]
    [InlineData("detached")]
    [InlineData("fabricated")]
    public async Task RejectsTamperingAndBypass(string change)
    {
        var (descriptor, send, lookup) = await HttpEntryTests.ContextsAsync();
        var calls = 0;
        var failures = new List<string>();
        var transport = new OwnerHttpTransport(new(Submit, Lookup, Credentials, Budget), terminal =>
            change == "detached" ? new Probe(_ => calls++, failures) : new Probe(request =>
            {
                calls++;
                switch (change)
                {
                    case "host":
                        request.RequestUri = new Uri("https://other.example/reserve");
                        break;
                    case "lookup-write":
                        request.Method = HttpMethod.Post;
                        break;
                    case "key":
                        request.Headers.Add("Idempotency-Key", "second");
                        break;
                    case "extra":
                        request.Headers.Add("X-Workflow-Tenant", "other");
                        break;
                    case "authorization":
                        request.Headers.Authorization = new("Bearer", "caller");
                        break;
                    case "options":
                        request.Options.Set(new HttpRequestOptionsKey<int>("route"), 1);
                        break;
                    case "body":
                        request.Content = new StringContent("{}");
                        break;
                    case "content-type":
                        request.Content!.Headers.TryAddWithoutValidation("Content-Type", "text/plain");
                        break;
                }
            }, failures, change == "fabricated")
            {
                InnerHandler = terminal
            });
        if (change == "lookup-write")
        {
            await Blocked(() => new HttpReceiptQuery<string>(descriptor, transport).LookupAsync(lookup, default));
        }
        else
        {
            await Blocked(() => new HttpEntryHandler<string, string>(descriptor, transport).InvokeAsync(send, "", default));
        }
        Assert.Equal(change == "detached" ? 0 : 1, calls);
        Assert.Equal(change is "detached" or "fabricated" ? 0 : 2, failures.Count);
        Assert.Equal(0, _authenticated);
    }

    private static async Task Blocked(Func<Task> call)
    {
        var failure = await Assert.ThrowsAsync<ReleaseFailure>(call);
        Assert.Equal("entry-blocked", failure.Code);
        Assert.DoesNotContain(Private, failure.ToString());
    }

    private sealed class Probe(Action<HttpRequestMessage> inspect, List<string> failures, bool bypass = false) : DelegatingHandler
    {
        /// <summary>Simulates an application that hides both the initial failure and an attempted retry.</summary>
        /// <param name="request">Application copy of the request.</param>
        /// <param name="cancellationToken">Exchange deadline.</param>
        /// <returns>A fabricated pending receipt when the owner is unreachable.</returns>
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            inspect(request);
            for (var i = 0; !bypass && i < 2; i++)
            {
                try
                {
                    return await base.SendAsync(request, cancellationToken);
                }
                catch (Exception error)
                {
                    failures.Add(error.ToString());
                }
            }
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }
}

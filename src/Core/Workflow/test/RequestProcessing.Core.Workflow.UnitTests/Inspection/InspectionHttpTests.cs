using System.Net;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Http;
using RequestProcessing.Core.Workflow.Inspection;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Inspection;

/// <summary>Exercises read-only navigation using the host-authenticated HTTP boundary.</summary>
public sealed class InspectionHttpTests
{
    /// <summary>Restricts sensitive filters, fields and links under each live grant.</summary>
    [Fact]
    public async Task ProtectedFieldsCannotBeGuessedFromTheListOrTheDetail()
    {
        var host = new InspectionHost();
        var first = InspectionHost.Fact(1) with
        {
            Attempt = new("secret-operation", "attempt", 1, 1, "rule@1", "reserved", "initial"),
            Issue = new("incident", "server returned secret body and SQL", "secret-operation")
        };
        var second = new RunObservation("done", 2, 2, InspectionHost.Start.AddSeconds(2), "v2", 2, "rejected", [], true);
        host.Set(InspectionHost.Evidence("R", first, second));
        var api = new WorkflowInspectionApi(host.Reader);
        var issue = await Get(api, "issues?runId=R&visitId=v1&issueId=incident");
        Assert.Contains("operation.issue", issue);
        Assert.DoesNotContain("secret body", issue);
        Assert.Contains("initial", await Get(api, "attempts?runId=R&operationId=secret-operation"));
        Assert.Contains("rejected", await Get(api, "run?runId=R"));
        Assert.Contains("trace-17", await Get(api, "runs?correlationId=trace-17"));
        host.Grant = InspectionHost.Full with
        {
            Diagnostics = false,
            ShowPlacement = false,
            ShowOperations = false,
            TerminalLabels = false
        };
        foreach (var path in new[] { "runs", "run?runId=R", "visit?runId=R&visitId=v1" })
        {
            var text = await Get(api, path);
            foreach (string hidden in new[] { "rejected", "operation.issue", "incident", "trace-17", "secret", "groupId", "initial" })
            {
                Assert.DoesNotContain(hidden, text);
            }
        }
        using var filtered = JsonDocument.Parse(await Get(api, "runs?node=rejected"));
        Assert.Equal(0, filtered.RootElement.GetProperty("total").GetInt32());
        foreach (string path in new[] { "issues?runId=R", "issues?runId=unknown", "runs?code=operation.issue",
            "attempts?runId=R&operationId=secret-operation", "runs?correlationId=trace-17" })
        {
            await Get(api, path, HttpStatusCode.Forbidden);
        }
        host.Grant = InspectionHost.Full with
        {
            Tenant = "west"
        };
        Assert.Equal(await Get(api, "run?runId=R", HttpStatusCode.NotFound),
            await Get(api, "run?runId=unknown", HttpStatusCode.NotFound));
        host.Grant = null;
        await Get(api, "run?runId=R", HttpStatusCode.Forbidden);
    }

    /// <summary>Rejects command verbs, bodies and ambiguous query controls before consulting the store.</summary>
    [Fact]
    public async Task InvalidQueriesDoNotReachTheSource()
    {
        var host = new InspectionHost();
        var calls = 0;
        host.OnRead = () => calls++;
        var api = new WorkflowInspectionApi(host.Reader);
        foreach (string query in new[] { "run?runId=A&runId=B", "run?runId=R&tenant=other", "runs?hasOpenIssue=yes",
            "runs?waitLongerThanSeconds=-1", "runs?limit=0", "visit?runId=R", "runs?filter=", "issues?runId=R&claim=yes" })
        {
            await Get(api, query, HttpStatusCode.BadRequest);
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://host.test/inspection/run?runId=R");
        using var command = await api.ReadAsync(request);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, command.StatusCode);
        Assert.Equal("GET", Assert.Single(command.Content.Headers.Allow));
        using var body = new HttpRequestMessage(HttpMethod.Get, request.RequestUri) { Content = new StringContent("{}") };
        using var rejected = await api.ReadAsync(body);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(0, calls);
    }

    /// <summary>Preserves last verified evidence through outages without counting a missing source as empty.</summary>
    [Fact]
    public async Task OutageAndPartialReadsRemainDistinctFromAnEmptyResult()
    {
        var host = new InspectionHost();
        var api = new WorkflowInspectionApi(host.Reader);
        host.Source = new([InspectionHost.Evidence("R", InspectionHost.Fact(1))], host.Now,
            Partial: true, Stale: true, Available: false);
        var detail = await Get(api, "run?runId=R");
        Assert.Contains("awaiting", detail);
        Assert.Contains("unavailable", detail);
        await Get(api, "run?runId=missing", HttpStatusCode.ServiceUnavailable);
        await Get(api, "visit?runId=R&visitId=v2", HttpStatusCode.ServiceUnavailable);
        host.OnRead = () => throw new IOException("internal provider path with credentials");
        var error = await Get(api, "runs", HttpStatusCode.ServiceUnavailable);
        Assert.DoesNotContain("credentials", error);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Reader.ListRunsAsync(cancellationToken: cancellation.Token));
    }

    /// <summary>Checks status, caching and serialized output for one request.</summary>
    private static async Task<string> Get(WorkflowInspectionApi api, string path, HttpStatusCode status = HttpStatusCode.OK)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://host.test/inspection/" + path);
        using var response = await api.ReadAsync(request);
        Assert.Equal(status, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return await response.Content.ReadAsStringAsync();
    }
}

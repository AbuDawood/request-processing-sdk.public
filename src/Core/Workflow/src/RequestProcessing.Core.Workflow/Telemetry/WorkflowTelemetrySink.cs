using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace RequestProcessing.Core.Workflow.Telemetry;

/// <summary>Writes bounded structured records to console and an optional host-selected Seq-compatible endpoint.</summary>
public sealed class WorkflowTelemetrySink : IAsyncDisposable
{
    private readonly Channel<WorkflowLog> records;
    private readonly CancellationTokenSource stop;
    private readonly Task pump;
    private readonly HttpClient? client;
    private readonly string application;
    private readonly TextWriter output;
    private readonly TimeSpan timeout;
    private long dropped;
    private long failed;
    private long delivered;

    /// <summary>Creates one background writer. No web request is made unless the host explicitly configures a sink.</summary>
    /// <param name="application">Host-owned application label, limited to lowercase letters, digits, dots and hyphens.</param>
    /// <param name="console">Structured text destination, defaulting to standard output.</param>
    /// <param name="seq">Optional HTTPS origin. Plain HTTP is restricted to a literal loopback address.</param>
    /// <param name="apiKey">Optional ingestion credential used exclusively on the selected origin.</param>
    /// <param name="capacity">Maximum retained records awaiting delivery, between one and 4096.</param>
    /// <param name="timeout">Maximum duration per export, defaulting to two seconds.</param>
    /// <param name="cancellationToken">Stops the writer without changing workflow cancellation or decisions.</param>
    public WorkflowTelemetrySink(string application, TextWriter? console = null, Uri? seq = null, string? apiKey = null,
        int capacity = 256, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        this.timeout = timeout ?? TimeSpan.FromSeconds(2);
        if (application is not { Length: >= 1 and <= 64 } || !char.IsAsciiLetterLower(application[0]) ||
            application.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not ('.' or '-')) ||
            capacity is < 1 or > 4096 || this.timeout < TimeSpan.FromMilliseconds(10) ||
            this.timeout > TimeSpan.FromSeconds(10) || apiKey != null &&
            (seq == null || apiKey.Length is < 1 or > 256 || apiKey.Any(c => c is < '!' or > '~')))
        {
            throw new ArgumentException("Invalid workflow telemetry settings.");
        }
        if (seq != null)
        {
            if (!seq.IsAbsoluteUri || seq.UserInfo.Length != 0 || seq.Host.Length == 0 ||
                seq.Query.Length != 0 || seq.Fragment.Length != 0 || seq.AbsolutePath != "/" ||
                seq.Scheme != Uri.UriSchemeHttps && !(seq.Scheme == Uri.UriSchemeHttp &&
                    IPAddress.TryParse(seq.IdnHost, out var ip) && IPAddress.IsLoopback(ip)))
            {
                throw new ArgumentException("An approved telemetry origin is required.");
            }
            client = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                ActivityHeadersPropagator = null
            })
            {
                BaseAddress = seq,
                Timeout = this.timeout
            };
            if (apiKey != null)
            {
                client.DefaultRequestHeaders.Add("X-Seq-ApiKey", apiKey);
            }
        }

        this.application = application;
        output = console ?? Console.Out;
        stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        records = Channel.CreateBounded<WorkflowLog>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            AllowSynchronousContinuations = false
        });
        if (ExecutionContext.IsFlowSuppressed())
        {
            pump = Task.Run(DrainAsync);
        }
        else
        {
            using var suppression = ExecutionContext.SuppressFlow();
            pump = Task.Run(DrainAsync);
        }
    }

    /// <summary>Gets the number of records refused by the bounded writer.</summary>
    public long Dropped => Interlocked.Read(ref dropped);

    /// <summary>Gets the number of failed console or HTTP writes, without exposing sink errors.</summary>
    public long Failed => Interlocked.Read(ref failed);

    /// <summary>Gets the number of successful HTTP submissions, independent of the workflow outcome.</summary>
    public long Delivered => Interlocked.Read(ref delivered);

    /// <summary>Offers one SDK-created observation without waiting for any sink.</summary>
    /// <param name="entry">Bounded record with SDK-owned property names.</param>
    public void Write(WorkflowLog entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (stop.IsCancellationRequested || !records.Writer.TryWrite(entry))
        {
            Interlocked.Increment(ref dropped);
        }
    }

    private async Task DrainAsync()
    {
        try
        {
            await foreach (var entry in records.Reader.ReadAllAsync(stop.Token))
            {
                if (stop.IsCancellationRequested)
                {
                    break;
                }
                var properties = new Dictionary<string, object>(entry.Fields)
                {
                    ["@t"] = entry.AtUtc.UtcDateTime,
                    ["@mt"] = "Workflow {Boundary} {Code}",
                    ["@i"] = "0000c801",
                    ["Application"] = application,
                    ["Code"] = entry.Code,
                    ["ElapsedMs"] = entry.Elapsed.TotalMilliseconds
                };
                var line = JsonSerializer.Serialize(properties);
                try
                {
                    await output.WriteLineAsync(line.AsMemory(), stop.Token).WaitAsync(timeout, stop.Token);
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref failed);
                }
                if (client != null && !stop.IsCancellationRequested)
                {
                    try
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Post, "ingest/clef")
                        {
                            Content = new StringContent(line + "\n", Encoding.UTF8, "application/vnd.serilog.clef")
                        };
                        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token);
                        if (response.IsSuccessStatusCode)
                        {
                            Interlocked.Increment(ref delivered);
                        }
                        else
                        {
                            Interlocked.Increment(ref failed);
                        }
                    }
                    catch (Exception)
                    {
                        Interlocked.Increment(ref failed);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Shutdown cannot initiate another submission.
        }
    }

    /// <summary>Closes admission and bounds the final drain independently of business work.</summary>
    /// <returns>Completion after the writer is stopped or the shutdown budget is exhausted.</returns>
    public async ValueTask DisposeAsync()
    {
        if (!records.Writer.TryComplete())
        {
            return;
        }
        stop.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await pump.WaitAsync(stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            await pump.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        finally
        {
            client?.Dispose();
            stop.Dispose();
        }
    }
}

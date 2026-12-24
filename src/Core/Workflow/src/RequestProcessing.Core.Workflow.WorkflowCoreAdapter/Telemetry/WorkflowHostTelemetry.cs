using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using RequestProcessing.Core.Workflow.Telemetry;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Telemetry;

/// <summary>Bridges the SDK's bounded observations to typed host logs and an authorized health snapshot.</summary>
public sealed partial class WorkflowHostTelemetry : IHealthCheck
{
    private readonly Func<CancellationToken, Task<WorkflowHealth>> read;

    /// <summary>Configures a health probe without a worker or execution grant.</summary>
    /// <param name="read">Host query that rechecks access to the visible aggregate on each call.</param>
    public WorkflowHostTelemetry(Func<CancellationToken, Task<WorkflowHealth>> read) =>
        this.read = read ?? throw new ArgumentNullException(nameof(read));

    /// <summary>Installs typed log events and scopes for application handlers and runtime observations.</summary>
    /// <typeparam name="T">Approved host category for the handler.</typeparam>
    /// <param name="logger">Logger configured by the application host.</param>
    /// <param name="sink">Optional separate bounded console and HTTP writer.</param>
    /// <returns>Per-host installation to activate around the incoming call or worker lifetime.</returns>
    public static WorkflowTelemetry Create<T>(ILogger<T> logger, WorkflowTelemetrySink? sink = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        return new WorkflowTelemetry(record =>
        {
            sink?.Write(record);
            Observation(logger, record.Code, record.Elapsed.TotalMilliseconds);
        }, fields => logger.BeginScope(fields));
    }

    [LoggerMessage(EventId = 51201, Level = LogLevel.Information, Message = "Workflow {Code} after {ElapsedMs} ms")]
    private static partial void Observation(ILogger logger, string code, double elapsedMs);

    [LoggerMessage(EventId = 51202, Level = LogLevel.Information, Message = "Workflow handler observed the invocation")]
    private static partial void Observed(ILogger logger);

    /// <summary>Emits an intentional typed handler event in the current automatic delivery scope.</summary>
    /// <typeparam name="T">Host handler category.</typeparam>
    /// <param name="logger">Standard injected logger. Caller-supplied message fields are not accepted.</param>
    public static void Handler<T>(ILogger<T> logger)
    {
        try
        {
            Observed(logger);
        }
        catch (Exception)
        {
            // The caller may already have committed an effect.
        }
    }

    /// <inheritdoc/>
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var health = await read(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var status = health.Status switch
            {
                "healthy" => HealthStatus.Healthy,
                "degraded" => HealthStatus.Degraded,
                _ => HealthStatus.Unhealthy
            };
            var data = new Dictionary<string, object>
            {
                ["backlog"] = health.Backlog,
                ["partial"] = health.Partial,
                ["stale"] = health.Stale,
                ["available"] = health.Available
            };
            if (health.ReadyAge is { } ready)
            {
                data.Add("readySeconds", ready.TotalSeconds);
            }
            if (health.WaitAge is { } wait)
            {
                data.Add("waitSeconds", wait.TotalSeconds);
            }
            if (health.ProjectionLag is { } lag)
            {
                data.Add("lagSeconds", lag.TotalSeconds);
            }
            return new HealthCheckResult(status, health.Status, data: data);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception)
        {
            return HealthCheckResult.Unhealthy("unavailable");
        }
    }
}

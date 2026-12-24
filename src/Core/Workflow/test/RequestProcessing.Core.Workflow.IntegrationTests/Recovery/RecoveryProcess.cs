using System.Diagnostics;
using System.Text.Json;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Recovery;

/// <summary>Supervises a single private worker and keeps redacted evidence even when no report is returned.</summary>
internal static class RecoveryProcess
{
    /// <summary>Launches an isolated phase and verifies its process identity before returning a report.</summary>
    /// <param name="worker">Absolute path of the pinned worker.</param>
    /// <param name="phase">Worker command for this attempt.</param>
    /// <param name="slot">Private allocation alias.</param>
    /// <param name="folder">Private directory holding the launch request and evidence.</param>
    /// <param name="inspect">Independent read to perform while notification is blocked.</param>
    /// <param name="interrupt">Kill the blocked worker after verification, otherwise release it.</param>
    /// <param name="cancellationToken">Stops a nested reader with its supervising worker.</param>
    /// <returns>The verified report, or the independent observation after an intentional interruption.</returns>
    internal static async Task<JsonElement> RunAsync(string worker, string phase, string slot, string folder,
        Func<CancellationToken, Task<JsonElement>>? inspect = null, bool interrupt = false,
        CancellationToken cancellationToken = default)
    {
        var started = DateTime.UtcNow;
        var clock = Stopwatch.StartNew();
        var attempt = Path.GetFileName(folder);
        var launch = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { worker, phase, slot, Path.Combine(AppContext.BaseDirectory, "Fixtures"), folder },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        using var process = new Process { StartInfo = launch };
        var pid = 0;
        Task? streams = null;

        void Record(string status)
        {
            var name = $"{status}-{phase}-{pid}-{started.Ticks}.json";
            File.WriteAllText(Path.Combine(folder, name), JsonSerializer.Serialize(new
            {
                phase,
                slot,
                attempt,
                started,
                pid,
                status,
                elapsedMs = clock.ElapsedMilliseconds,
                utc = DateTime.UtcNow,
                exitCode = pid != 0 && process.HasExited ? process.ExitCode : (int?)null
            }));
        }

        try
        {
            process.Start();
            pid = process.Id;
            Record("launched");
            var output = process.StandardOutput.ReadToEndAsync();
            // Never echo, persist or parse third-party error text.
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            streams = Task.WhenAll(output, drain);
            JsonElement observation = default;
            if (inspect is not null || phase == "timeout")
            {
                var marker = Path.Combine(folder, phase == "timeout" ? "stalled" : "ready");
                while (!File.Exists(marker) && !process.HasExited)
                {
                    await Task.Delay(25, token);
                }
                if (phase == "timeout")
                {
                    deadline.CancelAfter(250);
                }
                else if (!process.HasExited)
                {
                    observation = await inspect!(token);
                    if (interrupt)
                    {
                        process.Kill();
                    }
                    else
                    {
                        await File.WriteAllTextAsync(Path.Combine(folder, "release"), "", token);
                    }
                }
            }

            await process.WaitForExitAsync(token);
            await streams.WaitAsync(token);
            var json = await output;
            if (interrupt && observation.ValueKind == JsonValueKind.Object && process.ExitCode != 0
                && string.IsNullOrWhiteSpace(json) && !File.Exists(Path.Combine(folder, "notification.json")))
            {
                Record("interrupted");
                return observation;
            }
            if (process.ExitCode != 0 || interrupt)
            {
                throw new InvalidOperationException();
            }

            var report = JsonSerializer.Deserialize<JsonElement>(json);
            if (report.GetProperty("pid").GetInt32() != pid || report.GetProperty("phase").GetString() != phase
                || report.GetProperty("slot").GetString() != slot)
            {
                throw new InvalidDataException();
            }
            return report;
        }
        catch (Exception error)
        {
            if (pid != 0 && !process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync();
            }
            if (streams is not null)
            {
                await streams.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            var status = error is OperationCanceledException ? "timeout"
                : error is JsonException or KeyNotFoundException ? "malformed" : "failure";
            Record(status);
            throw new InvalidOperationException($"{slot} {attempt} {phase} {status}, PID {pid}. Check the private phase trace.");
        }
    }
}

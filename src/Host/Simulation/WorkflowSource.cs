using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RequestProcessing.Core.Workflow.Simulation;

namespace RequestProcessing.Host.Simulation;

/// <summary>Local document and input format inferred from its extension.</summary>
/// <param name="Text">Strictly decoded UTF-8 text without the optional byte order mark.</param>
/// <param name="Format">The compiler's JSON or YAML format name.</param>
internal sealed record WorkflowSource(string Text, string Format)
{
    /// <summary>Loads one local workflow document without consulting any external service.</summary>
    /// <param name="path">Source file with a supported extension.</param>
    /// <param name="cancellationToken">Requests cancellation of file access.</param>
    /// <returns>The decoded document for compilation or publication.</returns>
    internal static async Task<WorkflowSource> ReadAsync(string path, CancellationToken cancellationToken)
    {
        var format = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".json" => "json",
            ".yml" or ".yaml" => "yaml",
            _ => throw new FormatException("Expected a .json, .yaml or .yml source document.")
        };

        try
        {
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
            var encoding = new UTF8Encoding(true, true);
            var offset = bytes.AsSpan().StartsWith(encoding.Preamble) ? encoding.Preamble.Length : 0;
            return new WorkflowSource(encoding.GetString(bytes, offset, bytes.Length - offset), format);
        }
        catch (DecoderFallbackException)
        {
            throw new FormatException("The document must contain UTF-8 text.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new FormatException("Could not read the specified local workflow document.");
        }
    }
}

/// <summary>Shared argument and JSON conventions for the two local commands.</summary>
internal static class SimulationConsole
{
    private static readonly JsonSerializerOptions Output = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<SimulationStatus>(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>Extracts an optional timeout and runs the command with the remaining arguments.</summary>
    /// <param name="arguments">Arguments following the selected command name.</param>
    /// <param name="execute">Command accepting a per-checkpoint deadline and the scenario.</param>
    /// <param name="cancellationToken">Signals cancellation by the caller.</param>
    /// <returns>The command exit code, two on invalid source or arguments, or 130 on cancellation.</returns>
    internal static async Task<int> RunAsync(
        string[] arguments,
        Func<TimeSpan?, string[], CancellationToken, Task<int>> execute,
        CancellationToken cancellationToken)
    {
        TimeSpan? limit = null;
        if (arguments is ["--timeout-ms", var timeout, .. var rest])
        {
            if (!int.TryParse(timeout, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds))
            {
                return Invalid("Expected a nonnegative integer after --timeout-ms.");
            }

            limit = TimeSpan.FromMilliseconds(milliseconds);
            arguments = rest;
        }

        try
        {
            return await execute(limit, arguments, cancellationToken);
        }
        catch (FormatException error)
        {
            return Invalid(error.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Write(new
            {
                status = "cancelled",
                message = "Simulation cancelled by caller."
            }, 130);
        }
    }

    /// <summary>Reports a command argument or document error.</summary>
    /// <param name="message">Diagnostic for the author.</param>
    /// <returns>Exit code two.</returns>
    internal static int Invalid(string message) => Write(new { status = "invalid", message }, 2);

    /// <summary>Writes one machine-readable result to standard output.</summary>
    /// <typeparam name="T">Report type.</typeparam>
    /// <param name="report">Observed result or error.</param>
    /// <param name="exitCode">Process status associated with the report.</param>
    /// <returns>The supplied exit code.</returns>
    internal static int Write<T>(T report, int exitCode)
    {
        Console.WriteLine(JsonSerializer.Serialize(report, Output));
        return exitCode;
    }
}

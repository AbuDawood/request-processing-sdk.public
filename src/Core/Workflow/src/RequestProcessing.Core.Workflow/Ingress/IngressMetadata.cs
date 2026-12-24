using System.Diagnostics;
using System.Text;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Ingress;

/// <summary>Accepts flat ordinal control fields, with optional repeated-source diagnostic headers preserved for validation.</summary>
internal sealed class IngressMetadata
{
    private const int Limit = 4096;
    private readonly Dictionary<string, string> fields = new(StringComparer.Ordinal);

    /// <summary>Checks the wire data before constructing any business locator.</summary>
    /// <param name="control">Strict UTF-8 JSON object containing only expected string fields.</param>
    /// <param name="headers">Unmerged diagnostic fields in arrival order.</param>
    /// <param name="required">Exact mandatory fields for the requested action.</param>
    internal IngressMetadata(ReadOnlyMemory<byte> control, IEnumerable<KeyValuePair<string, string>>? headers,
        params string[] required)
    {
        if (control.Length is 0 or > Limit)
        {
            throw Invalid();
        }
        using var document = JsonDocument.Parse(control.ToArray(), new JsonDocumentOptions { MaxDepth = 4 });
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw Invalid();
        }
        foreach (var field in document.RootElement.EnumerateObject())
        {
            if (field.Value.ValueKind != JsonValueKind.String)
            {
                throw Invalid();
            }
            Add(field.Name, field.Value.GetString()!, required);
        }
        var remaining = Limit - control.Length;
        foreach (var (key, value) in headers ?? [])
        {
            if (key is null || value is null || key.Length > remaining || value.Length > remaining ||
                (remaining -= Encoding.UTF8.GetByteCount(key) + Encoding.UTF8.GetByteCount(value)) < 0)
            {
                throw Invalid();
            }
            Add(key, value, []);
        }
        if (required.Any(name => !fields.ContainsKey(name)))
        {
            throw Invalid();
        }
    }

    /// <summary>Retrieves a required field after duplicate detection.</summary>
    /// <param name="name">Action-specific wire name.</param>
    /// <returns>The verbatim ordinal field value.</returns>
    internal string this[string name] => fields[name];

    /// <summary>Exposes only syntactically valid correlation for the host to approve.</summary>
    internal string? Correlation => fields.GetValueOrDefault("correlation");

    /// <summary>Checks the exact bounded ASCII syntax shared by opaque correlation and cause values.</summary>
    /// <param name="value">Untrusted identifier.</param>
    /// <returns>True for one to 64 characters starting with a letter or digit.</returns>
    internal static bool ValidId(string value) => value is { Length: >= 1 and <= 64 } && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static ReleaseFailure Invalid() => new("invalid-ingress");

    private void Add(string name, string value, string[] allowed)
    {
        var valid = name switch
        {
            "correlation" => ValidId(value),
            "traceparent" => value.Length == 55 && value.StartsWith("00-", StringComparison.Ordinal) &&
                value.All(c => c == '-' || char.IsAsciiHexDigitLower(c)) &&
                ActivityContext.TryParse(value, null, out var trace) && trace.TraceId != default && trace.SpanId != default,
            _ => allowed.Contains(name, StringComparer.Ordinal) && !string.IsNullOrWhiteSpace(value)
        };
        if (!valid || fields.Count >= 16 || !fields.TryAdd(name, value))
        {
            throw Invalid();
        }
    }
}

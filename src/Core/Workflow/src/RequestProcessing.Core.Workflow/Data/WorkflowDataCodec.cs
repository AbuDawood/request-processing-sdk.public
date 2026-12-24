using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RequestProcessing.Core.Workflow.Data;

/// <summary>Encodes portable values and verifies retained bytes against an explicit historical reader.</summary>
public static class WorkflowDataCodec
{
    private const string Codec = "workflow-data/1";
    private const int ByteLimit = 65536;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>Validates an envelope without initializing missing fields or selecting a newer reader.</summary>
    /// <typeparam name="T">The application type of the original schema binding.</typeparam>
    /// <param name="bytes">At most 65,536 bytes of strict UTF-8 JSON.</param>
    /// <param name="reader">The pinned reader, or null when no compatible reader is available.</param>
    /// <returns>A detached value with normalized bytes and its original outcome, if any.</returns>
    /// <exception cref="WorkflowDataException">The snapshot is absent, malformed or incompatible.</exception>
    public static WorkflowPayload<T> Decode<T>(ReadOnlySpan<byte> bytes, WorkflowDataContract<T>? reader)
    {
        if (reader is null)
        {
            throw new WorkflowDataException("missing-reader", "/schemaId");
        }

        if (bytes.IsEmpty)
        {
            throw new WorkflowDataException("missing-payload", "/");
        }

        if (bytes.Length > ByteLimit)
        {
            throw new WorkflowDataException("payload-too-large", "/");
        }

        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 2 });
            var envelope = Members(document.RootElement, "/", 7);
            var (value, outcome) = CheckEnvelope(envelope, reader);
            var values = ReadFields(value, reader);
            return new WorkflowPayload<T>(reader, reader.Validate(values, initialize: false), outcome);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or DecoderFallbackException)
        {
            // Parser messages can contain sensitive values. Only expose a trusted location.
            throw new WorkflowDataException("invalid-json", "/");
        }
    }

    private static (JsonElement Value, string? Outcome) CheckEnvelope(
        Dictionary<string, JsonElement> envelope, WorkflowDataContract reader)
    {
        var result = reader.Role == WorkflowDataRole.OperationResult;
        if (envelope.Keys.Any(name => name is not ("codec" or "role" or "schemaId" or "schemaVersion"
            or "schemaDigest" or "value" or "outcome")))
        {
            throw new WorkflowDataException("unknown-member", "/");
        }

        if (Text(envelope, "codec") != Codec)
        {
            throw new WorkflowDataException("unsupported-codec", "/codec");
        }

        if (Text(envelope, "role") != reader.Role.ToString()
            || Text(envelope, "schemaId") != reader.Id
            || !envelope.TryGetValue("schemaVersion", out var version)
            || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var revision)
            || revision != reader.Version || Text(envelope, "schemaDigest") != reader.Digest)
        {
            throw new WorkflowDataException("schema-mismatch", "/schemaId");
        }

        if (!result && envelope.ContainsKey("outcome"))
        {
            throw new WorkflowDataException("unexpected-outcome", "/outcome");
        }

        var outcome = result ? Text(envelope, "outcome") : null;
        if (!envelope.TryGetValue("value", out var value))
        {
            throw new WorkflowDataException("missing-value", "/value");
        }

        return (value, outcome);
    }

    private static Dictionary<string, object?> ReadFields(JsonElement value, WorkflowDataContract reader)
    {
        var fields = Members(value, "/value", 64);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, element) in fields.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!reader.Fields.ContainsKey(key))
            {
                throw new WorkflowDataException("undeclared-field", "/value");
            }

            values.Add(key, element.ValueKind switch
            {
                JsonValueKind.String => element.GetString(),
                JsonValueKind.Number when element.TryGetInt64(out var number) => number,
                JsonValueKind.True or JsonValueKind.False => element.GetBoolean(),
                JsonValueKind.Null => null,
                _ => throw new WorkflowDataException("invalid-scalar", "/value/" + key)
            });
        }

        return values;
    }

    private static Dictionary<string, JsonElement> Members(JsonElement element, string path, int limit)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new WorkflowDataException("expected-object", path);
        }

        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in element.EnumerateObject())
        {
            if (!fields.TryAdd(field.Name, field.Value))
            {
                throw new WorkflowDataException("duplicate-key", path);
            }

            if (fields.Count > limit)
            {
                throw new WorkflowDataException("too-many-fields", path);
            }
        }

        return fields;
    }

    private static string Text(Dictionary<string, JsonElement> envelope, string name)
    {
        if (!envelope.TryGetValue(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            throw new WorkflowDataException("expected-text", "/" + name);
        }

        return value.GetString()!;
    }

    /// <summary>Measures a scalar with strict Unicode validation and a bounded scan.</summary>
    /// <param name="text">String supplied by a reader or typed caller.</param>
    /// <param name="path">Declared field path for diagnostics.</param>
    /// <returns>The UTF-8 length within the portable string limit.</returns>
    internal static int StringLength(string text, string path)
    {
        try
        {
            if (text.Length > 4096)
            {
                throw new WorkflowDataException("string-too-large", path);
            }

            var size = Utf8.GetByteCount(text);
            return size <= 4096 ? size : throw new WorkflowDataException("string-too-large", path);
        }
        catch (EncoderFallbackException)
        {
            throw new WorkflowDataException("invalid-unicode", path);
        }
    }

    /// <summary>Builds a canonical envelope and enforces the complete byte budget.</summary>
    /// <param name="schema">The validated identity and role.</param>
    /// <param name="values">Normalized immutable scalar fields.</param>
    /// <param name="outcome">Operation result name, absent on other roles.</param>
    /// <returns>Canonical bytes including the descriptor reference.</returns>
    internal static byte[] Encode(WorkflowDataContract schema, IReadOnlyDictionary<string, object?> values,
        string? outcome)
    {
        var envelope = new Dictionary<string, object?>
        {
            ["codec"] = Codec,
            ["role"] = schema.Role.ToString(),
            ["schemaId"] = schema.Id,
            ["schemaVersion"] = schema.Version,
            ["schemaDigest"] = schema.Digest,
            ["value"] = values
        };
        if (outcome is not null)
        {
            envelope.Add("outcome", outcome);
        }

        var bytes = Canonical(envelope);
        return bytes.Length <= ByteLimit ? bytes : throw new WorkflowDataException("payload-too-large", "/");
    }

    /// <summary>Fingerprints every declared field, including absence versus an explicit null default.</summary>
    /// <param name="contract">Schema with frozen and validated declarations.</param>
    /// <returns>The descriptor hash independent of caller enumeration order and CLR names.</returns>
    internal static string SchemaDigest(WorkflowDataContract contract) => DescriptorDigest(DescribeSchema(contract));

    /// <summary>Describes a complete portable schema independently of the local reader and writer.</summary>
    /// <param name="contract">Validated field declarations, bounds and defaults.</param>
    /// <returns>A detached descriptor shared by schema identity and durable publication.</returns>
    internal static IReadOnlyDictionary<string, object?> DescribeSchema(WorkflowDataContract contract)
    {
        var fields = new Dictionary<string, object?>();
        foreach (var (name, field) in contract.Fields)
        {
            var rules = new Dictionary<string, object?>
            {
                ["type"] = field.Type.ToString(),
                ["required"] = field.Required,
                ["nullable"] = field.Nullable,
                ["minimum"] = field.Minimum,
                ["maximum"] = field.Maximum
            };
            if (field.Default is not null)
            {
                rules.Add("default", field.Default.Value);
            }

            fields.Add(name, rules);
        }

        return new Dictionary<string, object?>
        {
            ["id"] = contract.Id,
            ["version"] = contract.Version,
            ["role"] = contract.Role.ToString(),
            ["fields"] = fields
        };
    }

    /// <summary>Computes a stable content identity for a validated descriptor.</summary>
    /// <param name="descriptor">Trusted name keys with portable scalar or object values.</param>
    /// <returns>Lowercase hexadecimal SHA-256 over the canonical bytes.</returns>
    internal static string DescriptorDigest(IReadOnlyDictionary<string, object?> descriptor) =>
        Hash(Canonical(descriptor));

    /// <summary>Hashes exact canonical bytes independently of the release digest.</summary>
    /// <param name="bytes">Complete canonical document.</param>
    /// <returns>The lowercase hexadecimal SHA-256.</returns>
    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>Writes validated descriptor maps with ordinal keys and invariant scalar representations.</summary>
    /// <param name="fields">Trusted ASCII name keys and validated scalar values or nested maps.</param>
    /// <returns>Canonical UTF-8 bytes without a byte order mark.</returns>
    internal static byte[] Canonical(IReadOnlyDictionary<string, object?> fields)
    {
        var text = new StringBuilder();
        AppendObject(text, fields);
        return Utf8.GetBytes(text.ToString());
    }

    private static void AppendObject(StringBuilder text, IReadOnlyDictionary<string, object?> fields)
    {
        text.Append('{');
        var first = true;
        foreach (var (key, value) in fields.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!first)
            {
                text.Append(',');
            }
            first = false;
            // All keys have been checked against the ASCII name grammar.
            text.Append('"').Append(key).Append("\":");
            switch (value)
            {
                case IReadOnlyDictionary<string, object?> nested:
                    AppendObject(text, nested);
                    break;
                case string scalar:
                    AppendText(text, scalar);
                    break;
                case bool flag:
                    text.Append(flag ? "true" : "false");
                    break;
                case null:
                    text.Append("null");
                    break;
                case int or long:
                    text.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                    break;
                default:
                    throw new InvalidOperationException("Unvalidated canonical value.");
            }
        }

        text.Append('}');
    }

    private static void AppendText(StringBuilder text, string value)
    {
        text.Append('"');
        foreach (var character in value)
        {
            if (character < ' ')
            {
                text.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
            }
            else
            {
                if (character is '"' or '\\')
                {
                    text.Append('\\');
                }

                text.Append(character);
            }
        }

        text.Append('"');
    }
}

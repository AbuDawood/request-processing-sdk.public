using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;

namespace RequestProcessing.Core.Workflow.Definitions;

/// <summary>Computes a format-independent identity for the supported workflow/1 profile.</summary>
internal static class ReleaseDigest
{
    /// <summary>Hashes the selected release, machine, language and empty dependency map.</summary>
    /// <param name="document">Validated service-free document containing exactly one release.</param>
    /// <returns>Lowercase SHA-256 digests of the full canonical release and its machine alone.</returns>
    internal static (string Release, string Machine) Compute(JsonElement document)
    {
        var machine = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(machine))
        {
            WriteCanonical(writer, document.GetProperty("machine"));
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("dependencies");
            writer.WriteEndObject();
            writer.WritePropertyName("language");
            WriteCanonical(writer, document.GetProperty("language"));
            writer.WritePropertyName("machine");
            writer.WriteRawValue(machine.WrittenSpan);
            writer.WritePropertyName("release");
            WriteCanonical(writer, document.GetProperty("releases")[0]);
            writer.WriteEndObject();
        }

        return (Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan)),
            Convert.ToHexStringLower(SHA256.HashData(machine.WrittenSpan)));
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        // The validated profile contains only ASCII names, exact references, positive integers
        // and booleans. Ordinal order is scalar order for that alphabet.
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var field in value.EnumerateObject().OrderBy(field => field.Name, StringComparer.Ordinal))
            {
                writer.WritePropertyName(field.Name);
                WriteCanonical(writer, field.Value);
            }

            writer.WriteEndObject();
        }
        else
        {
            value.WriteTo(writer);
        }
    }
}

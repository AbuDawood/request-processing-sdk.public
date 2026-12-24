using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace RequestProcessing.Core.Workflow.Definitions;

/// <summary>Reads one source as typed values and preserves original field positions for later validation.</summary>
internal sealed class WorkflowDocumentReader
{
    private const long MaxSafeInteger = 9_007_199_254_740_991;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly Dictionary<string, (int Line, int Column)> positions = new(StringComparer.Ordinal);
    private string currentPath = "";
    private (int Line, int Column) position = (1, 1);

    /// <summary>Reads strict JSON or restricted YAML without allowing mappings to replace duplicate keys.</summary>
    /// <param name="source">Original decoded UTF-8 text.</param>
    /// <param name="format">Requested syntax, json or yaml.</param>
    /// <returns>The single typed document prepared for schema evaluation.</returns>
    /// <exception cref="WorkflowSourceException">The source cannot be represented unambiguously.</exception>
    internal JsonElement Read(string source, string format)
    {
        try
        {
            StrictUtf8.GetByteCount(source);
            var root = format switch
            {
                "json" => ReadJson(StrictUtf8.GetBytes(source)),
                "yaml" => ReadYaml(source),
                _ => throw Invalid("Unsupported source format.", "Choose json or yaml.")
            };
            return JsonSerializer.SerializeToElement(root);
        }
        catch (EncoderFallbackException error)
        {
            if (positions.Count == 0)
            {
                Advance(source.AsSpan(0, error.Index));
            }

            throw Invalid("Invalid Unicode text.", "Replace the unpaired surrogate with a valid Unicode character.");
        }
        catch (JsonException error)
        {
            LocateJsonError(source, error);
            throw Invalid("Invalid JSON document.", "Check the JSON syntax and provide exactly one complete value.");
        }
        catch (ArgumentOutOfRangeException error) when (format == "yaml" && error.ParamName == "utf32")
        {
            // YamlDotNet delegates some eight-digit escapes directly to Char.ConvertFromUtf32.
            throw Invalid("Invalid Unicode escape.", "Replace the escape with a valid Unicode scalar.");
        }
        catch (YamlException error)
        {
            Locate(error.Start);
            throw Invalid("Invalid YAML document.", "Check indentation, quoting and the structure of this mapping.");
        }
    }

    /// <summary>Locates a schema or graph error at a field or its closest containing node.</summary>
    /// <param name="code">Stable diagnostic category.</param>
    /// <param name="path">JSON Pointer to the erroneous or absent field.</param>
    /// <param name="message">Description of the failure.</param>
    /// <param name="suggestion">Action to correct the field.</param>
    /// <returns>A source exception containing a location suitable for the author.</returns>
    internal WorkflowSourceException Error(string code, string path, string message, string suggestion)
    {
        var ancestor = path;
        while (!positions.ContainsKey(ancestor) && ancestor.Length != 0)
        {
            ancestor = ancestor[..ancestor.LastIndexOf('/')];
        }

        return new WorkflowSourceException(new WorkflowDiagnostic(code, path, positions.GetValueOrDefault(ancestor, (1, 1)), message, suggestion));
    }

    private WorkflowSourceException Invalid(string message, string suggestion) =>
        new(new WorkflowDiagnostic("invalid-source", currentPath, position, message, suggestion));

    private void LocateJsonError(string source, JsonException error)
    {
        var line = (int)(error.LineNumber ?? 0);
        var bytes = error.BytePositionInLine ?? 0;
        var start = 0;
        for (var i = 0; i < line; i++)
        {
            start = source.IndexOf('\n', start) + 1;
        }

        var column = 1;
        foreach (var rune in source.AsSpan(start).EnumerateRunes())
        {
            if (bytes < rune.Utf8SequenceLength || rune.Value == '\n')
            {
                break;
            }

            bytes -= rune.Utf8SequenceLength;
            column++;
        }

        position = (line + 1, column);
    }

    /// <summary>Appends a decoded object key to a JSON Pointer, escaping reserved characters.</summary>
    /// <param name="parent">Pointer to the containing object.</param>
    /// <param name="key">Original property name.</param>
    /// <returns>Pointer to the named property.</returns>
    internal static string PropertyPath(string parent, string key) =>
        parent + "/" + key.Replace("~", "~0").Replace("/", "~1");

    private void Key(string parent, string key)
    {
        currentPath = PropertyPath(parent, key);
        if (!positions.TryAdd(currentPath, position))
        {
            throw new WorkflowSourceException(new WorkflowDiagnostic("duplicate-key", currentPath, position,
                "A decoded key occurs more than once in this mapping.", "Remove or rename the second occurrence."));
        }
    }

    private JsonNode? ReadJson(byte[] utf8)
    {
        var reader = new Utf8JsonReader(utf8);
        if (!reader.Read())
        {
            throw Invalid("Empty JSON document.", "Supply a workflow object.");
        }

        var offset = 0;
        var root = JsonValueAt(ref reader, utf8, ref offset, "");
        if (reader.Read())
        {
            throw Invalid("Several JSON values were supplied.", "Supply only one workflow object.");
        }

        return root;
    }

    private JsonNode? JsonValueAt(ref Utf8JsonReader reader, byte[] utf8, ref int offset, string path)
    {
        currentPath = path;
        LocateToken(utf8, ref offset, reader.TokenStartIndex);
        positions.TryAdd(path, position);
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                var map = new JsonObject();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    currentPath = path;
                    LocateToken(utf8, ref offset, reader.TokenStartIndex);
                    var name = JsonText(ref reader);
                    Key(path, name);
                    reader.Read();
                    map.Add(name, JsonValueAt(ref reader, utf8, ref offset, currentPath));
                }

                return map;
            case JsonTokenType.StartArray:
                var list = new JsonArray();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    list.Add(JsonValueAt(ref reader, utf8, ref offset, $"{path}/{list.Count}"));
                }

                return list;
            case JsonTokenType.String:
                return JsonText(ref reader);
            case JsonTokenType.Number:
                return Integer(StrictUtf8.GetString(reader.ValueSpan));
            case JsonTokenType.True:
            case JsonTokenType.False:
                return reader.GetBoolean();
            case JsonTokenType.Null:
                return null;
            default:
                throw Invalid("Expected a JSON value.", "Supply a complete workflow object.");
        }
    }

    private string JsonText(ref Utf8JsonReader reader)
    {
        try
        {
            return reader.GetString()!;
        }
        catch (InvalidOperationException)
        {
            throw Invalid("Invalid Unicode escape.", "Use a Unicode scalar or a valid surrogate pair.");
        }
    }

    private void LocateToken(byte[] utf8, ref int offset, long start)
    {
        Advance(StrictUtf8.GetString(utf8.AsSpan(offset, (int)start - offset)));
        offset = (int)start;
    }

    private void Advance(ReadOnlySpan<char> text)
    {
        foreach (var character in text.EnumerateRunes())
        {
            position = character.Value == '\n' ? (position.Line + 1, 1) : (position.Line, position.Column + 1);
        }
    }

    private JsonNode? ReadYaml(string text)
    {
        using var input = new StringReader(text);
        var parser = new Parser(input);
        parser.Consume<StreamStart>();
        var document = parser.Consume<DocumentStart>();
        if (document.Version != null || document.Tags?.Any(tag => tag.Handle is not ("!" or "!!")) == true)
        {
            throw Invalid("YAML directives are not supported.", "Remove the version and tag directives.");
        }

        var root = YamlValueAt(parser, "", 0);
        parser.Consume<DocumentEnd>();
        currentPath = "";
        if (parser.Current is not StreamEnd)
        {
            Locate(parser.Current!.Start);
            throw Invalid("Several YAML documents were supplied.", "Keep one workflow in each source.");
        }

        return root;
    }

    private JsonNode? YamlValueAt(IParser parser, string path, int depth)
    {
        currentPath = path;
        CheckNode(parser.Current!);
        if (depth >= 64)
        {
            throw Invalid("Excessive YAML nesting.", "Reduce nesting to the workflow structure.");
        }

        positions.TryAdd(path, position);
        if (parser.TryConsume<MappingStart>(out _))
        {
            var map = new JsonObject();
            while (!parser.TryConsume<MappingEnd>(out _))
            {
                currentPath = path;
                CheckNode(parser.Current!);
                if (parser.Current is not Scalar key || YamlScalar(key)?.GetValueKind() != JsonValueKind.String)
                {
                    throw Invalid("A YAML key must be a string.", "Quote the key and use a simple string name.");
                }

                Key(path, key.Value);
                if (key.Value == "<<")
                {
                    throw Invalid("YAML merge keys are forbidden.", "Write the mapping members explicitly.");
                }

                parser.MoveNext();
                map.Add(key.Value, YamlValueAt(parser, currentPath, depth + 1));
            }

            return map;
        }

        if (parser.TryConsume<SequenceStart>(out _))
        {
            var list = new JsonArray();
            while (!parser.TryConsume<SequenceEnd>(out _))
            {
                list.Add(YamlValueAt(parser, $"{path}/{list.Count}", depth + 1));
            }

            return list;
        }

        return YamlScalar(parser.Consume<Scalar>());
    }

    private void CheckNode(ParsingEvent node)
    {
        Locate(node.Start);
        if (node is AnchorAlias || node is NodeEvent item && (!item.Anchor.IsEmpty || !item.Tag.IsEmpty))
        {
            throw Invalid("YAML anchors, aliases and tags are forbidden.", "Write the value directly without YAML references or tags.");
        }
    }

    private void Locate(Mark mark)
    {
        position = (Math.Max(1, (int)mark.Line), Math.Max(1, (int)mark.Column));
    }

    private JsonNode? YamlScalar(Scalar scalar)
    {
        var text = scalar.Value;
        StrictUtf8.GetByteCount(text);
        if (scalar.Style != ScalarStyle.Plain)
        {
            return text;
        }

        switch (text)
        {
            case "true":
                return true;
            case "false":
                return false;
            case "null":
                return null;
        }

        if (Regex.IsMatch(text, @"^-?[0-9]+\z"))
        {
            return Integer(text);
        }

        if (text.Length == 0 || Regex.IsMatch(text,
            @"^(?:y|n|yes|no|on|off|true|false|null|~|[+-]?\.(?:inf|nan))\z|^[+-]?(?:[0-9]|\.[0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            throw Invalid("Ambiguous YAML scalar.", "Quote text or use lowercase true, false, null or a plain decimal integer.");
        }

        return text;
    }

    private long Integer(string text)
    {
        if (!Regex.IsMatch(text, @"^-?(?:0|[1-9][0-9]*)\z")
            || !long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
            || number is < -MaxSafeInteger or > MaxSafeInteger)
        {
            throw Invalid("Expected a safe base-ten integer.", "Use digits without leading zeros, fractions or exponents and stay within the safe integer range.");
        }

        return number;
    }
}

using System.Text.Json;
using RequestProcessing.Core.Workflow.Definitions;
using static RequestProcessing.Core.Workflow.Capabilities.EntryRegistration;

namespace RequestProcessing.Core.Workflow.Capabilities;

/// <summary>Validates trusted JSON as a selection of approved aliases, never as a source of executable types.</summary>
internal sealed class EntryConfiguration
{
    private readonly JsonElement _root;

    private EntryConfiguration(JsonElement root) => _root = root;

    /// <summary>Identifies the one binding revision to check before resolving any other alias.</summary>
    internal string Binding => Text(_root, "binding") ?? throw new BindingFailure("missing-binding", "/binding");

    /// <summary>Parses a bounded, duplicate-free JSON object without exposing source text in diagnostics.</summary>
    /// <param name="source">Host-supplied binding document.</param>
    /// <returns>Decoded, unverified declaration.</returns>
    internal static EntryConfiguration Read(string source)
    {
        if (source is { Length: > 0 and <= 16384 })
        {
            try
            {
                var root = new WorkflowDocumentReader().Read(source, "json");
                if (root.ValueKind == JsonValueKind.Object)
                {
                    return new(root);
                }
            }
            catch (WorkflowSourceException)
            {
                // Source locations can contain arbitrary configuration keys.
            }
        }
        throw new BindingFailure("invalid-configuration", "/binding");
    }

    /// <summary>Requires every declared role and both transaction choices to match the installed path.</summary>
    /// <param name="installed">Independently approved descriptor selected by the binding alias.</param>
    internal void Verify(EntryBindingDescriptor installed)
    {
        var path = $"/slots/{installed.Slot}/";
        var delivery = installed.Delivery;
        var evidence = installed.Evidence;
        var fields = new Dictionary<string, string>
        {
            ["binding"] = Alias(installed.Reference),
            ["contract"] = Alias(installed.Contract.Reference),
            ["handler"] = Alias(delivery.Handler),
            ["connector"] = Alias(delivery.Connector),
            ["correlation"] = Alias(delivery.Correlation),
            ["authority"] = Alias(evidence.Authority),
            ["producer"] = Alias(evidence.Producer),
            ["key"] = "operationId",
            ["receiptQuery"] = Alias(evidence.ReceiptQuery!),
            ["policy"] = Alias(installed.Policy)
        };
        if (evidence.ResultEvent != null)
        {
            fields.Add("result", Alias(evidence.ResultEvent));
        }
        foreach (var (name, expected) in fields)
        {
            if (Text(_root, name) != expected)
            {
                throw new BindingFailure("binding-mismatch", path + name);
            }
        }
        Transaction("transaction", delivery.Transactions[0]);
        Transaction("lookupTransaction", new("noEnlistment"));
        if (_root.EnumerateObject().Count() != fields.Count + 2)
        {
            throw new BindingFailure("invalid-configuration", "/binding");
        }

        void Transaction(string name, EntryTransaction expected)
        {
            if (!_root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Object ||
                Text(value, "mode") != expected.Mode ||
                value.EnumerateObject().Count() != (expected.Unit == null ? 1 : 2) ||
                expected.Unit != null && Text(value, "unit") != Alias(expected.Unit))
            {
                throw new BindingFailure("invalid-transaction", path + name);
            }
        }
    }

    private static string? Text(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

using System.Security.Cryptography;
using System.Text.Json;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Recovery;

/// <summary>Test receiver for one bounded stream. Keeps receipt identity separate from arrival order.</summary>
/// <param name="folder">Private directory shared only by this test's receiver restarts.</param>
internal sealed class MilestoneReplay(string folder)
{
    private readonly SortedDictionary<int, JsonElement> _facts = new();
    private readonly Dictionary<string, int> _positions = new(StringComparer.Ordinal);

    /// <summary>Gets the last contiguous verified position, starting at zero for a new stream.</summary>
    internal int Cursor
    {
        get; private set;
    }

    /// <summary>Gets the number of logical receipts, including any buffered after a gap.</summary>
    internal int Count => _facts.Count;

    /// <summary>Opens the retained receipt set after a simulated lost acknowledgement.</summary>
    /// <param name="path">Private directory containing the original receipts.</param>
    /// <returns>A receiver with the same deduplication and cursor state.</returns>
    internal static MilestoneReplay Reopen(string path)
    {
        var receiver = new MilestoneReplay(path);
        foreach (var file in Directory.EnumerateFiles(path, "receipt-*.json"))
        {
            receiver.Index(JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(file)));
        }
        return receiver;
    }

    /// <summary>Checks the verified upper bound without advancing the audit cursor from a snapshot.</summary>
    /// <param name="highWater">Last position established by the independent provider reader.</param>
    /// <returns>Missing source positions in causal order.</returns>
    internal int[] Missing(int highWater) => Enumerable.Range(1, highWater).Where(i => !_facts.ContainsKey(i)).ToArray();

    /// <summary>Records every delivery and retains the first immutable fact under each key and position.</summary>
    /// <param name="fact">A redacted observed fact or detached conflicting test copy.</param>
    /// <returns>Accepted, duplicate or conflict for this attempt.</returns>
    internal string Deliver(JsonElement fact)
    {
        int position = fact.GetProperty("Position").GetInt32();
        var identity = fact.GetProperty("Identity").GetString()!;
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fact)));
        var attempts = Path.Combine(folder, "deliveries.jsonl");
        var arrival = File.Exists(attempts) ? File.ReadLines(attempts).Count() + 1 : 1;
        var classification = _facts.TryGetValue(position, out var prior)
            ? JsonElement.DeepEquals(prior, fact) ? "duplicate" : "conflict"
            : _positions.ContainsKey(identity) ? "conflict" : "accepted";
        File.AppendAllText(attempts, JsonSerializer.Serialize(new
        {
            arrival,
            identity,
            position,
            digest,
            classification,
            fact
        }) + "\n");
        if (classification == "accepted")
        {
            using var receipt = new FileStream(Path.Combine(folder, $"receipt-{position}.json"), FileMode.CreateNew);
            JsonSerializer.Serialize(receipt, fact);
            receipt.Flush(true);
            Index(fact);
        }
        return classification;
    }

    private void Index(JsonElement fact)
    {
        int position = fact.GetProperty("Position").GetInt32();
        _facts.Add(position, fact);
        _positions.Add(fact.GetProperty("Identity").GetString()!, position);
        while (_facts.ContainsKey(Cursor + 1))
        {
            Cursor++;
        }
    }
}

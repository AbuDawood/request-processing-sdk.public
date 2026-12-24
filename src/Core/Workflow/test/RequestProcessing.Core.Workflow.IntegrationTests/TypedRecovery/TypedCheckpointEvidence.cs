using System.Text.Json;
using Xunit;

namespace RequestProcessing.Core.Workflow.IntegrationTests.TypedRecovery;

/// <summary>Checks the redacted facts of a cold provider read independently of transaction timing.</summary>
/// <param name="Id">Original native instance.</param>
/// <param name="Visit">Assignment pointer allocated at creation.</param>
/// <param name="Completed">Whether that pointer completed successfully.</param>
/// <param name="Successor">Unique destination pointer, absent before commit.</param>
/// <param name="Predecessor">Link retained by the successor.</param>
/// <param name="Terminal">Whether native completion was verified.</param>
/// <param name="Accepted">Count of retained assignment receipts.</param>
/// <param name="Operation">Accepted operation key, if committed.</param>
/// <param name="Result">Canonical result digest, if committed.</param>
/// <param name="Input">Immutable input digest.</param>
/// <param name="Working">Canonical working data digest.</param>
/// <param name="Digest">Digest of the full native carrier.</param>
internal sealed record TypedCheckpointEvidence(string Id, string Visit, bool Completed, string? Successor,
    string? Predecessor, bool Terminal, int Accepted, string? Operation, string? Result, string Input,
    string Working, string Digest)
{
    /// <summary>Reads an observation only after validating the original start count.</summary>
    /// <param name="report">Independent worker response.</param>
    /// <param name="expectedCount">Baseline plus the single permitted creation.</param>
    /// <returns>The recorded pointer and payload evidence.</returns>
    internal static TypedCheckpointEvidence Read(JsonElement report, long expectedCount)
    {
        Assert.Equal(expectedCount, report.GetProperty("instances").GetInt64());
        var state = report.GetProperty("state").Deserialize<TypedCheckpointEvidence>(JsonSerializerOptions.Web)!;
        Assert.True(state.IsConsistent());
        return state;
    }

    /// <summary>Rejects incomplete, contradictory or duplicated applications.</summary>
    /// <returns>True only for an intact original or a single successful linked pair.</returns>
    internal bool IsConsistent() =>
        !string.IsNullOrEmpty(Id) && !string.IsNullOrEmpty(Visit) && !string.IsNullOrEmpty(Digest)
        && !string.IsNullOrEmpty(Input) && !string.IsNullOrEmpty(Working)
        && (Completed
            ? Accepted == 1 && Predecessor == Visit && !string.IsNullOrEmpty(Successor) && Successor != Visit
                && !string.IsNullOrEmpty(Operation) && !string.IsNullOrEmpty(Result)
            : Accepted == 0 && !Terminal && Successor is null && Predecessor is null && Operation is null && Result is null);

    /// <summary>Confirms the same visit changed exactly as the committed transaction predicted.</summary>
    /// <param name="prior">Original cold read before assignment.</param>
    /// <param name="barrier">Observation from the post-commit hold.</param>
    internal void CheckTransition(TypedCheckpointEvidence prior, JsonElement barrier)
    {
        Assert.True(Completed && !Terminal && !prior.Completed && !prior.Terminal);
        Assert.Equal(prior.Id, Id);
        Assert.Equal(prior.Visit, Visit);
        Assert.Equal(prior.Input, Input);
        Assert.NotEqual(prior.Working, Working);
        Assert.NotEqual(prior.Digest, Digest);
        Assert.Equal(barrier.GetProperty("successor").GetString(), Successor);
        Assert.Equal(barrier.GetProperty("digest").GetString(), Digest);
    }

    /// <summary>Checks the sequence of executed native writes before interrupting the actual writer.</summary>
    /// <param name="barrier">Safe evidence flushed synchronously at the selected boundary.</param>
    /// <param name="phase">Expected side of the commit.</param>
    internal void CheckBarrier(JsonElement barrier, string phase)
    {
        Assert.Equal(phase, barrier.GetProperty("phase").GetString());
        Assert.Equal(Id, barrier.GetProperty("Instance").GetString());
        Assert.Equal(Visit, barrier.GetProperty("Visit").GetString());
        Assert.Equal(1, barrier.GetProperty("applications").GetInt32());
        foreach (var key in new[] { "transaction", "connection", "context" })
        {
            Assert.NotEqual(Guid.Empty, barrier.GetProperty(key).GetGuid());
        }
        var events = barrier.GetProperty("events").EnumerateArray().Select(e => e.GetString()!).ToArray();
        var boundary = Array.IndexOf(events, "committing");
        Assert.True(boundary > 0);
        var commands = events.Take(boundary).Select(e => e.Split(':')).ToArray();
        Assert.All(commands, c => Assert.Equal("executed", c[0]));
        for (var i = 2; i <= 4; i++)
        {
            Assert.Contains(commands, c => bool.Parse(c[i]));
        }
        Assert.Equal(phase == "before" ? new[] { "committing" } : ["committing", "committed"], events[boundary..]);
    }
}

using System.Text.Json;
using RequestProcessing.Core.Messaging;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Messaging;

/// <summary>Encodes one exact application envelope without treating message data as authenticated routing.</summary>
internal static class CommandProtocol
{
    /// <summary>Refuses contradictory evidence without exposing business fields.</summary>
    /// <returns>A fixed, redacted conflict.</returns>
    internal static ReleaseFailure Conflict() => new("command-conflict");

    /// <summary>Binds both directions to the original deployment without disclosing the private reply reference.</summary>
    /// <param name="binding">Checked descriptor pin including the handler, schemas and policy.</param>
    /// <param name="intent">Protected association including the original target, scope, owner and correlation.</param>
    /// <param name="state">Request site.</param>
    /// <param name="attempt">Original authorization.</param>
    /// <param name="start">Immediate cause of the command.</param>
    /// <param name="dispatch">Installed command sender unit.</param>
    /// <param name="replies">Installed result sender unit.</param>
    /// <returns>Stable fingerprint that must match the receiver's independent installation.</returns>
    internal static string Association(CapabilityRef binding, LocalEntryIntent intent, string state,
        Guid attempt, Guid start, CapabilityRef dispatch, CapabilityRef replies) =>
        WorkflowDataCodec.Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "workflow-command/1",
            binding,
            intent.Wait,
            state,
            attempt,
            start,
            dispatch,
            replies
        }));

    /// <summary>Builds an immutable command or result with canonical business bytes and explicit causal identity.</summary>
    /// <param name="contract">Connector or event revision selected by the installation.</param>
    /// <param name="id">Logical identity independent of transport redelivery.</param>
    /// <param name="cause">Immediate upstream occurrence.</param>
    /// <param name="association">Protected operation fingerprint.</param>
    /// <param name="intent">Original operation and key.</param>
    /// <param name="payload">Canonical typed argument or result.</param>
    /// <returns>The only accepted representation of this message.</returns>
    internal static DurableMessage Encode(CapabilityRef contract, Guid id, Guid cause, string association,
        LocalEntryIntent intent, byte[] payload)
    {
        var alias = EntryRegistration.Alias(contract);
        var correlation = intent.Wait.Correlation;
        var upstream = cause.ToString("N");
        var bytes = WorkflowDataCodec.Canonical(new Dictionary<string, object?>
        {
            ["contract"] = alias,
            ["id"] = id.ToString("N"),
            ["cause"] = upstream,
            ["correlation"] = correlation,
            ["association"] = association,
            ["operation"] = intent.Operation,
            ["key"] = intent.Key,
            ["inputDigest"] = intent.InputDigest,
            ["payload"] = Convert.ToBase64String(payload)
        });
        return new DurableMessage(alias, id, correlation, upstream, bytes);
    }

    /// <summary>Compares both the metadata and exact body against independently reconstructed evidence.</summary>
    /// <param name="actual">Untrusted delivery.</param>
    /// <param name="expected">Expected original envelope.</param>
    internal static void Match(DurableMessage actual, DurableMessage expected)
    {
        if (actual == null || actual.Contract != expected.Contract || actual.Id != expected.Id ||
            actual.Cause != expected.Cause || actual.Correlation != expected.Correlation ||
            !actual.Body.Span.SequenceEqual(expected.Body.Span))
        {
            throw Conflict();
        }
    }

    /// <summary>Verifies the transaction role immediately before staging.</summary>
    /// <param name="outbox">Caller-owned transaction outbox.</param>
    /// <param name="unit">Pinned sender for this direction.</param>
    /// <param name="message">Original application envelope.</param>
    /// <param name="token">Cancels staging.</param>
    /// <returns>Completion of staging only.</returns>
    internal static Task StageAsync(IEnlistedOutbox outbox, CapabilityRef unit, DurableMessage message, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (outbox?.Unit != unit.Id)
        {
            throw new ReleaseFailure("invalid-transaction");
        }
        return outbox.StageAsync(message, token);
    }
}

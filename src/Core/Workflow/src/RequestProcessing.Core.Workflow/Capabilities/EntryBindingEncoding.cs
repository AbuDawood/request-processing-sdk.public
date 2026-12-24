using RequestProcessing.Core.Workflow.Data;

namespace RequestProcessing.Core.Workflow.Capabilities;

/// <summary>Encodes the durable entry profile without ambient host state or local CLR type names.</summary>
internal static class EntryBindingEncoding
{
    /// <summary>Captures a checked declaration with its complete schema definitions and versioned policy.</summary>
    /// <param name="slot">Reviewed request site.</param>
    /// <param name="id">Approved binding family.</param>
    /// <param name="version">Immutable binding revision.</param>
    /// <param name="contract">Typed schemas for this entry.</param>
    /// <param name="delivery">Single resolved dispatch path.</param>
    /// <param name="evidence">Approved completion and recovery identities.</param>
    /// <param name="policy">Effective limits for the full operation lifetime.</param>
    /// <param name="policyRef">Computed identity of the policy bytes included in the binding.</param>
    /// <returns>Deterministic UTF-8 bytes suitable for publication and independent digest verification.</returns>
    internal static byte[] Encode(string slot, string id, int version, ServiceContract contract, EntryDelivery delivery,
        EntryEvidence evidence, EntryPolicy policy, out CapabilityRef policyRef)
    {
        var limits = new Dictionary<string, object?>
        {
            ["format"] = "workflow-entry-policy/1",
            ["id"] = policy.Id,
            ["version"] = policy.Version,
            ["sendLimit"] = policy.SendLimit,
            ["invocationSeconds"] = policy.InvocationSeconds,
            ["replySeconds"] = policy.ReplySeconds,
            ["probeLimit"] = policy.ProbeLimit,
            ["expirySeconds"] = policy.ExpirySeconds,
            ["retentionSeconds"] = policy.RetentionSeconds,
            ["replayUnknown"] = policy.ReplayUnknown
        };
        if (policy.Retry is { } retry)
        {
            var recovery = new Dictionary<string, object?>
            {
                ["readOnly"] = retry.ReadOnly,
                ["delaySeconds"] = retry.DelaySeconds,
                ["maxDelaySeconds"] = retry.MaxDelaySeconds,
                ["jitterSeconds"] = retry.JitterSeconds,
                ["maxAttempts"] = retry.MaxAttempts
            };
            // Preserve the exact historical policy bytes unless the host explicitly reserves the last slot.
            if (retry.ReserveRecoveryRead)
            {
                recovery["reserveRecoveryRead"] = true;
            }
            limits["retry"] = recovery;
        }
        policyRef = new CapabilityRef(policy.Id, policy.Version, WorkflowDataCodec.DescriptorDigest(limits));
        return WorkflowDataCodec.Canonical(new Dictionary<string, object?>
        {
            ["format"] = "workflow-entry-binding/1",
            ["slot"] = slot,
            ["id"] = id,
            ["version"] = version,
            ["contract"] = new Dictionary<string, object?>
            {
                ["reference"] = Pin(contract.Reference),
                ["mode"] = contract.Mode,
                ["origin"] = "background",
                ["effect"] = policy.Retry?.ReadOnly == true ? "readOnly" : "mutation",
                ["completion"] = "terminal",
                ["input"] = WorkflowDataCodec.DescribeSchema(contract.Input),
                ["outcomes"] = contract.Outcomes.ToDictionary(pair => pair.Key,
                    pair => (object?)WorkflowDataCodec.DescribeSchema(pair.Value), StringComparer.Ordinal)
            },
            ["delivery"] = DescribeDelivery(delivery),
            ["evidence"] = new Dictionary<string, object?>
            {
                ["authority"] = Pin(evidence.Authority),
                ["producer"] = Pin(evidence.Producer),
                ["decoder"] = Pin(evidence.Decoder.Reference),
                ["receiptQuery"] = Pin(evidence.ReceiptQuery),
                ["resultEvent"] = Pin(evidence.ResultEvent)
            },
            ["policy"] = limits,
            ["policyDigest"] = policyRef.Digest
        });
    }

    private static Dictionary<string, object?> DescribeDelivery(EntryDelivery delivery)
    {
        var transaction = delivery.Transactions[0];
        return new Dictionary<string, object?>
        {
            ["handler"] = Pin(delivery.Handler),
            ["connector"] = Pin(delivery.Connector),
            ["kind"] = delivery.Kind,
            ["key"] = "operationId",
            ["keyNamespace"] = delivery.KeyNamespace,
            ["rejectConflicts"] = delivery.RejectConflicts,
            ["deduplicate"] = delivery.Deduplicate,
            ["connectorAttempts"] = delivery.ConnectorAttempts,
            ["correlation"] = Pin(delivery.Correlation),
            ["transaction"] = new Dictionary<string, object?>
            {
                ["mode"] = transaction.Mode,
                ["unit"] = Pin(transaction.Unit)
            }
        };
    }

    private static Dictionary<string, object?>? Pin(CapabilityRef? value) => value == null ? null : new()
    {
        ["id"] = value.Id,
        ["version"] = value.Version,
        ["digest"] = value.Digest
    };
}

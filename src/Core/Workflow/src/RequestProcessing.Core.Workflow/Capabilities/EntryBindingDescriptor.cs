using System.Collections.Immutable;
using RequestProcessing.Core.Workflow.Data;

namespace RequestProcessing.Core.Workflow.Capabilities;

/// <summary>Declares whether a single outgoing operation joins its sender's transaction.</summary>
/// <param name="Mode">Exactly <c>noEnlistment</c> for direct calls or <c>outbox</c> for commands.</param>
/// <param name="Unit">The pinned workflow dispatch unit for an outbox, absent for a direct call.</param>
public sealed record EntryTransaction(string Mode, CapabilityRef? Unit = null);

/// <summary>Describes a resolved path for one background mutation keyed by operation ID.</summary>
/// <param name="Handler">Versioned capability implementation.</param>
/// <param name="Connector">Versioned adapter behind that handler.</param>
/// <param name="Kind">Either <c>direct</c> or <c>command</c>.</param>
/// <param name="KeyNamespace">Owner's stable namespace for operation keys.</param>
/// <param name="Correlation">Approved inbound and outbound correlation mapping.</param>
/// <param name="RejectConflicts">Whether the owner rejects a changed input under the original key.</param>
/// <param name="Deduplicate">Whether the owner protects the original effect and result against redelivery.</param>
/// <param name="ConnectorAttempts">Total sends permitted inside the connector, including the first.</param>
/// <param name="Transactions">All declarations before validation, so repetition cannot be overwritten.</param>
public sealed record EntryDelivery(CapabilityRef Handler, CapabilityRef Connector, string Kind, string KeyNamespace,
    CapabilityRef Correlation, bool RejectConflicts, bool Deduplicate, int ConnectorAttempts,
    ImmutableArray<EntryTransaction> Transactions);

/// <summary>Identifies which owner can settle the operation and how to recover a lost terminal result.</summary>
/// <param name="Authority">Effect owner responsible for the outcome and key namespace.</param>
/// <param name="Producer">Only approved source of authoritative results.</param>
/// <param name="Decoder">Exact typed operation contract understood by the result reader.</param>
/// <param name="ReceiptQuery">Independent read-only lookup, absent on event-only paths.</param>
/// <param name="ResultEvent">Verified completion event, absent on query-only paths.</param>
public sealed record EntryEvidence(CapabilityRef Authority, CapabilityRef Producer, ServiceContract Decoder,
    CapabilityRef? ReceiptQuery, CapabilityRef? ResultEvent);

/// <summary>Bounds all invocations and the independent investigation of a missing result.</summary>
/// <param name="Id">Stable policy family.</param>
/// <param name="Version">Exact positive policy revision.</param>
/// <param name="SendLimit">Total mutation authorizations, including the initial send.</param>
/// <param name="InvocationSeconds">Maximum duration of each invocation in seconds.</param>
/// <param name="ReplySeconds">Additional wait for a definitive reply in seconds.</param>
/// <param name="ProbeLimit">Maximum receipt lookups, zero when only event evidence is available.</param>
/// <param name="ExpirySeconds">Full replay horizon in seconds, including invocation, reply and recovery.</param>
/// <param name="RetentionSeconds">Minimum duration of owner key and receipt protection in seconds.</param>
/// <param name="ReplayUnknown">Whether an uncertain write could be repeated. This profile requires false.</param>
public sealed record EntryPolicy(string Id, int Version, int SendLimit, int InvocationSeconds, int ReplySeconds,
    int ProbeLimit, int ExpirySeconds, int RetentionSeconds, bool ReplayUnknown)
{
    /// <summary>Identifies an explicit, installed retry rule. Absence permits a single invocation.</summary>
    public EntryRetryPolicy? Retry
    {
        get; init;
    }
}

/// <summary>Supplies trusted host facts independently of the proposed binding and its portable identity.</summary>
/// <param name="Producer">Installed result authority for this path.</param>
/// <param name="SenderUnit">Installed enlisted dispatch unit, absent if unavailable.</param>
public sealed record EntryInstallation(CapabilityRef Producer, CapabilityRef? SenderUnit)
{
    /// <summary>Attests the retry terms independently of the published binding.</summary>
    public EntryRetryPolicy? Retry
    {
        get; init;
    }
}

/// <summary>Freezes one approved background entry operation that requires an authoritative terminal result.</summary>
public sealed class EntryBindingDescriptor
{
    private readonly byte[] _bytes;

    /// <summary>Validates the complete declaration before computing its policy and binding identities.</summary>
    /// <param name="slot">Single parameterless entry slot in the authored machine.</param>
    /// <param name="id">Binding family named by the release.</param>
    /// <param name="version">Exact positive binding revision.</param>
    /// <param name="contract">Typed entry input and complete named outcome set.</param>
    /// <param name="delivery">Resolved handler, connector, transaction and key protections.</param>
    /// <param name="evidence">Owner, decoder and recovery paths.</param>
    /// <param name="policy">Effective bounded invocation and recovery policy.</param>
    /// <param name="installed">Independently supplied producer and sender availability.</param>
    /// <exception cref="BindingFailure">The declaration cannot safely describe this entry.</exception>
    public EntryBindingDescriptor(string slot, string id, int version, ServiceContract contract, EntryDelivery delivery,
        EntryEvidence evidence, EntryPolicy policy, EntryInstallation installed)
    {
        Slot = CapabilityRef.Name(slot);
        CapabilityRef.Name(id);
        CapabilityRef.Revision(version);
        if (contract is not { Mode: "entry", Outcomes.Count: > 0 })
        {
            throw Failure("contract-mismatch", "contract");
        }
        Contract = contract;
        CheckDelivery(delivery, installed);
        CheckEvidence(id, evidence, installed);
        CheckPolicy(policy, delivery, evidence, installed);
        Delivery = delivery;
        Evidence = evidence;
        Limits = policy;
        HasSenderUnit = installed.SenderUnit != null;
        _bytes = EntryBindingEncoding.Encode(slot, id, version, contract, delivery, evidence, policy, out var policyRef);
        Policy = policyRef;
        Reference = new CapabilityRef(id, version, WorkflowDataCodec.Hash(_bytes));
    }

    /// <summary>Identifies the authored slot for which this declaration was checked.</summary>
    public string Slot
    {
        get;
    }

    /// <summary>Supplies the complete input and outcome readers required for this operation.</summary>
    public ServiceContract Contract
    {
        get;
    }

    /// <summary>Exposes the exact checked connector, transaction and key mapping.</summary>
    public EntryDelivery Delivery
    {
        get;
    }

    /// <summary>Exposes the approved owner, producer, decoder and receipt paths.</summary>
    public EntryEvidence Evidence
    {
        get;
    }

    /// <summary>Retains the invocation and recovery limits represented by the policy pin.</summary>
    public EntryPolicy Limits
    {
        get;
    }

    /// <summary>Indicates that the host also proposed a sender unit at installation.</summary>
    internal bool HasSenderUnit
    {
        get;
    }

    /// <summary>Pins the effective policy independently of the connector and handler.</summary>
    public CapabilityRef Policy
    {
        get;
    }

    /// <summary>Pins the complete portable declaration, including every schema and policy term.</summary>
    public CapabilityRef Reference
    {
        get;
    }

    /// <summary>Exports immutable publication evidence without retaining any host service instances.</summary>
    /// <returns>A detached copy of the canonical UTF-8 declaration.</returns>
    public byte[] Encode() => _bytes.ToArray();

    private BindingFailure Failure(string code, string field) => new(code, $"/slots/{Slot}/{field}");

    private void CheckDelivery(EntryDelivery delivery, EntryInstallation installed)
    {
        if (delivery is not { Kind: "direct" or "command", Handler: not null, Connector: not null, Correlation: not null })
        {
            throw Failure("invalid-delivery", "delivery");
        }
        if (delivery.Transactions.IsDefault || delivery.Transactions.Length != 1)
        {
            throw Failure("invalid-transaction", "transaction");
        }
        var transaction = delivery.Transactions[0];
        if (delivery.Kind == "direct")
        {
            if (transaction is not { Mode: "noEnlistment", Unit: null })
            {
                throw Failure("invalid-transaction", "transaction");
            }
        }
        else if (transaction is not { Mode: "outbox", Unit.Id: "workflow.dispatch" } || transaction.Unit != installed?.SenderUnit)
        {
            throw Failure("invalid-transaction", "transaction");
        }
        try
        {
            CapabilityRef.Name(delivery.KeyNamespace);
        }
        catch (BindingFailure)
        {
            throw Failure("invalid-key", "key");
        }
        if (!delivery.RejectConflicts || !delivery.Deduplicate)
        {
            throw Failure("unsafe-redelivery", "key");
        }
    }

    private void CheckEvidence(string id, EntryEvidence evidence, EntryInstallation installed)
    {
        if (evidence?.Authority == null || evidence.Producer == null || evidence.Producer != installed?.Producer)
        {
            throw Failure("untrusted-producer", "producer");
        }
        if (evidence.Decoder == null || !Contract.Matches(evidence.Decoder))
        {
            throw Failure("decoder-mismatch", "decoder");
        }
        if (evidence.ReceiptQuery == null && evidence.ResultEvent == null || evidence.ReceiptQuery?.Id == id)
        {
            throw Failure("invalid-recovery", "recovery");
        }
    }

    private void CheckPolicy(EntryPolicy policy, EntryDelivery delivery, EntryEvidence evidence, EntryInstallation installed)
    {
        if (policy == null || policy.Retry != installed.Retry || delivery.ConnectorAttempts != 1 || policy.ReplayUnknown
            || policy.InvocationSeconds <= 0 || policy.ReplySeconds <= 0
            || policy.ExpirySeconds < (long)policy.InvocationSeconds + policy.ReplySeconds
            || (evidence.ReceiptQuery == null ? policy.ProbeLimit != 0 : policy.ProbeLimit <= 0))
        {
            throw Failure("unsafe-policy", "policy");
        }
        try
        {
            CapabilityRef.Name(policy.Id);
            CapabilityRef.Revision(policy.Version);
        }
        catch (BindingFailure)
        {
            throw Failure("invalid-policy", "policy");
        }
        if (policy.Retry is { } retry)
        {
            if (delivery.Kind != "direct" || policy.SendLimit is < 2 or > 16 || retry.MaxAttempts != policy.SendLimit ||
                retry.ReserveRecoveryRead && !retry.ReadOnly ||
                retry.DelaySeconds <= 0 || retry.MaxDelaySeconds < retry.DelaySeconds ||
                retry.MaxDelaySeconds >= policy.ExpirySeconds ||
                retry.JitterSeconds < 0 || retry.JitterSeconds > retry.MaxDelaySeconds ||
                (long)retry.DelaySeconds + policy.InvocationSeconds > policy.ExpirySeconds)
            {
                throw Failure("unsafe-policy", "policy");
            }
        }
        else if (policy.SendLimit != 1)
        {
            throw Failure("unsafe-policy", "policy");
        }
        if (policy.RetentionSeconds < policy.ExpirySeconds)
        {
            throw Failure("insufficient-retention", "retention");
        }
    }
}

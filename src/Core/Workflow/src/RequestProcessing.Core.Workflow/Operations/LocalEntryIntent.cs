using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;

namespace RequestProcessing.Core.Workflow.Operations;

/// <summary>Freezes the protected result association separately from the canonical invocation input.</summary>
public sealed class LocalEntryIntent
{
    private readonly byte[] _input;

    /// <summary>Copies the authorized operation argument and verifies its original commitment.</summary>
    /// <param name="wait">Protected terminal result for a confirmed request visit.</param>
    /// <param name="input">Canonical typed operation argument.</param>
    public LocalEntryIntent(SignalWaitSpec wait, byte[] input)
    {
        wait.ValidateShape();
        if (wait.IsInitial || input is not { Length: > 0 and <= 65536 })
        {
            throw new ReleaseFailure("invalid-entry");
        }
        _input = input.ToArray();
        if (WorkflowDataCodec.Hash(_input) != wait.Target.InputDigest)
        {
            throw new ReleaseFailure("entry-conflict");
        }
        Wait = wait;
    }

    /// <summary>Identifies the only authenticated result binding for this intent.</summary>
    public SignalWaitSpec Wait
    {
        get;
    }

    /// <summary>Names the public run originally admitted by this catalog.</summary>
    public Guid RunId => Wait.Target.Run;

    /// <summary>Names the original operation independently of the worker and payload.</summary>
    public string Operation => Wait.Target.Operation;

    /// <summary>Supplies the same owner key across calls and lookups.</summary>
    public string Key => Wait.Target.Key;

    /// <summary>Identifies the typed argument independently of the selected result.</summary>
    public string InputDigest => Wait.Target.InputDigest;

    /// <summary>Restores the checked operation argument without allowing a Start or result schema.</summary>
    /// <typeparam name="T">Original input type.</typeparam>
    /// <param name="reader">Installed historical argument reader.</param>
    /// <returns>The verified immutable payload.</returns>
    public WorkflowPayload<T> ReadInput<T>(WorkflowDataContract<T> reader)
    {
        var result = WorkflowDataCodec.Decode(_input, reader);
        if (reader.Role != WorkflowDataRole.OperationInput || result.Digest != InputDigest)
        {
            throw new ReleaseFailure("entry-conflict");
        }
        return result;
    }

    /// <summary>Derives the sole request occurrence from the scoped run, visit, site and pinned key namespace.</summary>
    /// <param name="scope">Original admission scope.</param>
    /// <param name="runId">Public admitted run.</param>
    /// <param name="visitId">Confirmed public request visit.</param>
    /// <param name="requestState">Authored request state.</param>
    /// <param name="descriptor">Original direct binding.</param>
    /// <returns>The stable lower-case SHA-256 operation identity.</returns>
    public static string OperationId(ReleaseScope scope, Guid runId, string visitId, string requestState,
        EntryBindingDescriptor descriptor) => WorkflowDataCodec.DescriptorDigest(new Dictionary<string, object?>
        {
            ["format"] = "workflow-entry/1",
            ["environment"] = scope.Environment,
            ["catalog"] = scope.Catalog,
            ["run"] = runId.ToString("N"),
            ["visit"] = visitId,
            ["path"] = $"/machine/states/{requestState}/request",
            ["slot"] = descriptor.Slot,
            ["ordinal"] = 1,
            ["namespace"] = descriptor.Delivery.KeyNamespace
        });

    /// <summary>Maps the original operation into its approved owner namespace without using attempt or payload data.</summary>
    /// <param name="operation">Original operation identity.</param>
    /// <param name="descriptor">Pinned delivery contract.</param>
    /// <returns>Stable key for invocation and independent receipt lookup.</returns>
    public static string OwnerKey(string operation, EntryBindingDescriptor descriptor) =>
        WorkflowDataCodec.DescriptorDigest(new Dictionary<string, object?>
        {
            ["format"] = "workflow-owner-key/1",
            ["namespace"] = descriptor.Delivery.KeyNamespace,
            ["operation"] = operation
        });
}

/// <summary>Records the only possible mutation attempt and its bounded reconciliation window.</summary>
/// <param name="AttemptId">Claim that first committed the send right.</param>
/// <param name="AtUtc">Database authorization time.</param>
/// <param name="DeadlineUtc">End of the pinned investigation budget.</param>
/// <param name="AttemptNumber">Reservation sequence, starting at one.</param>
/// <param name="FirstUtc">Original reservation time for later attempts.</param>
public sealed record EntryAuthorization(Guid AttemptId, DateTimeOffset AtUtc, DateTimeOffset DeadlineUtc,
    int AttemptNumber = 1, DateTimeOffset? FirstUtc = null);

/// <summary>Exposes the current lease and all information required to choose receipt-only recovery.</summary>
/// <param name="Intent">Original protected operation.</param>
/// <param name="ClaimId">Current owner or empty for a stored result.</param>
/// <param name="Generation">Increasing lease generation.</param>
/// <param name="ExpiresUtc">Database-clock expiry or default for a stored result.</param>
/// <param name="Authorization">Most recent send right. A possible effect always requires reconciliation.</param>
/// <param name="Probes">Number of lookup rights consumed across all workers.</param>
/// <param name="Receipt">Original durable result when no further owner interaction is required.</param>
public sealed record EntryClaim(LocalEntryIntent Intent, Guid ClaimId, long Generation, DateTimeOffset ExpiresUtc,
    EntryAuthorization? Authorization = null, int Probes = 0, SignalReceipt? Receipt = null)
{
    /// <summary>Indicates that this acquisition observed a due, verified no-effect decision for the prior attempt.</summary>
    public bool RetryDue
    {
        get; init;
    }

    /// <summary>Database timestamp of the newly committed send or lookup right, absent on ordinary lease reads.</summary>
    public DateTimeOffset? IssuedUtc
    {
        get; init;
    }
}

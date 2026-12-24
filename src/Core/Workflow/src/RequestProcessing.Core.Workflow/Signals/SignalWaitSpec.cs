using System.Text;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Signals;

/// <summary>Freezes one protected terminal outcome for an exact operation and public visit or pending Start.</summary>
/// <param name="Reference">Opaque host lookup key.</param>
/// <param name="Scope">Original isolation boundary.</param>
/// <param name="Tenant">Trusted tenant within that scope.</param>
/// <param name="Owner">Original authority for the operation.</param>
/// <param name="Producer">Only authenticated result source accepted by this binding.</param>
/// <param name="Target">Pinned operation, owner revision, contract, placement and intended occurrence.</param>
/// <param name="Signal">Authorized article signal or entry outcome.</param>
/// <param name="ResultSchema">Original result schema pin.</param>
/// <param name="Correlation">Historical operational correlation.</param>
/// <param name="Cause">Expected upstream occurrence for the authenticated result.</param>
public sealed record SignalWaitSpec(string Reference, ReleaseScope Scope, string? Tenant, string Owner, string Producer,
    ReplyTarget Target, string Signal, CapabilityRef ResultSchema, string Correlation, string? Cause)
{
    /// <summary>Identifies a pending first submission by Start occurrence, before its public visit is known.</summary>
    public bool IsInitial => Target.Visit.StartsWith("start/", StringComparison.Ordinal);

    /// <summary>Extracts the portable binding from a trusted association without retaining its reader.</summary>
    /// <typeparam name="T">Historical result type.</typeparam>
    /// <param name="association">Exact host association.</param>
    /// <returns>Portable declaration checked separately against stored history at acceptance.</returns>
    public static SignalWaitSpec From<T>(ReplyAssociation<T> association) =>
        new(association.Reference, association.Scope, association.Tenant, association.Owner, association.Producer,
            association.Target, association.Outcome, association.ResultSchema, association.Correlation, association.Cause);

    /// <summary>Checks an ordinary article wait before its graph and placement are resolved.</summary>
    public void Validate()
    {
        ValidateShape();
        if (!Supports(Signal))
        {
            throw new ReleaseFailure("admission-forbidden");
        }
    }

    /// <summary>Checks the original request site and outcome against the historical installation.</summary>
    /// <param name="plan">Verified executable for the original release.</param>
    public void ValidateEntry(VerifiedEntryPlan plan)
    {
        ValidateEntry(plan.Descriptor);
        if (Scope != plan.Manifest.Reference.Scope || Target.Operation != LocalEntryIntent.OperationId(
            Scope, Target.Run, Target.Visit, plan.RequestState, plan.Descriptor))
        {
            throw new ReleaseFailure("admission-forbidden");
        }
    }

    /// <summary>Checks the exact producer, contract, outcome and ownership of an entry result.</summary>
    /// <param name="descriptor">Independently installed entry declaration.</param>
    internal void ValidateEntry(EntryBindingDescriptor descriptor)
    {
        ValidateShape();
        if (IsInitial || descriptor.Contract.Outcomes.Count != 1 ||
            !descriptor.Contract.Outcomes.TryGetValue(Signal, out var reader) ||
            ResultSchema != new CapabilityRef(reader.Id, reader.Version, reader.Digest) ||
            Owner != descriptor.Evidence.Authority.Id || Target.OwnerRevision != descriptor.Evidence.Authority.Version ||
            Producer != descriptor.Evidence.Producer.Id || Target.Contract != descriptor.Contract.Reference ||
            Target.Key != LocalEntryIntent.OwnerKey(Target.Operation, descriptor) ||
            !Guid.TryParseExact(Cause, "N", out var cause) || cause == Guid.Empty || cause.ToString("N") != Cause)
        {
            throw new ReleaseFailure("admission-forbidden");
        }
    }

    /// <summary>Checks the shared wait format before a caller verifies its use against an installed profile.</summary>
    internal void ValidateShape()
    {
        if (Scope is null || ResultSchema is null || Target is not
            {
                Contract: not null, Placement: not null,
                OwnerRevision: > 0, Visit: not null
            } || Target.Run == Guid.Empty || !Hex(Target.InputDigest) ||
            !IngressMetadata.ValidId(Correlation) || Cause != null && !IngressMetadata.ValidId(Cause) ||
            string.IsNullOrEmpty(Signal) || Signal.Length > 80 || !char.IsAsciiLetter(Signal[0]) ||
            Signal.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
        {
            throw new ReleaseFailure("admission-forbidden");
        }

        if (IsInitial)
        {
            var occurrence = Target.Visit[6..];
            if (Signal != "submit" || !Hex(occurrence, 32) || Guid.ParseExact(occurrence, "N") == Guid.Empty)
            {
                throw new ReleaseFailure("admission-forbidden");
            }
        }
        else if (!Hex(Target.Visit))
        {
            throw new ReleaseFailure("admission-forbidden");
        }

        CaseIdentity.ValidateOpaque(Reference);
        CaseIdentity.ValidateOpaque(Target.Operation);
        CaseIdentity.ValidateOpaque(Target.Key);
        ReleaseScope.Coordinate(Owner);
        ReleaseScope.Coordinate(Producer);
        if (Tenant != null)
        {
            ReleaseScope.Coordinate(Tenant);
        }
    }

    /// <summary>Identifies supported article outcomes before checking the pinned graph.</summary>
    /// <param name="signal">Exact outcome named by the protected operation.</param>
    /// <returns>True for a supported article signal.</returns>
    internal static bool Supports(string signal) => signal is "submit" or "revise" or "accept" or "cancel";

    /// <summary>Checks an exact lowercase hexadecimal identifier.</summary>
    /// <param name="value">Value supplied by the trusted reader or provider.</param>
    /// <param name="length">Required number of digits.</param>
    /// <returns>True only for a complete identifier of the expected size.</returns>
    internal static bool Hex(string value, int length = 64) =>
        value != null && value.Length == length && value.All(char.IsAsciiHexDigitLower);
}

/// <summary>Transfers an authenticated canonical result to the trusted transactional store.</summary>
public sealed class SignalInput
{
    private readonly EntryBindingDescriptor? _entry;
    private readonly (Guid Attempt, Guid Start, CapabilityRef Dispatch, CapabilityRef Result)? _command;

    /// <summary>Freezes the grant and canonical envelope after shared ingress verification.</summary>
    /// <param name="grant">Live callback permission to recheck through commit.</param>
    /// <param name="messageId">Stable scoped delivery identity.</param>
    /// <param name="wait">Trusted association to compare with the registered historical wait.</param>
    /// <param name="canonicalResult">Exact canonical workflow-data result.</param>
    /// <param name="entry">Pinned entry binding, absent for article signals.</param>
    /// <param name="command">Original command identities proven by the authenticated result envelope.</param>
    internal SignalInput(AdmissionAccess grant, string messageId, SignalWaitSpec wait, string canonicalResult,
        EntryBindingDescriptor? entry = null,
        (Guid Attempt, Guid Start, CapabilityRef Dispatch, CapabilityRef Result)? command = null)
    {
        _entry = entry;
        _command = command;
        Grant = grant;
        MessageId = messageId;
        Wait = wait;
        CanonicalResult = canonicalResult;
        Validate();
    }

    /// <summary>Identifies the exact service binding used to authorize this result, absent for articles.</summary>
    public CapabilityRef? EntryBinding => _entry?.Reference;

    /// <summary>Identifies the authorized command attempt, absent for direct and article results.</summary>
    public Guid? CommandAttemptId => _command?.Attempt;

    /// <summary>Checks command evidence against independent historical installation and authorization facts.</summary>
    /// <param name="profile">Historical command installation.</param>
    /// <param name="startOccurrence">Committed Start occurrence.</param>
    /// <param name="attemptId">Committed command authorization identity.</param>
    /// <returns>True only for an exact match of both senders, installation and original occurrences.</returns>
    public bool MatchesCommand(LocalEntryProfile profile, Guid startOccurrence, Guid attemptId) =>
        _command is { } command && profile.IsCommand && profile.Deployment != null &&
        command.Attempt == attemptId && command.Start == startOccurrence && EntryBinding == profile.Descriptor.Reference &&
        command.Dispatch == profile.DispatchUnit && command.Result == profile.ResultUnit &&
        Wait.Scope == profile.Manifest.Reference.Scope && Wait.Cause == profile.CommandId(Wait.Target.Operation, startOccurrence).ToString("N");

    /// <summary>Identifies the callback permission verified at ingress.</summary>
    public AdmissionAccess Grant
    {
        get;
    }

    /// <summary>Identifies one message within this authenticated producer and scope.</summary>
    public string MessageId
    {
        get;
    }

    /// <summary>Describes the original approved result binding.</summary>
    public SignalWaitSpec Wait
    {
        get;
    }

    /// <summary>Retains the verified result as immutable canonical JSON.</summary>
    public string CanonicalResult
    {
        get;
    }

    /// <summary>Checks that the live issuer matches the binding and the detached envelope is bounded.</summary>
    public void Validate()
    {
        if (_entry == null)
        {
            Wait.Validate();
        }
        else
        {
            Wait.ValidateEntry(_entry);
        }
        if ((_command != null) != (_entry?.Delivery.Kind == "command"))
        {
            throw new ReleaseFailure("admission-forbidden");
        }
        Grant.Verify(null, AdmissionAction.Reply);
        if (Grant.Scope != Wait.Scope || Grant.Owner != Wait.Owner || Grant.Producer != Wait.Producer ||
            Grant.Tenant != Wait.Tenant || !IngressMetadata.ValidId(MessageId) ||
            CanonicalResult is not { Length: > 0 and <= 65536 } || Encoding.UTF8.GetByteCount(CanonicalResult) > 65536)
        {
            throw new ReleaseFailure("admission-forbidden");
        }
    }

    /// <summary>Fingerprints one terminal fact independently of transport aliases and worker attempts.</summary>
    /// <returns>Lowercase SHA-256 of the original operation, typed result and trust boundary.</returns>
    public string Digest() => WorkflowDataCodec.Hash(JsonSerializer.SerializeToUtf8Bytes(new
    {
        format = "workflow-signal/1",
        Wait.Scope,
        Wait.Tenant,
        Wait.Owner,
        Wait.Target,
        Wait.Signal,
        Wait.ResultSchema,
        CanonicalResult
    }));
}

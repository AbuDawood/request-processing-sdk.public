using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Admissions;

/// <summary>Confirms a committed admission. No execution milestone is implied.</summary>
/// <param name="RunId">Public run identity retained across retries.</param>
/// <param name="AcceptedUtc">Original acceptance time in UTC.</param>
public sealed record AdmissionReceipt(Guid RunId, DateTimeOffset AcceptedUtc);

/// <summary>Contains the detached historical evidence available to a separately authorized reader.</summary>
/// <param name="Identity">Original stable case coordinates.</param>
/// <param name="Purpose">Admitted purpose within the case.</param>
/// <param name="Receipt">Original run ID and time.</param>
/// <param name="Binding">Immutable group and policy selected on first admission.</param>
/// <param name="Selection">Exact verified activation, including manifest and execution pins.</param>
/// <param name="Eligibility">Lifecycle and deployment revisions checked for this purpose.</param>
/// <param name="RuleRevision">Host rule version used to select this purpose.</param>
/// <param name="input">Original canonical start envelope, copied on construction.</param>
public sealed class AdmissionRecord(CaseIdentity Identity, string Purpose, AdmissionReceipt Receipt,
    PlacementDecision Binding, ConfiguredSelection Selection, PlacementEligibility Eligibility,
    long RuleRevision, byte[] input)
{
    private readonly byte[] bytes = input.ToArray();

    /// <summary>Identifies the original subject.</summary>
    public CaseIdentity Identity { get; } = Identity;

    /// <summary>Names the accepted purpose.</summary>
    public string Purpose { get; } = Purpose;

    /// <summary>Provides the immutable public result.</summary>
    public AdmissionReceipt Receipt { get; } = Receipt;

    /// <summary>Identifies the logical group and its first admission policy revision.</summary>
    public PlacementDecision Binding { get; } = Binding;

    /// <summary>Provides the retained deployment, independent of the current route.</summary>
    public ConfiguredSelection Selection { get; } = Selection;

    /// <summary>Identifies the eligibility checks applied at acceptance.</summary>
    public PlacementEligibility Eligibility { get; } = Eligibility;

    /// <summary>Identifies the business rule used to select this purpose.</summary>
    public long RuleRevision { get; } = RuleRevision;

    /// <summary>Opens the admitted input without substituting a newer reader or applying defaults.</summary>
    /// <typeparam name="T">Type of the original input contract.</typeparam>
    /// <param name="reader">Historical Start reader, or null to report missing evidence.</param>
    /// <returns>The verified canonical payload.</returns>
    public WorkflowPayload<T> ReadInput<T>(WorkflowDataContract<T>? reader)
    {
        var result = WorkflowDataCodec.Decode(bytes, reader);
        if (result.Contract.Role != WorkflowDataRole.Start || !Matches(result.ToArray()))
        {
            throw new ReleaseFailure("corrupt-admission");
        }
        return result;
    }

    /// <summary>Compares canonical bytes including codec and schema.</summary>
    /// <param name="input">Candidate canonical start envelope.</param>
    /// <returns>True only for the original bytes.</returns>
    internal bool Matches(byte[] input) => bytes.AsSpan().SequenceEqual(input);
}

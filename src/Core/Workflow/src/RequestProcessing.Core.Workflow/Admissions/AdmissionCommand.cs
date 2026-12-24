using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Admissions;

/// <summary>Captures immutable business intent and its independent producer retry key.</summary>
public sealed class AdmissionCommand
{
    private readonly byte[] bytes;

    private AdmissionCommand(CaseIdentity identity, string purpose, string key, byte[] canonical)
    {
        ArgumentNullException.ThrowIfNull(identity);
        Identity = identity;
        Purpose = ReleaseScope.Coordinate(purpose);
        Key = CaseIdentity.ValidateOpaque(key);
        bytes = canonical;
    }

    /// <summary>Builds a start request from the exact schema and normalized bytes of validated start data.</summary>
    /// <typeparam name="T">Application value type bound to the start schema.</typeparam>
    /// <param name="identity">Host-derived subject to authorize.</param>
    /// <param name="purpose">Unique authorized purpose within the case.</param>
    /// <param name="key">Stable opaque key within the authenticated producer and scope.</param>
    /// <param name="input">Immutable canonical start payload.</param>
    /// <returns>A command independent of transport and deployment choices.</returns>
    public static AdmissionCommand Create<T>(CaseIdentity identity, string purpose, string key, WorkflowPayload<T> input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Contract.Role != WorkflowDataRole.Start)
        {
            throw new ReleaseFailure("invalid-start-input");
        }
        return new(identity, purpose, key, input.ToArray());
    }

    /// <summary>Identifies the subject before workload selection.</summary>
    public CaseIdentity Identity
    {
        get;
    }

    /// <summary>Identifies one independent run on this subject.</summary>
    public string Purpose
    {
        get;
    }

    /// <summary>Names the producer command to reconcile across deliveries.</summary>
    public string Key
    {
        get;
    }

    /// <summary>Detaches the complete canonical workflow-data/1 envelope.</summary>
    /// <returns>A fresh copy including the schema identity.</returns>
    public byte[] Input() => bytes.ToArray();
}

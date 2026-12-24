using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Operations;

/// <summary>Identifies the sole logical request at a verified simulation visit across duplicate deliveries.</summary>
public sealed class EntryOperationContext : IOperationContext
{
    /// <summary>Derives an occurrence key independently of delivery attempts and mutable answer data.</summary>
    /// <param name="plan">Reviewed request and scope.</param>
    /// <param name="runId">Host-created simulation identity.</param>
    /// <param name="visitId">Native pointer at the observed request wait.</param>
    internal EntryOperationContext(EntrySimulationPlan plan, Guid runId, string visitId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(visitId);
        if (runId == Guid.Empty)
        {
            throw new ArgumentException("Missing simulation run.", nameof(runId));
        }

        RunId = runId;
        VisitId = visitId;
        Release = plan.Manifest.Target;
        ReleaseDigest = plan.Digest;
        RequestPath = $"/machine/states/{plan.RequestState}/request";
        var scope = plan.Manifest.Reference.Scope;
        OperationId = WorkflowDataCodec.DescriptorDigest(new Dictionary<string, object?>
        {
            ["environment"] = scope.Environment,
            ["catalog"] = scope.Catalog,
            ["run"] = CorrelationId,
            ["visit"] = visitId,
            ["path"] = RequestPath,
            ["slot"] = plan.Slot,
            ["ordinal"] = 1
        });
    }

    /// <summary>Identifies the simulation independently of the private native instance.</summary>
    public Guid RunId
    {
        get;
    }

    /// <summary>Names the reviewed release revision.</summary>
    public ReleaseKey Release
    {
        get;
    }

    /// <summary>Identifies the immutable simulation definition and dependencies.</summary>
    public string ReleaseDigest
    {
        get;
    }

    /// <summary>Identifies the native execution pointer for this occurrence.</summary>
    public string VisitId
    {
        get;
    }

    /// <summary>Locates the authored request within the source.</summary>
    public string RequestPath
    {
        get;
    }

    /// <summary>Correlates all redeliveries of this invocation.</summary>
    public string OperationId
    {
        get;
    }

    /// <summary>Identifies the single synthetic invocation permitted for the operation.</summary>
    public int AttemptNumber => 1;

    /// <summary>Links the simulated operations belonging to this run.</summary>
    public string CorrelationId => RunId.ToString("N");
}

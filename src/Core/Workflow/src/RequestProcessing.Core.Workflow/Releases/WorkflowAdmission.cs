using RequestProcessing.Core.Workflow.Definitions;

namespace RequestProcessing.Core.Workflow.Releases;

/// <summary>Records the original route decision for one start independently of live execution.</summary>
public sealed class WorkflowAdmission
{
    /// <summary>Reserves an execution identity and captures its immutable release and route generation.</summary>
    /// <param name="startKey">Route-scoped identity for retrying this start.</param>
    /// <param name="inputIdentity">Immutable identifier of the request contents.</param>
    /// <param name="generation">Route generation when the start was accepted.</param>
    /// <param name="release">Published release selected at admission.</param>
    internal WorkflowAdmission(string startKey, string inputIdentity, long generation, PublishedRelease release)
    {
        RunId = Guid.NewGuid();
        StartKey = startKey;
        InputIdentity = inputIdentity;
        Generation = generation;
        Release = release.Key;
        Plan = release.Plan;
    }

    /// <summary>Identifies the admitted run across retries of the same start.</summary>
    public Guid RunId
    {
        get;
    }

    /// <summary>Gives the case-sensitive key used to admit this start on its route.</summary>
    public string StartKey
    {
        get;
    }

    /// <summary>Identifies the accepted inputs for detecting conflicting retries.</summary>
    public string InputIdentity
    {
        get;
    }

    /// <summary>Identifies the selection generation that admitted this run.</summary>
    public long Generation
    {
        get;
    }

    /// <summary>Names the public release selected for the entire run.</summary>
    public ReleaseKey Release
    {
        get;
    }

    /// <summary>Provides the lowercase SHA-256 of the pinned canonical release.</summary>
    public string ReleaseDigest => Plan.Digest;

    /// <summary>Provides the selected graph even after later activations or rollbacks.</summary>
    public WorkflowPlan Plan
    {
        get;
    }
}

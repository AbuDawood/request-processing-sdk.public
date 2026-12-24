using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Data;

/// <summary>Exposes invocation metadata supplied by a trusted adapter, without granting authority.</summary>
public interface IOperationContext
{
    /// <summary>Identifies the public run across attempts.</summary>
    Guid RunId
    {
        get;
    }

    /// <summary>Identifies the release selected at admission.</summary>
    ReleaseKey Release
    {
        get;
    }

    /// <summary>Verifies the selected release independently of payload digests.</summary>
    string ReleaseDigest
    {
        get;
    }

    /// <summary>Identifies the originating occurrence, including repeated visits to one state.</summary>
    string VisitId
    {
        get;
    }

    /// <summary>Correlates all technical attempts of one logical operation.</summary>
    string OperationId
    {
        get;
    }

    /// <summary>Counts technical invocations of this operation starting at one.</summary>
    int AttemptNumber
    {
        get;
    }

    /// <summary>Links related diagnostic observations across service boundaries.</summary>
    string CorrelationId
    {
        get;
    }
}

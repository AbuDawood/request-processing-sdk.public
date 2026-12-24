namespace RequestProcessing.Core.Workflow.Admissions;

/// <summary>Freezes trusted provenance for one submission across internal retries. A receipt lookup cannot replace it.</summary>
public sealed class StartOrigin
{
    /// <summary>Allocates an occurrence only after the submission has been authorized.</summary>
    /// <param name="submitter">Live, verified submission grant.</param>
    /// <param name="correlation">Approved value or null to create a root correlation.</param>
    /// <param name="cause">Verified upstream occurrence when this start has a parent.</param>
    internal StartOrigin(AdmissionAccess submitter, string? correlation, string? cause)
    {
        Submitter = submitter;
        Correlation = correlation ?? Guid.NewGuid().ToString("N");
        Cause = cause;
        Occurrence = Guid.NewGuid();
    }

    /// <summary>Identifies the authenticated scope, owner, actor, producer, tenant and permission revision.</summary>
    public AdmissionAccess Submitter
    {
        get;
    }

    /// <summary>Groups related work independently of command or run identity.</summary>
    public string Correlation
    {
        get;
    }

    /// <summary>Identifies this start as a possible immediate cause for later dispatch.</summary>
    public Guid Occurrence
    {
        get;
    }

    /// <summary>Identifies the verified immediate parent, absent for a root.</summary>
    public string? Cause
    {
        get;
    }
}

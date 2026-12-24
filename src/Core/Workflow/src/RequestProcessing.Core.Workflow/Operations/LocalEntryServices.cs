using RequestProcessing.Core.Workflow.Capabilities;

namespace RequestProcessing.Core.Workflow.Operations;

/// <summary>Adapts an installed local service to the single direct call authorized by Workflow.</summary>
/// <typeparam name="TInput">Historical operation argument type.</typeparam>
/// <typeparam name="TResult">Result value in the owner's receipt.</typeparam>
public interface ILocalEntryHandler<TInput, TResult>
{
    /// <summary>Identifies the approved handler implementation.</summary>
    CapabilityRef Handler
    {
        get;
    }

    /// <summary>Identifies the installed direct service connector.</summary>
    CapabilityRef Connector
    {
        get;
    }

    /// <summary>Submits the typed argument with the supplied stable context to the self-committing service.</summary>
    /// <param name="context">Original owner key, correlation and authorization.</param>
    /// <param name="input">Verified operation argument.</param>
    /// <param name="cancellationToken">Cooperative deadline for this single attempt.</param>
    /// <returns>Authoritative keyed receipt, or null for an unresolved write.</returns>
    Task<LocalEntryReceipt<TResult>?> InvokeAsync(LocalEntryInvocation context, TInput input, CancellationToken cancellationToken);
}

/// <summary>Adapts a read-only lookup of an existing owner receipt independently of the mutation handler.</summary>
/// <typeparam name="TResult">Installed historical result type.</typeparam>
public interface ILocalReceiptQuery<TResult>
{
    /// <summary>Identifies the independently registered receipt reader.</summary>
    CapabilityRef Reader
    {
        get;
    }

    /// <summary>Reads authoritative evidence without submitting or repeating the mutation.</summary>
    /// <param name="context">Original key, correlation and attempt under a new delivery.</param>
    /// <param name="cancellationToken">Cooperative lookup deadline.</param>
    /// <returns>The historical receipt, or null when unavailable or pending.</returns>
    Task<LocalEntryReceipt<TResult>?> LookupAsync(LocalEntryInvocation context, CancellationToken cancellationToken);
}

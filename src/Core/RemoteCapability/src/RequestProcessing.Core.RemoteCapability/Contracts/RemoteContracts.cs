using System.Data.Common;

namespace RequestProcessing.Core.RemoteCapability;

/// <summary>Selects the declared operation and HTTP method. A trigger is outbound only.</summary>
public enum RestOperation
{
    /// <summary>Search with bounded application filters.</summary>
    Search,
    /// <summary>Read selected subjects with normal per-record authorization.</summary>
    Selected,
    /// <summary>Create a business object.</summary>
    Create,
    /// <summary>Replace or update a specific revision.</summary>
    Edit,
    /// <summary>Remove a specific revision.</summary>
    Delete,
    /// <summary>Remove a specific association.</summary>
    Unassign,
    /// <summary>Execute an explicitly named business command.</summary>
    Execute,
    /// <summary>Submit an explicit Start request.</summary>
    Start,
    /// <summary>Publish an occurrence for a receiver-selected purpose.</summary>
    Referral
}

/// <summary>Stable original coordinates chosen by the producer before staging.</summary>
/// <param name="Id">Logical message retained on redelivery.</param>
/// <param name="Subject">Opaque business subject.</param>
/// <param name="BusinessKey">Stable key of this obligation.</param>
/// <param name="Cause">Immediate cause of publication.</param>
/// <param name="Correlation">Approved correlation across the workflow.</param>
public sealed record RemotePublication(Guid Id, string Subject, string BusinessKey, string Cause, string Correlation);

/// <summary>Host adapter for one versioned trigger and one owner unit.</summary>
/// <typeparam name="T">Declared trigger input.</typeparam>
public interface IRemoteSender<T>
{
    /// <summary>Stages the independent original and the obligation without committing either.</summary>
    /// <param name="input">Business facts for the enrolled source.</param>
    /// <param name="publication">Stable coordinates for commit and recovery.</param>
    /// <param name="transaction">The caller's active owner transaction.</param>
    /// <param name="cancellationToken">Cancels staging. Roll back the unit on failure.</param>
    /// <returns>Completion of staging only.</returns>
    Task StageAsync(T input, RemotePublication publication, DbTransaction transaction, CancellationToken cancellationToken);
}

/// <summary>Identifies a service relationship and approved operation independently of the human actor.</summary>
/// <param name="Environment">Enrolled environment.</param>
/// <param name="Server">Enrolled server.</param>
/// <param name="Application">Application grant checked for this request.</param>
/// <param name="ServiceId">Approved service within the application.</param>
/// <param name="Operation">Declared operation.</param>
/// <param name="Version">Installed contract version.</param>
public sealed record RemoteCaller(string Environment, string Server, string Application, string ServiceId, string Operation, int Version);

/// <summary>Caller-supplied coordinates of a logical request, retained separately from transport delivery.</summary>
/// <param name="Subject">Business subject the owner must authorize.</param>
/// <param name="IdempotencyKey">Effective owner key for the obligation.</param>
/// <param name="OperationId">Stable operation identifier.</param>
/// <param name="AttemptId">Authorized attempt.</param>
/// <param name="Cause">Immediate business cause.</param>
/// <param name="Correlation">Validated diagnostic correlation.</param>
public sealed record RemoteCall(string Subject, string IdempotencyKey, Guid OperationId, Guid AttemptId,
    string Cause, string Correlation);

/// <summary>Verified handler context. The owner separately checks the acting reviewer and subject.</summary>
/// <param name="Caller">Authenticated operation identity.</param>
/// <param name="Call">Original operation metadata.</param>
/// <param name="InputDigest">Fingerprint of the pinned call, subject and typed input.</param>
/// <param name="DeliveryId">Fresh identity of this transport exchange.</param>
public sealed record RemoteInvocation(RemoteCaller Caller, RemoteCall Call, string InputDigest, Guid DeliveryId)
{
    /// <summary>Gets the effective owner key for duplicate detection.</summary>
    public string IdempotencyKey => Call.IdempotencyKey;
}

/// <summary>Runs one service call using the application's normal scoped dependencies.</summary>
/// <typeparam name="TIn">Declared request body.</typeparam>
/// <typeparam name="TOut">Declared outcome or business receipt.</typeparam>
public interface IRemoteHandler<in TIn, TOut>
{
    /// <summary>Authorizes the business effect and returns the owner's result.</summary>
    /// <param name="input">Typed and bounded input.</param>
    /// <param name="call">Authenticated metadata without transport credentials.</param>
    /// <param name="cancellationToken">Ends waiting without implying rollback.</param>
    /// <returns>The application result.</returns>
    Task<TOut> HandleAsync(TIn input, RemoteInvocation call, CancellationToken cancellationToken);
}

/// <summary>Authoritative lookup for the original input without repeating a command.</summary>
/// <param name="Caller">Caller authorized for lookup.</param>
/// <param name="Call">Scope and identity to locate.</param>
/// <param name="InputDigest">Required original fingerprint.</param>
/// <param name="DeliveryId">Identity of the read exchange.</param>
public sealed record ReceiptRequest(RemoteCaller Caller, RemoteCall Call, string InputDigest, Guid DeliveryId);

/// <summary>Owner evidence for a completed command. An absent receipt remains uncertain.</summary>
/// <typeparam name="T">Original typed result.</typeparam>
/// <param name="Key">Stored idempotency key.</param>
/// <param name="InputDigest">Stored input fingerprint.</param>
/// <param name="Result">Original effect receipt.</param>
public sealed record ReceiptLookup<T>(string Key, string InputDigest, T Result);

/// <summary>Read-only authoritative endpoint for one recoverable command.</summary>
/// <typeparam name="T">Command result.</typeparam>
public interface IRemoteReceiptReader<T>
{
    /// <summary>Reads independently stored evidence after checking the caller and scope.</summary>
    /// <param name="request">Original coordinates and fingerprint.</param>
    /// <param name="cancellationToken">Ends the lookup.</param>
    /// <returns>Committed evidence or null when no result can be established.</returns>
    Task<ReceiptLookup<T>?> ReadAsync(ReceiptRequest request, CancellationToken cancellationToken);
}

/// <summary>Closed failure categories safe to return across the host boundary.</summary>
public enum RemoteError
{
    /// <summary>No acceptable peer evidence was supplied.</summary>
    Unauthorized,
    /// <summary>The current authority refused the operation.</summary>
    Forbidden,
    /// <summary>The selected version, contract or request is invalid.</summary>
    Invalid,
    /// <summary>The original identity refers to different evidence.</summary>
    Conflict,
    /// <summary>Business evidence remains outstanding.</summary>
    Pending,
    /// <summary>The outcome cannot be established. A write may already have committed.</summary>
    Unavailable
}

/// <summary>Reports a bounded failure without forwarding provider or business error details.</summary>
/// <param name="error">Classification for the coordinator.</param>
public sealed class RemoteFailure(RemoteError error) : Exception(error.ToString())
{
    /// <summary>Gets the safe disposition.</summary>
    public RemoteError Error { get; } = error;
}

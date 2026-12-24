using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Signals;

/// <summary>Reports an accepted ordinal or its later settlement without changing the original acceptance record.</summary>
/// <param name="RunId">Exact admitted run.</param>
/// <param name="Ordinal">Positive durable order within the run.</param>
/// <param name="AcceptedUtc">Database time of original acceptance.</param>
/// <param name="Disposition">Original ingress disposition on each replay, or verified application on settlement.</param>
public sealed record SignalReceipt(Guid RunId, long Ordinal, DateTimeOffset AcceptedUtc, string Disposition);

/// <summary>Protects one stable selection with a replaceable delivery claim.</summary>
/// <param name="ClaimId">Unique owner of this delivery.</param>
/// <param name="Generation">Increasing ownership generation for signal work.</param>
/// <param name="ExpiresUtc">Expiry according to the catalog clock.</param>
/// <param name="Request">Exact reserved fact with a fresh delivery identity.</param>
/// <param name="Selection">Historical service-free deployment and approval.</param>
public sealed record SignalReservation(Guid ClaimId, long Generation, DateTimeOffset ExpiresUtc,
    SignalRequest Request, ConfiguredSelection Selection);

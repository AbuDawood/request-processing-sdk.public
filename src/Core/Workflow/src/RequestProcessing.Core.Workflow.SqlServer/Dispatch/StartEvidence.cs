using System.Security.Cryptography;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

namespace RequestProcessing.Core.Workflow.SqlServer.Dispatch;

/// <summary>Links immutable start evidence to the winning admission without reviving a caller permission.</summary>
internal static class StartEvidence
{
    private static string Digest(object value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static string Origin(string admission, StartContext context) =>
        Digest(new
        {
            format = "workflow-start-context/1",
            admission,
            context
        });

    /// <summary>Captures the winner's trusted context alongside its admission in the same transaction.</summary>
    /// <param name="fact">Original admission proof, including the actor, command and deployment.</param>
    /// <param name="candidate">Prepared decision with the original submission origin.</param>
    /// <returns>A dispatch without a lease or authorization.</returns>
    internal static StartDispatch Create(AdmissionFact fact, AdmissionCandidate candidate)
    {
        var origin = candidate.Origin;
        var context = new StartContext(origin.Correlation, origin.Occurrence, origin.Cause,
            origin.Submitter.Tenant, candidate.Rule.Workload);
        return new()
        {
            ScopeId = fact.ScopeId,
            RunId = fact.RunId,
            Correlation = context.Correlation,
            Occurrence = context.Occurrence,
            Cause = context.Cause,
            Tenant = context.Tenant,
            Workload = context.Workload,
            EvidenceDigest = Origin(fact.EvidenceDigest, context)
        };
    }

    /// <summary>Verifies the preserved origin, authorization and any linked confirmation in that order.</summary>
    /// <param name="row">Locked dispatch and current ownership.</param>
    /// <param name="admission">Restored original admission and selection.</param>
    /// <param name="proof">Verified admission digest.</param>
    /// <param name="authorization">Original permission to send, when present.</param>
    /// <param name="confirmation">Observed checkpoint, when present.</param>
    /// <returns>The verified snapshot before acquiring or changing a lease.</returns>
    internal static StartClaim Restore(StartDispatch row, AdmissionRecord admission, string proof,
        StartDispatchFact? authorization, StartDispatchFact? confirmation)
    {
        var context = new StartContext(row.Correlation, row.Occurrence, row.Cause, row.Tenant, row.Workload);
        if (row.EvidenceDigest != Origin(proof, context))
        {
            throw new ReleaseFailure("corrupt-start");
        }
        var claim = new StartClaim(admission, context, row.ClaimId ?? Guid.Empty, row.Epoch, row.LeaseUntilUtc ?? default,
            authorization?.Reference);
        if (authorization != null && (authorization.Reference != claim.ProviderReference() ||
            authorization.Epoch > row.Epoch || authorization.FactDigest != Seal(row.EvidenceDigest, authorization)))
        {
            throw new ReleaseFailure("corrupt-start");
        }
        if (confirmation == null)
        {
            return claim;
        }
        if (authorization == null || confirmation.Reference != authorization.Reference || row.ClaimId != null ||
            confirmation.Epoch != row.Epoch || confirmation.Epoch < authorization.Epoch ||
            confirmation.FactDigest != Seal(authorization.FactDigest, confirmation))
        {
            throw new ReleaseFailure("corrupt-start");
        }
        var result = new StartConfirmation(confirmation.Reference, confirmation.State!, confirmation.VisitId!, confirmation.EvidenceDigest!);
        result.Verify(authorization.Reference);
        return claim with
        {
            Confirmation = result
        };
    }

    /// <summary>Seals a new fact with the dispatch digest or the preceding authorization digest.</summary>
    /// <param name="row">Current dispatch.</param>
    /// <param name="atUtc">Database clock at the write.</param>
    /// <param name="reference">Recomputed stable provider reference.</param>
    /// <param name="authorization">Prior authorization for a confirmation.</param>
    /// <param name="result">Verified visit for a confirmation.</param>
    /// <returns>One immutable fact ready to append under the live fence.</returns>
    internal static StartDispatchFact Fact(StartDispatch row, DateTimeOffset atUtc, string reference,
        StartDispatchFact? authorization, StartConfirmation? result)
    {
        var stage = result == null ? "authorized" : "confirmed";
        return new()
        {
            ScopeId = row.ScopeId,
            RunId = row.RunId,
            Stage = stage,
            Reference = reference,
            ClaimId = row.ClaimId!.Value,
            Epoch = row.Epoch,
            AtUtc = atUtc,
            State = result?.State,
            VisitId = result?.VisitId,
            EvidenceDigest = result?.EvidenceDigest,
            FactDigest = Seal(authorization?.FactDigest ?? row.EvidenceDigest, stage, reference,
                row.ClaimId.Value, row.Epoch, atUtc, result?.State, result?.VisitId, result?.EvidenceDigest)
        };
    }

    /// <summary>Recomputes a dispatch digest for an authorized evidence reader without replaying a start.</summary>
    /// <param name="previous">Original dispatch context or verified authorization digest.</param>
    /// <param name="fact">Persisted authorization or confirmation.</param>
    /// <returns>Digest expected for this link.</returns>
    internal static string Seal(string previous, StartDispatchFact fact) =>
        Seal(previous, fact.Stage, fact.Reference, fact.ClaimId, fact.Epoch, fact.AtUtc, fact.State, fact.VisitId, fact.EvidenceDigest);

    private static string Seal(string previous, string stage, string reference, Guid claim, long epoch,
        DateTimeOffset utc, string? state, string? visit, string? evidence) =>
        Digest(new
        {
            format = "workflow-start-fact/1",
            previous,
            stage,
            reference,
            claim,
            epoch,
            utc,
            state,
            visit,
            evidence
        });
}

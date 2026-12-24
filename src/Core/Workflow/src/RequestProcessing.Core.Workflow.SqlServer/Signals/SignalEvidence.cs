using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Releases;
using Inbox = RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.SignalInput;

namespace RequestProcessing.Core.Workflow.SqlServer.Signals;

/// <summary>Links each original receipt, reservation and applied checkpoint to its verified predecessor.</summary>
internal sealed partial class SqlSignalStore
{
    private static string Hash(object value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static string BindingDigest(string proof, byte[] specification, long ticks) =>
        Hash(new
        {
            format = "signal-binding/1",
            proof,
            specification,
            ticks
        });

    private static SignalWaitSpec RestoreWait(SignalWait binding, History history)
    {
        if (binding.EvidenceDigest != BindingDigest(history.Proof, binding.Specification, binding.ParkingTicks))
        {
            throw new ReleaseFailure("corrupt-signal");
        }
        var wait = JsonSerializer.Deserialize<SignalWaitSpec>(binding.Specification);
        if (wait == null || wait.Target.Run != binding.RunId || binding.ScopeId != SqlReleaseStore.Address(wait.Scope) ||
            !binding.Reference.SequenceEqual(Encode(wait.Reference)))
        {
            throw new ReleaseFailure("corrupt-signal");
        }
        if (history.Entry is { } plan)
        {
            wait.ValidateEntry(plan);
        }
        else
        {
            wait.Validate();
        }
        return wait;
    }

    private static string InputProof(SignalWait binding, long ordinal, string message, string actor,
        long revision, string digest, byte[] result, DateTimeOffset accepted, bool parked) =>
        Hash(new
        {
            format = "signal-input/1",
            binding.EvidenceDigest,
            ordinal,
            message,
            actor,
            revision,
            digest,
            result,
            accepted,
            parked
        });

    private static async Task CheckInputAsync(ReleaseCatalogDbContext db, SignalWait binding, Inbox input,
        SignalWaitSpec wait, CancellationToken token)
    {
        var message = await db.Set<SignalMessage>().FindAsync([input.ScopeId, input.Producer, input.MessageId], token);
        var parked = input.Disposition == "parked";
        if (message == null || message.RunId != input.RunId || message.Ordinal != input.Ordinal ||
            input.Producer != wait.Producer || !input.Operation.SequenceEqual(Encode(wait.Target.Operation)) ||
            input.ExpiresUtc != (parked ? input.AcceptedUtc.AddTicks(binding.ParkingTicks) : null) ||
            input.EvidenceDigest != InputProof(binding, input.Ordinal, input.MessageId, input.Actor,
                input.PermissionRevision, input.InputDigest, input.Result, input.AcceptedUtc, parked))
        {
            throw new ReleaseFailure("corrupt-signal");
        }
    }

    private static async Task<SignalWaitSpec> VerifyAsync(ReleaseCatalogDbContext db, Inbox input, History history,
        CancellationToken token)
    {
        var binding = await db.Set<SignalWait>().FindAsync([input.ScopeId, input.Reference], token)
            ?? throw new ReleaseFailure("corrupt-signal");
        var wait = RestoreWait(binding, history);
        await CheckInputAsync(db, binding, input, wait, token);
        return wait;
    }

    private static SignalFact Fact(Inbox input, string disposition, string visit, string state,
        DateTimeOffset at, SignalCheckpoint? checkpoint = null)
    {
        var bytes = checkpoint == null ? null : JsonSerializer.SerializeToUtf8Bytes(checkpoint);
        return new()
        {
            ScopeId = input.ScopeId,
            RunId = input.RunId,
            Ordinal = input.Ordinal,
            Stage = disposition == "reserved" ? "reserved" : "settled",
            Disposition = disposition,
            VisitId = visit,
            State = state,
            AtUtc = at,
            Checkpoint = bytes,
            EvidenceDigest = FactProof(input.EvidenceDigest, disposition, visit, state, at, bytes)
        };
    }

    private static string FactProof(string inputDigest, string disposition, string visit, string state, DateTimeOffset at, byte[]? bytes) =>
        Hash(new
        {
            format = "signal-fact/1",
            EvidenceDigest = inputDigest,
            disposition,
            visit,
            state,
            at,
            bytes
        });

    private static void CheckFact(SignalFact fact, Inbox input, string visit, string state) =>
        CheckFact(fact, input.EvidenceDigest, visit, state);

    /// <summary>Verifies a durable transition link without exposing the submitted business result.</summary>
    /// <param name="fact">Persisted reservation or application decision.</param>
    /// <param name="inputDigest">Original accepted input evidence.</param>
    /// <param name="visit">Expected predecessor visit.</param>
    /// <param name="state">Expected predecessor node.</param>
    internal static void CheckFact(SignalFact fact, string inputDigest, string visit, string state)
    {
        if (fact.VisitId != visit || fact.State != state || fact.EvidenceDigest !=
            FactProof(inputDigest, fact.Disposition, visit, state, fact.AtUtc, fact.Checkpoint))
        {
            throw new ReleaseFailure("corrupt-signal");
        }
    }

    /// <summary>Verifies the latest applied evidence under the run transaction.</summary>
    /// <param name="db">Guarded catalog.</param>
    /// <param name="work">Locked input progress.</param>
    /// <param name="history">Verified original dispatch.</param>
    /// <param name="token">Cancels the read.</param>
    /// <returns>The last verified transition or null before the first one.</returns>
    internal static async Task<SignalCheckpoint?> LatestAsync(ReleaseCatalogDbContext db, SignalWork work, History history,
        CancellationToken token)
    {
        var facts = db.Set<SignalFact>();
        var applied = await facts.Where(x => x.ScopeId == work.ScopeId && x.RunId == work.RunId &&
            x.Stage == "settled" && x.Disposition == "applied").OrderByDescending(x => x.Ordinal).FirstOrDefaultAsync(token);
        if (applied == null)
        {
            return null;
        }
        if (applied.Ordinal > work.SettledOrdinal || history.Start.Confirmation == null)
        {
            throw new ReleaseFailure("corrupt-signal");
        }
        var input = await db.Set<Inbox>().FindAsync([work.ScopeId, work.RunId, applied.Ordinal], token)
            ?? throw new ReleaseFailure("corrupt-signal");
        var wait = await VerifyAsync(db, input, history, token);
        var reserved = await facts.FindAsync([work.ScopeId, work.RunId, applied.Ordinal, "reserved"], token)
            ?? throw new ReleaseFailure("corrupt-signal");
        CheckFact(reserved, input, applied.VisitId, applied.State);
        CheckFact(applied, input, applied.VisitId, applied.State);
        var checkpoint = JsonSerializer.Deserialize<SignalCheckpoint>(applied.Checkpoint!)
            ?? throw new ReleaseFailure("corrupt-signal");
        checkpoint.Verify(Request(history, input, wait, reserved, Guid.Empty));
        return checkpoint;
    }

    private static SignalRequest Request(History history, Inbox input, SignalWaitSpec wait, SignalFact reserved, Guid id) =>
        new(input.RunId, history.Start.Reference!, history.Start.Admission.Selection.Metadata.Deployment, input.Ordinal,
            reserved.VisitId, reserved.State, wait.Signal, wait.Target.Operation, wait.Correlation, input.MessageId, id, input.InputDigest)
        {
            Origin = PlacementOrigin.From(history.Start),
            StartOccurrence = history.Start.Context.Occurrence
        };
}

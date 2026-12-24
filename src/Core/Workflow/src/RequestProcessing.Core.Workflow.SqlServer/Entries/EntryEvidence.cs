using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Releases;
using Delivery = RequestProcessing.Core.Workflow.Signals.SignalInput;
using History = RequestProcessing.Core.Workflow.SqlServer.Signals.SqlSignalStore.History;

namespace RequestProcessing.Core.Workflow.SqlServer.Entries;

/// <summary>Derives one entry request and checks its protected intent and immutable authorization.</summary>
internal static class EntryEvidence
{
    private static string Hash(object value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    /// <summary>Recreates the protected owner and result binding from the confirmed initial occurrence.</summary>
    /// <param name="history">Checked deployment and original dispatch.</param>
    /// <param name="digest">Canonical argument digest independent of the operation identity.</param>
    /// <returns>The unique association for this initial visit.</returns>
    internal static SignalWaitSpec Wait(History history, string digest)
    {
        var plan = history.Entry ?? throw new ReleaseFailure("deployment-mismatch");
        var start = history.Start;
        var admission = start.Admission;
        var visit = start.Confirmation ?? throw new ReleaseFailure("entry-unconfirmed");
        var descriptor = plan.Descriptor;
        var owner = descriptor.Evidence.Authority.Id;
        if (owner != admission.Identity.Owner || visit.State != plan.RequestState)
        {
            throw new ReleaseFailure("admission-forbidden");
        }
        var scope = admission.Identity.Scope;
        var run = admission.Receipt.RunId;
        var operation = LocalEntryIntent.OperationId(scope, run, visit.VisitId, plan.RequestState, descriptor);
        var key = LocalEntryIntent.OwnerKey(operation, descriptor);
        var reference = Hash(new
        {
            format = "entry-reply/1",
            operation
        });
        var schema = descriptor.Contract.Outcomes[plan.Outcome];
        var cause = plan.IsCommand ? plan.Profile.CommandId(operation, start.Context.Occurrence) : start.Context.Occurrence;
        return new(reference, scope, start.Context.Tenant, owner, descriptor.Evidence.Producer.Id,
            new(run, visit.VisitId, operation, key, digest, admission.Binding.Placement, descriptor.Contract.Reference,
                descriptor.Evidence.Authority.Version),
            plan.Outcome, new(schema.Id, schema.Version, schema.Digest), start.Context.Correlation, cause.ToString("N"));
    }

    /// <summary>Binds the immutable input and original visit to the independently protected wait.</summary>
    /// <param name="history">Verified original execution.</param>
    /// <param name="binding">Protected result association.</param>
    /// <param name="intent">Original typed request and key.</param>
    /// <param name="registered">Database registration time.</param>
    /// <returns>Digest excluding subsequent lease changes.</returns>
    internal static string Seal(History history, SignalWait binding, LocalEntryIntent intent, DateTimeOffset registered) =>
        Hash(new
        {
            format = "entry-work/1",
            history.Proof,
            history.Start.Confirmation,
            history.Start.Admission.Selection.Guard,
            binding.EvidenceDigest,
            descriptor = history.Entry!.Descriptor.Reference,
            intent.Wait,
            registered
        });

    /// <summary>Restores a protected intent and refuses changes to its input, deployment or association.</summary>
    /// <param name="db">Caller-owned transaction.</param>
    /// <param name="history">Original admission and confirmed request.</param>
    /// <param name="work">Stored operation and ownership.</param>
    /// <param name="token">Cancels pending reads.</param>
    /// <returns>The detached original argument and verified wait.</returns>
    internal static async Task<LocalEntryIntent> RestoreAsync(ReleaseCatalogDbContext db, History history, EntryWork work,
        CancellationToken token)
    {
        var wait = Wait(history, work.InputDigest);
        var intent = new LocalEntryIntent(wait, work.Input);
        var binding = await db.Set<SignalWait>().FindAsync([work.ScopeId, work.Reference], token);
        if (binding == null || binding.RunId != work.RunId || work.Operation != intent.Operation || work.OwnerKey != intent.Key ||
            !binding.Specification.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(wait)) ||
            work.GroupId != wait.Target.Placement.GroupId || work.Generation != wait.Target.Placement.Generation ||
            work.ConfigurationDigest != history.Start.Admission.Selection.Guard.Digest ||
            work.BindingDigest != history.Entry!.Descriptor.Reference.Digest ||
            work.EvidenceDigest != Seal(history, binding, intent, work.RegisteredUtc))
        {
            throw new ReleaseFailure("corrupt-entry");
        }
        return intent;
    }

    /// <summary>Ensures only a result from the authorized original request can enter or consume the ordered inbox.</summary>
    /// <param name="db">Guarded receipt or delivery transaction.</param>
    /// <param name="history">Verified admission and initial visit.</param>
    /// <param name="wait">Actual authenticated binding.</param>
    /// <param name="token">Cancels pending verification.</param>
    /// <param name="incoming">Authenticated evidence required on submission, absent during inbox recovery.</param>
    /// <returns>First acceptance deadline for this operation, or null on an ordinary signal.</returns>
    internal static async Task<DateTimeOffset?> CheckResultAsync(ReleaseCatalogDbContext db, History history, SignalWaitSpec wait,
        CancellationToken token, Delivery? incoming = null)
    {
        if (incoming != null && (incoming.EntryBinding != history.Entry?.Descriptor.Reference ||
            incoming.CommandAttemptId.HasValue != (history.Entry?.IsCommand == true)))
        {
            throw new ReleaseFailure("admission-forbidden");
        }
        if (history.Entry is not { } plan)
        {
            wait.Validate();
            return null;
        }
        var scope = SqlReleaseStore.Address(wait.Scope);
        var work = incoming == null
            ? await db.Set<EntryWork>().FindAsync([scope, wait.Target.Run], token)
            : await SqlEntryStore.LockAsync(db, scope, wait.Target.Run, token);
        if (wait.Signal != plan.Outcome || work == null ||
            (await RestoreAsync(db, history, work, token)).Wait != wait ||
            await AuthorizationAsync(db, work, history, token) is not { } authorization ||
            incoming != null && plan.IsCommand && (incoming.CommandAttemptId != authorization.AttemptId ||
                !incoming.MatchesCommand(plan.Profile, history.Start.Context.Occurrence, authorization.AttemptId)))
        {
            throw new ReleaseFailure("admission-forbidden");
        }
        return authorization.DeadlineUtc;
    }

    /// <summary>Creates one append-only boundary for a particular claim and SQL timestamp.</summary>
    /// <param name="work">Original operation.</param>
    /// <param name="stage">Claim, authorization or probe.</param>
    /// <param name="epoch">Current ownership generation.</param>
    /// <param name="id">Exact claim identity.</param>
    /// <param name="now">Database clock.</param>
    /// <param name="sequence">Global probe number or zero.</param>
    /// <returns>The immutable fact to commit under the lease fence.</returns>
    internal static EntryFact Fact(EntryWork work, string stage, long epoch, Guid id, DateTimeOffset now, int sequence = 0) =>
        new()
        {
            ScopeId = work.ScopeId,
            RunId = work.RunId,
            Stage = stage,
            Epoch = epoch,
            ClaimId = id,
            AtUtc = now,
            Sequence = sequence,
            FactDigest = Hash(new
            {
                format = "entry-fact/1",
                work.EvidenceDigest,
                stage,
                epoch,
                id,
                now,
                sequence
            })
        };

    /// <summary>Checks a stored decision against its immutable operation and generation.</summary>
    /// <param name="work">Operation carrying the latest epoch.</param>
    /// <param name="fact">Original decision.</param>
    internal static void Check(EntryWork work, EntryFact fact)
    {
        if (fact.Epoch > work.Epoch || fact.AtUtc < work.RegisteredUtc ||
            fact.FactDigest != Fact(work, fact.Stage, fact.Epoch, fact.ClaimId, fact.AtUtc, fact.Sequence).FactDigest)
        {
            throw new ReleaseFailure("corrupt-entry");
        }
    }

    /// <summary>Verifies the unique send authorization independently of any later lease takeover.</summary>
    /// <param name="db">Guarded transaction.</param>
    /// <param name="work">Original intent and current epoch.</param>
    /// <param name="history">Checked historical profile and original expiry limit.</param>
    /// <param name="token">Cancels the read.</param>
    /// <returns>The original send identity and deadline, or null when no send was authorized.</returns>
    internal static async Task<EntryAuthorization?> AuthorizationAsync(ReleaseCatalogDbContext db, EntryWork work,
        History history, CancellationToken token)
    {
        var facts = db.Set<EntryFact>();
        var fact = await facts.SingleOrDefaultAsync(x => x.ScopeId == work.ScopeId && x.RunId == work.RunId &&
            x.Stage == "authorized", token);
        if (fact == null)
        {
            return null;
        }
        Check(work, fact);
        var claim = await facts.FindAsync([work.ScopeId, work.RunId, fact.Epoch, "claimed", 0], token);
        if (claim == null || claim.ClaimId != fact.ClaimId || claim.AtUtc > fact.AtUtc)
        {
            throw new ReleaseFailure("corrupt-entry");
        }
        Check(work, claim);
        return new(fact.ClaimId, fact.AtUtc, fact.AtUtc.AddSeconds(history.Entry!.Descriptor.Limits.ExpirySeconds));
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Events;
using RequestProcessing.Core.Workflow.SqlServer.Events;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Dispatch;
using RequestProcessing.Core.Workflow.SqlServer.Timers;

namespace RequestProcessing.Core.Workflow.SqlServer.Admissions;

/// <summary>Owns admission and receipt recovery in the validated catalog's serializable unit of work.</summary>
/// <param name="registration">Checked SQL allocation shared with activation.</param>
/// <param name="clock">Trusted source of original acceptance times.</param>
internal sealed class SqlCaseAdmissionStore(ReleaseCatalogRegistration registration, TimeProvider clock)
    : ICaseAdmissionStore, IAdmissionReader
{
    private sealed record Snapshot(AdmissionAuthority Grant, CaseBinding? Row, WorkflowCase Root, AdmissionReceipt? Receipt);

    private static byte[] Encode(string key)
    {
        var bytes = Encoding.UTF8.GetBytes(key);
        return [(byte)bytes.Length, .. bytes];
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static ReleaseFailure Corrupt() => new("corrupt-admission");

    private static string Evidence(CaseBinding binding, PurposeAdmission purpose, string actor, string producer,
        byte[] key, long permission, long rule, long lifecycle, long membership) =>
        Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "workflow-admission/1",
            binding.ScopeId,
            binding.CaseId,
            binding.Owner,
            binding.SubjectNamespace,
            binding.Subject,
            binding.GroupId,
            binding.Generation,
            binding.PolicyRevision,
            purpose.RunId,
            purpose.Purpose,
            purpose.RouteId,
            purpose.Activation,
            purpose.ConfigurationDigest,
            purpose.InputDigest,
            purpose.AcceptedUtc,
            actor,
            producer,
            key,
            permission,
            rule,
            lifecycle,
            membership
        }));

    /// <summary>Resolves both indexes before selection and commits only a verified equivalent alias if necessary.</summary>
    /// <param name="access">Host permission for this scope.</param>
    /// <param name="command">Original submission.</param>
    /// <param name="cancellationToken">Cancels uncommitted work.</param>
    /// <returns>Current binding and any equivalent prior receipt.</returns>
    public Task<AdmissionLookup> LookupAsync(AdmissionAccess access, AdmissionCommand command, CancellationToken cancellationToken) =>
        registration.ExecuteGuardedAsync(async db =>
        {
            var state = await InspectAsync(db, access, command, cancellationToken);
            return new AdmissionLookup(state.Root.Binding, state.Receipt);
        }, cancellationToken);

    private static async Task<CaseBinding?> CaseAsync(ReleaseCatalogDbContext db, CaseIdentity identity, CancellationToken token)
    {
        var scope = SqlReleaseStore.Address(identity.Scope);
        var subject = Encode(identity.Subject);
        var space = identity.SubjectNamespace ?? "";
        return await db.Set<CaseBinding>().AsNoTracking().SingleOrDefaultAsync(x => x.ScopeId == scope &&
            x.Owner == identity.Owner && x.SubjectNamespace == space && x.Subject == subject, token);
    }

    private async Task<AdmissionRecord?> PurposeAsync(ReleaseCatalogDbContext db, CaseBinding? binding,
        ReleaseScope scope, string purpose, CancellationToken token)
    {
        if (binding == null)
        {
            return null;
        }
        var row = await db.Set<PurposeAdmission>().AsNoTracking().SingleOrDefaultAsync(x =>
            x.ScopeId == binding.ScopeId && x.CaseId == binding.CaseId && x.Purpose == purpose, token);
        return row == null ? null : await RestoreAsync(db, scope, binding, row, token, registration.LocalEntry, registration.Timed);
    }

    private async Task<Snapshot> InspectAsync(ReleaseCatalogDbContext db, AdmissionAccess access,
        AdmissionCommand command, CancellationToken token)
    {
        var grant = await AdmissionGuards.AuthorizeAsync(db, access, token);
        if (registration.Timed is { } timed && (grant.Owner != timed.Owner || grant.Producer != timed.Producer))
        {
            throw new ReleaseFailure("admission-forbidden");
        }
        var key = Encode(command.Key);
        var association = await db.Set<CommandReceipt>().FindAsync([grant.ScopeId, access.Producer, key], token);
        var row = await CaseAsync(db, command.Identity, token);
        var evidence = await PurposeAsync(db, row, access.Scope, command.Purpose, token);
        if (row != null && evidence == null)
        {
            // A purpose added later must inherit a binding attested by an existing admission.
            var prior = await db.Set<PurposeAdmission>().AsNoTracking().Where(x =>
                x.ScopeId == row.ScopeId && x.CaseId == row.CaseId).OrderBy(x => x.Purpose).FirstOrDefaultAsync(token)
                ?? throw Corrupt();
            await RestoreAsync(db, access.Scope, row, prior, token, registration.LocalEntry, registration.Timed);
        }
        var root = new WorkflowCase(command, row == null ? null : Binding(row), evidence);
        var receipt = root.Recover(association?.RunId);
        if (receipt != null && association == null)
        {
            db.Add(Command(grant, key, receipt.RunId));
            await db.SaveChangesAsync(token);
        }
        return new(grant, row, root, receipt);
    }

    private static PlacementDecision Binding(CaseBinding row) => new(new(row.GroupId, row.Generation), row.PolicyRevision);

    private static CommandReceipt Command(AdmissionAuthority grant, byte[] key, Guid runId) =>
        new()
        {
            ScopeId = grant.ScopeId,
            Producer = grant.Producer,
            CommandKey = key,
            RunId = runId
        };

    private static void ValidateTimedInput(byte[] bytes, DateTimeOffset acceptedUtc)
    {
        try
        {
            var start = WorkflowDataCodec.Decode(bytes, TimedReviewStart.Contract).Read();
            if (string.IsNullOrWhiteSpace(start.Subject) || string.IsNullOrWhiteSpace(start.Requester) ||
                start.Revision <= 0 || start.RoundStartedAt == default || start.RoundStartedAt > acceptedUtc)
            {
                throw new ReleaseFailure("invalid-timed-start");
            }
        }
        catch (WorkflowDataException)
        {
            throw new ReleaseFailure("invalid-timed-start");
        }
    }

    /// <summary>Guards activation and logical placement through one local acceptance commit.</summary>
    /// <param name="access">Authorized producer and actor.</param>
    /// <param name="command">Original request including the canonical start data.</param>
    /// <param name="candidate">Exact preflight decisions to protect.</param>
    /// <param name="cancellationToken">Cancels before commit.</param>
    /// <returns>The winning receipt after commit, including a concurrent equivalent winner.</returns>
    public Task<AdmissionReceipt> CommitAsync(AdmissionAccess access, AdmissionCommand command,
        AdmissionCandidate candidate, CancellationToken cancellationToken) =>
        registration.ExecuteGuardedAsync(async db =>
        {
            var state = await InspectAsync(db, access, command, cancellationToken);
            if (state.Receipt != null)
            {
                return state.Receipt;
            }
            await AdmissionGuards.CheckAsync(db, state.Grant, command, candidate, state.Root.Binding,
                cancellationToken, registration.LocalEntry, registration.Timed);
            var timed = candidate.Selection.Metadata.IsTimed;
            var acceptedUtc = timed
                ? await db.Database.SqlQuery<DateTimeOffset>(
                    $"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(cancellationToken)
                : clock.GetUtcNow().ToUniversalTime();
            if (timed)
            {
                ValidateTimedInput(command.Input(), acceptedUtc);
            }
            var admission = state.Root.Admit(candidate, Guid.NewGuid(), acceptedUtc);
            var binding = state.Row ?? new CaseBinding
            {
                CaseId = Guid.NewGuid(),
                ScopeId = state.Grant.ScopeId,
                Owner = access.Owner,
                SubjectNamespace = command.Identity.SubjectNamespace ?? "",
                Subject = Encode(command.Identity.Subject),
                GroupId = admission.Binding.Placement.GroupId,
                Generation = admission.Binding.Placement.Generation,
                PolicyRevision = admission.Binding.PolicyRevision
            };
            if (state.Row == null)
            {
                db.Add(binding);
            }
            if (candidate.Origin.Submitter != access)
            {
                throw new ReleaseFailure("admission-forbidden");
            }
            var fact = Append(db, binding, admission, state.Grant, command);
            await db.SaveChangesAsync(cancellationToken);
            db.Add(new PendingStart
            {
                ScopeId = binding.ScopeId,
                RunId = admission.Receipt.RunId,
                GroupId = binding.GroupId,
                Generation = binding.Generation
            });
            var start = StartEvidence.Create(fact, candidate);
            db.Add(start);
            await SqlWorkflowEvents.PublishAsync(db, registration.Events, admission, start.Tenant, start.Correlation,
                start.Occurrence, admission.Receipt.AcceptedUtc, static (run, release) => new RunAdmittedV1(run, release),
                cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return admission.Receipt;
        }, cancellationToken);

    private static AdmissionFact Append(ReleaseCatalogDbContext db, CaseBinding binding, AdmissionRecord admission,
        AdmissionAuthority grant, AdmissionCommand command)
    {
        var input = command.Input();
        var route = admission.Selection.Metadata.Manifest.Route;
        var purpose = new PurposeAdmission
        {
            RunId = admission.Receipt.RunId,
            ScopeId = binding.ScopeId,
            CaseId = binding.CaseId,
            Purpose = command.Purpose,
            GroupId = binding.GroupId,
            Generation = binding.Generation,
            RouteId = SqlRouteSelectionStore.Address(route),
            Activation = admission.Selection.Guard.Selection.Generation,
            ConfigurationDigest = admission.Selection.Guard.Digest,
            AcceptedUtc = admission.Receipt.AcceptedUtc,
            Input = input,
            InputDigest = Hash(input)
        };
        var key = Encode(command.Key);
        db.Add(purpose);
        db.Add(Command(grant, key, purpose.RunId));
        var fact = new AdmissionFact
        {
            ScopeId = binding.ScopeId,
            RunId = purpose.RunId,
            Actor = grant.Actor,
            Producer = grant.Producer,
            CommandKey = key,
            PermissionRevision = grant.PermissionRevision,
            RuleRevision = grant.RuleRevision,
            GroupRevision = admission.Eligibility.GroupRevision,
            MembershipRevision = admission.Eligibility.MembershipRevision,
            EvidenceDigest = Evidence(binding, purpose, grant.Actor, grant.Producer, key, grant.PermissionRevision,
                grant.RuleRevision, admission.Eligibility.GroupRevision, admission.Eligibility.MembershipRevision)
        };
        db.Add(fact);
        return fact;
    }

    /// <summary>Reads the exact admitted purpose independently of current placement or route policy.</summary>
    /// <param name="access">Host grant to verify before lookup.</param>
    /// <param name="identity">Stable case key.</param>
    /// <param name="purpose">Requested purpose.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Original admission or null for an absent purpose.</returns>
    public Task<AdmissionRecord?> FindAsync(AdmissionAccess access, CaseIdentity identity, string purpose, CancellationToken cancellationToken) =>
        registration.ExecuteGuardedAsync(async db =>
        {
            await AdmissionGuards.AuthorizeAsync(db, access, cancellationToken);
            var binding = await CaseAsync(db, identity, cancellationToken);
            return await PurposeAsync(db, binding, access.Scope, purpose, cancellationToken);
        }, cancellationToken);

    /// <summary>Uses the public run index and verifies the scoped owner before returning any evidence.</summary>
    /// <param name="access">Operational permission for the public run.</param>
    /// <param name="runId">Run to locate.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Original admission or null if outside the authorized set.</returns>
    public Task<AdmissionRecord?> FindAsync(AdmissionAccess access, Guid runId, CancellationToken cancellationToken) =>
        registration.ExecuteGuardedAsync<AdmissionRecord?>(async db =>
        {
            var grant = await AdmissionGuards.AuthorizeAsync(db, access, cancellationToken);
            var row = await db.Set<PurposeAdmission>().AsNoTracking().SingleOrDefaultAsync(x =>
                x.ScopeId == grant.ScopeId && x.RunId == runId, cancellationToken);
            if (row == null)
            {
                return null;
            }
            var binding = await db.Set<CaseBinding>().FindAsync([row.CaseId], cancellationToken) ?? throw Corrupt();
            return binding.Owner != grant.Owner ? null :
                await RestoreAsync(db, access.Scope, binding, row, cancellationToken, registration.LocalEntry, registration.Timed);
        }, cancellationToken);

    /// <summary>Restores immutable evidence on the same guarded transaction as a trusted worker's claim.</summary>
    /// <param name="db">Open serializable catalog transaction.</param>
    /// <param name="scope">Trusted worker scope.</param>
    /// <param name="intent">Dispatch row locked by the store in this scope.</param>
    /// <param name="token">Cancels pending reads.</param>
    /// <param name="localEntry">Exact service-bearing installation, absent for ordinary workers.</param>
    /// <param name="timed">Trusted installation used to verify timed admission evidence.</param>
    /// <returns>Checked admission, original input bytes and matching audit digest.</returns>
    internal static async Task<(AdmissionRecord Admission, byte[] Input, string Digest)> RestoreStartAsync(
        ReleaseCatalogDbContext db, ReleaseScope scope, StartDispatch intent, CancellationToken token,
        LocalEntryProfile? localEntry = null, VerifiedTimedPlan? timed = null)
    {
        var row = await db.Set<PurposeAdmission>().AsNoTracking().SingleOrDefaultAsync(x =>
            x.ScopeId == intent.ScopeId && x.RunId == intent.RunId, token) ?? throw Corrupt();
        var binding = await db.Set<CaseBinding>().FindAsync([row.CaseId], token) ?? throw Corrupt();
        var admission = await RestoreAsync(db, scope, binding, row, token, localEntry, timed);
        var fact = await db.Set<AdmissionFact>().FindAsync([intent.ScopeId, intent.RunId], token) ?? throw Corrupt();
        return (admission, row.Input, fact.EvidenceDigest);
    }

    private static async Task<AdmissionRecord> RestoreAsync(ReleaseCatalogDbContext db, ReleaseScope scope,
        CaseBinding binding, PurposeAdmission row, CancellationToken token, LocalEntryProfile? localEntry,
        VerifiedTimedPlan? timed)
    {
        var fact = await db.Set<AdmissionFact>().FindAsync([row.ScopeId, row.RunId], token) ?? throw Corrupt();
        var intent = await db.Set<PendingStart>().FindAsync([row.ScopeId, row.RunId], token) ?? throw Corrupt();
        var command = await db.Set<CommandReceipt>().FindAsync([row.ScopeId, fact.Producer, fact.CommandKey], token);
        if (command?.RunId != row.RunId || intent.GroupId != binding.GroupId || intent.Generation != binding.Generation ||
            binding.ScopeId != row.ScopeId || row.GroupId != binding.GroupId || row.Generation != binding.Generation ||
            row.Input.Length == 0 || Hash(row.Input) != row.InputDigest ||
            Evidence(binding, row, fact.Actor, fact.Producer, fact.CommandKey, fact.PermissionRevision,
                fact.RuleRevision, fact.GroupRevision, fact.MembershipRevision) != fact.EvidenceDigest)
        {
            throw Corrupt();
        }
        var parts = row.RouteId.Split('/');
        if (parts.Length != 3 || parts[1] != row.Purpose || binding.Subject.Length < 2 ||
            binding.Subject[0] != binding.Subject.Length - 1)
        {
            throw Corrupt();
        }
        var identity = new CaseIdentity(scope, binding.Owner, new UTF8Encoding(false, true).GetString(binding.Subject.AsSpan(1)),
            binding.SubjectNamespace.Length == 0 ? null : binding.SubjectNamespace);
        var route = new ReleaseRouteKey(scope, parts[0], parts[1], parts[2]);
        var selected = await SqlRouteSelectionStore.GuardAsync(db, route, row.Activation, null, token, localEntry, timed);
        if (selected.Guard.Digest != row.ConfigurationDigest ||
            (selected.Metadata.IsTimed
                ? binding.Owner != timed?.Owner || fact.Producer != timed?.Producer
                : selected.Metadata.Manifest.Slots.Count != 0 && binding.Owner != localEntry?.Descriptor.Evidence.Authority.Id))
        {
            throw Corrupt();
        }
        if (selected.Metadata.IsTimed)
        {
            ValidateTimedInput(row.Input, row.AcceptedUtc);
        }
        return new(identity, row.Purpose, new(row.RunId, row.AcceptedUtc), Binding(binding), selected,
            new(fact.GroupRevision, fact.MembershipRevision), fact.RuleRevision, row.Input);
    }
}

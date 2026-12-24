using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.SqlServer.Admissions;
using RequestProcessing.Core.Workflow.SqlServer.Controls;
using RequestProcessing.Core.Workflow.SqlServer.Dispatch;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Placement;
using RequestProcessing.Core.Workflow.SqlServer.Releases;

namespace RequestProcessing.Core.Workflow.SqlServer.Timers;

/// <summary>Identifies the parties and trusted clock of an owner-admitted review.</summary>
/// <param name="Subject">Opaque subject excluded from self-review.</param>
/// <param name="Requester">Opaque principal requesting the review.</param>
/// <param name="Revision">Authoritative owner revision at intake.</param>
/// <param name="RoundStartedAt">Original round anchor, independent of worker startup.</param>
public sealed record TimedReviewStart(string Subject, string Requester, long Revision, DateTimeOffset RoundStartedAt)
{
    /// <summary>Encodes the original owner evidence using the SDK start contract.</summary>
    public static WorkflowDataContract<TimedReviewStart> Contract
    {
        get;
    } = new("review.start", 1, WorkflowDataRole.Start,
        [new("subject", WorkflowFieldType.String, Minimum: 1, Maximum: 128),
         new("requester", WorkflowFieldType.String, Minimum: 1, Maximum: 128),
         new("revision", WorkflowFieldType.Integer, Minimum: 1),
         new("started", WorkflowFieldType.String, Minimum: 33, Maximum: 33)],
        value => new Dictionary<string, object?>
        {
            ["subject"] = value.Subject,
            ["requester"] = value.Requester,
            ["revision"] = value.Revision,
            ["started"] = value.RoundStartedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
        }, values => new((string)values["subject"]!, (string)values["requester"]!, (long)values["revision"]!,
            DateTimeOffset.ParseExact((string)values["started"]!, "O", CultureInfo.InvariantCulture)));
}

/// <summary>Identifies the original order and current disposition of an accepted input.</summary>
/// <param name="Ordinal">Per-run input position. This is distinct from a native visit.</param>
/// <param name="Status">Received until a decision is confirmed, then its final disposition.</param>
/// <param name="AcceptedUtc">Immutable acceptance time from the database clock.</param>
public sealed record TaskInputReceipt(long Ordinal, string Status, DateTimeOffset AcceptedUtc);

/// <summary>Describes one committed request to a scripted host. Execution requires host authorization.</summary>
/// <param name="Operation">Stable request identity used for deduplication.</param>
/// <param name="Slot">Capability to satisfy.</param>
/// <param name="VisitId">Occurrence that produced the request.</param>
/// <param name="Activation">Task activation to which it belongs.</param>
/// <param name="Revision">Expected owner or assignment revision.</param>
/// <param name="Ordinal">Input that created the request. Zero denotes start.</param>
public sealed record TimedRequest(string Operation, string Slot, string VisitId, int Activation, long Revision, long Ordinal);

/// <summary>Coordinates a checked timed installation on one SQL catalog and one native provider.</summary>
public sealed partial class SqlTimedWorkflow : IPlacementProvider
{
    private readonly ReleaseCatalogRegistration registration;
    private readonly ISignalProvider provider;
    private readonly VerifiedTimedPlan plan;
    private readonly TimedTaskFlow flow;
    private readonly StartWorker worker;
    private readonly string scope;

    /// <summary>Requires an installed release and the exact execution binding at both stores.</summary>
    /// <param name="registration">Catalog with the timed deployment and placement installed.</param>
    /// <param name="provider">Native executor on the same installation.</param>
    public SqlTimedWorkflow(ReleaseCatalogRegistration registration, ISignalProvider provider)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(provider);
        this.registration = registration;
        this.provider = provider;
        plan = registration.Timed ?? throw new ReleaseFailure("unsupported-reader");
        Binding = registration.Binding ?? throw new ReleaseFailure("placement-mismatch");
        worker = Binding.Installation.Worker;
        scope = SqlReleaseStore.Address(worker.Scope);
        if (provider is not IPlacementProvider native || native.Binding?.Installation != Binding.Installation ||
            plan.Deployment != worker.Deployment || worker.Lease <= TimeSpan.Zero || worker.Lease > TimeSpan.FromHours(1))
        {
            throw new ReleaseFailure("deployment-mismatch");
        }
        Binding.Demand(worker, true);
        native.Binding.Demand(worker, true);
        flow = new TimedTaskFlow(plan.Task);
    }

    /// <summary>Gets the authorized execution role, including the installed scope and workload.</summary>
    public PlacementBinding Binding
    {
        get;
    }

    /// <summary>Creates the scheduler rows inside initial confirmation, before the final dispatch fence.</summary>
    /// <param name="db">Existing confirmation transaction.</param>
    /// <param name="plan">Checked original release.</param>
    /// <param name="claim">Original admission and witnessed reference.</param>
    /// <param name="confirmation">Verified committed native start.</param>
    /// <param name="now">Database time of confirmation.</param>
    internal static void Bootstrap(ReleaseCatalogDbContext db, VerifiedTimedPlan plan, StartClaim claim,
        StartConfirmation confirmation, DateTimeOffset now)
    {
        var admitted = claim.Admission;
        var input = admitted.ReadInput(TimedReviewStart.Contract).Read();
        if (input.RoundStartedAt > now || claim.Reference != confirmation.Reference ||
            admitted.Selection.Metadata.Deployment != plan.Deployment)
        {
            throw new ReleaseFailure("invalid-timed-start");
        }
        var state = new TimedTaskFlow(plan.Task).Start(admitted.Receipt.RunId, confirmation.Reference, confirmation,
            input.Subject, input.Requester, input.Revision, input.RoundStartedAt);
        var snapshot = JsonSerializer.SerializeToUtf8Bytes(state);
        var run = new TimedRun
        {
            ScopeId = SqlReleaseStore.Address(admitted.Identity.Scope),
            RunId = state.RunId,
            GroupId = admitted.Binding.Placement.GroupId,
            Generation = admitted.Binding.Placement.Generation,
            ConfigurationDigest = admitted.Selection.Metadata.Digest,
            Snapshot = snapshot,
            SnapshotDigest = Hash(snapshot)
        };
        db.Add(run);
        Register(db, plan, run, state);
        if (state.Pending is { } pending)
        {
            AddIntent(db, run, pending, 0, now);
        }
    }

    /// <summary>Accepts an authenticated fact or interaction without granting authority from its body.</summary>
    /// <param name="runId">Public run in the installed scope.</param>
    /// <param name="producer">Producer resolved independently by the trusted host.</param>
    /// <param name="input">Host evidence with a stable message identifier.</param>
    /// <param name="cancellationToken">Cancels pending work before commit.</param>
    /// <returns>The original receipt on redelivery, including its final disposition if available.</returns>
    public Task<TaskInputReceipt> AcceptAsync(Guid runId, CapabilityRef producer, TimedTaskInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (producer is null || input.Producer != producer || input.Id is not { Length: > 0 and <= 128 } ||
            string.IsNullOrWhiteSpace(input.Id) || string.IsNullOrWhiteSpace(input.Name) || string.IsNullOrWhiteSpace(input.VisitId) ||
            plan.Task.Timers.ContainsKey(input.Name))
        {
            throw new ReleaseFailure("invalid-task-source");
        }
        var body = JsonSerializer.SerializeToUtf8Bytes(input);
        if (body.Length > 65536)
        {
            throw new ReleaseFailure("input-too-large");
        }
        // Use the exact detached evidence for the whole transaction, including internal retries.
        var key = MessageKey(input);
        return registration.ExecuteGuardedAsync(async db =>
        {
            var (run, _, _) = await OpenRunAsync(db, runId, cancellationToken);
            var existing = await db.Set<TimedInput>().SingleOrDefaultAsync(x =>
                x.ScopeId == scope && x.RunId == runId && x.InputKey == key, cancellationToken);
            if (existing != null)
            {
                if (!existing.Body.AsSpan().SequenceEqual(body) || existing.InputDigest != Hash(body) || existing.Timer)
                {
                    throw new ReleaseFailure("input-conflict");
                }
                return Receipt(existing);
            }
            // Previously admitted input keeps its receipt. A fresh click must never queue behind a hold.
            if (input.Name == "reserved" &&
                await SqlRunControls.GateAsync(db, scope, runId, cancellationToken) is { Stage: not "enabled" })
            {
                throw new ReleaseFailure("control-held");
            }
            await SqlReleaseAuthoring.DemandAvailableAsync(db, scope, worker.Deployment.Target, cancellationToken, admitted: true);
            var row = Append(db, run, key, body, false, await NowAsync(db, cancellationToken));
            await db.SaveChangesAsync(cancellationToken);
            return Receipt(row);
        }, cancellationToken);
    }

    /// <summary>Reads a committed activation only after validating the installed worker and retained proof.</summary>
    /// <param name="runId">Public run in the installed scope.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The confirmed snapshot, without an unconfirmed native proposal.</returns>
    public Task<TimedTaskSnapshot> ReadAsync(Guid runId, CancellationToken cancellationToken = default) =>
        registration.ExecuteGuardedAsync(async db => (await OpenRunAsync(db, runId, cancellationToken)).State, cancellationToken);

    /// <summary>Reads committed requests for the trusted synthetic host, in acceptance order.</summary>
    /// <param name="runId">Public run in the installed scope.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Captured requests only. A request does not prove external delivery.</returns>
    public Task<IReadOnlyList<TimedRequest>> RequestsAsync(Guid runId, CancellationToken cancellationToken = default) =>
        registration.ExecuteGuardedAsync<IReadOnlyList<TimedRequest>>(async db =>
        {
            await OpenRunAsync(db, runId, cancellationToken);
            return await db.Set<TimedIntent>().Where(x => x.ScopeId == scope && x.RunId == runId)
                .OrderBy(x => x.Ordinal).ThenBy(x => x.Operation)
                .Select(x => new TimedRequest(x.Operation, x.Slot, x.VisitId, x.Activation, x.Revision, x.Ordinal))
                .ToArrayAsync(cancellationToken);
        }, cancellationToken);

    private async Task<(TimedRun Run, TimedTaskSnapshot State, StartClaim Start)> OpenRunAsync(
        ReleaseCatalogDbContext db, Guid runId, CancellationToken token)
    {
        var run = await db.Set<TimedRun>().FromSqlInterpolated($"""
            SELECT * FROM [workflow_publication].[TimedRuns] WITH (UPDLOCK, HOLDLOCK)
            WHERE [ScopeId]={scope} AND [RunId]={runId}
            """).SingleOrDefaultAsync(token) ?? throw new ReleaseFailure("missing-timed-run");
        if (run.GroupId != worker.Placement.GroupId || run.Generation != worker.Placement.Generation ||
            run.ConfigurationDigest != worker.ConfigurationDigest)
        {
            throw new ReleaseFailure("placement-mismatch");
        }
        var row = await db.Set<StartDispatch>().FindAsync([scope, runId], token) ?? throw new ReleaseFailure("missing-start");
        var (admission, _, proof) = await SqlCaseAdmissionStore.RestoreStartAsync(db, worker.Scope, row, token,
            registration.LocalEntry, registration.Timed);
        var facts = db.Set<StartDispatchFact>();
        var start = StartEvidence.Restore(row, admission, proof, await facts.FindAsync([scope, runId, "authorized"], token),
            await facts.FindAsync([scope, runId, "confirmed"], token));
        var metadata = admission.Selection.Metadata;
        Binding.Demand(PlacementOrigin.From(start), metadata.Deployment, true);
        if (start.Confirmation == null || start.Reference != start.Confirmation.Reference ||
            metadata.Digest != run.ConfigurationDigest || Hash(run.Snapshot) != run.SnapshotDigest)
        {
            throw new ReleaseFailure("corrupt-timed-run");
        }
        var membership = new PlacementRequest(worker.Scope, worker.Deployment.Target.Id, row.Tenant, row.Workload);
        await SqlPlacementReader.CheckAsync(db, membership, worker.Placement, metadata.Digest, true, token);
        var state = Read<TimedTaskSnapshot>(run.Snapshot);
        if (state.RunId != run.RunId || state.Reference != start.Reference || state.PlanDigest != plan.Graph.Digest ||
            state.Visit < 1 || !plan.Graph.States.ContainsKey(state.State))
        {
            throw new ReleaseFailure("corrupt-timed-run");
        }
        return (run, state, start);
    }

    private static T Read<T>(byte[] value) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(value) ?? throw new ReleaseFailure("corrupt-timed-run");
        }
        catch (JsonException)
        {
            throw new ReleaseFailure("corrupt-timed-run");
        }
    }

    private static string MessageKey(TimedTaskInput input) =>
        Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            input.Producer,
            input.Id
        }));

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static Task<DateTimeOffset> NowAsync(ReleaseCatalogDbContext db, CancellationToken token) =>
        db.Database.SqlQuery<DateTimeOffset>(
            $"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);

    private static TaskInputReceipt Receipt(TimedInput row) =>
        new(row.Ordinal, row.Disposition ?? "received", row.AcceptedUtc);

    private static TimedInput Append(ReleaseCatalogDbContext db, TimedRun run, string key, byte[] body, bool timer, DateTimeOffset now)
    {
        var row = new TimedInput
        {
            ScopeId = run.ScopeId,
            RunId = run.RunId,
            Ordinal = checked(++run.LastOrdinal),
            InputKey = key,
            InputDigest = Hash(body),
            AcceptedUtc = now,
            Body = body,
            Timer = timer
        };
        db.Add(row);
        return row;
    }
}

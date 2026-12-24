using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Controls;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Timers;

namespace RequestProcessing.Core.Workflow.SqlServer.Controls;

/// <summary>Serializes operational commands with the installed workflow and retains their decisions.</summary>
public sealed partial class SqlRunControls
{
    private readonly ReleaseCatalogRegistration registration;
    private readonly StartWorker worker;
    private readonly IControlAuthority authority;
    private readonly SqlTimedWorkflow? timed;
    private readonly string scope;

    /// <summary>Requires an installed local entry or the matching timed execution host.</summary>
    /// <param name="registration">The same guarded catalog used by the workers.</param>
    /// <param name="worker">Exact deployment and placement.</param>
    /// <param name="authority">Trusted current caller and separate command permissions.</param>
    /// <param name="timed">Required only for the timed reader, bound to this registration.</param>
    public SqlRunControls(ReleaseCatalogRegistration registration, StartWorker worker, IControlAuthority authority,
        SqlTimedWorkflow? timed = null)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(authority);
        if ((timed == null) != (registration.Timed == null) || timed == null && registration.LocalEntry == null ||
            timed != null && timed.Binding.Installation.Worker != worker)
        {
            throw new ReleaseFailure("unsupported-control");
        }
        this.registration = registration;
        this.worker = worker;
        this.authority = authority;
        this.timed = timed;
        scope = SqlReleaseStore.Address(worker.Scope);
    }

    /// <summary>Closes the permission gate or requests release of one exact effective hold.</summary>
    /// <param name="command">A pause or resume request. Use the same identity on replay.</param>
    /// <param name="cancellationToken">Cancels an uncommitted request.</param>
    /// <returns>The durable request receipt. Confirmation is a separate operation.</returns>
    public Task<ControlReceipt> SubmitAsync(ControlCommand command, CancellationToken cancellationToken = default) =>
        ApplyAsync(command, null, cancellationToken);

    /// <summary>Rechecks current authority and the durable provider boundary before applying a pending command.</summary>
    /// <param name="command">Exact original pause or resume intent.</param>
    /// <param name="cancellationToken">Cancels uncommitted confirmation.</param>
    /// <returns>The observed decision. Reconfirm a pending release after draining the captured queue.</returns>
    public Task<ControlReceipt> ConfirmAsync(ControlCommand command, CancellationToken cancellationToken = default) =>
        DecideAsync(command, null, "confirmation", cancellationToken);

    private Task<ControlReceipt> ApplyAsync(ControlCommand command,
        Func<ReleaseCatalogDbContext, RunControl, CancellationToken, Task<string>>? execute, CancellationToken token) =>
        DecideAsync(command, execute, "request", token);

    private async Task<ControlReceipt> RecordOutcomeAsync(ControlCommand command, string disposition, string actor)
    {
        // Dispatch was authorized earlier. Recording its observed outcome cannot depend on the caller
        // remaining connected or retaining a grant. Disclosure is a separate live authorization.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var observation = await registration.ExecuteGuardedAsync(async db =>
        {
            var match = await TargetAsync(db, command.RunId, token) ?? throw new ReleaseFailure("control-forbidden");
            var previous = await LatestAsync(db, command.RunId, command.CommandId, token);
            if (previous == null || previous.Intent != Intent(command, actor) || previous.Disposition != "reserved")
            {
                throw new ReleaseFailure("control-conflict");
            }
            var gate = Current(await GateAsync(db, scope, command.RunId, token));
            var receipt = await AppendAsync(db, command, actor, previous.Intent, "outcome", disposition, match.Correlation,
                gate, gate, null, await NowAsync(db, token), token);
            return (match.Target, receipt);
        }, token);
        Demand(observation.Target, command.Action);
        return authority.Actor == actor ? observation.receipt : throw new ReleaseFailure("control-forbidden");
    }

    private string Intent(ControlCommand command, string actor) =>
        Hash(JsonSerializer.Serialize(new
        {
            actor,
            command,
            scope,
            worker.ConfigurationDigest,
            worker.Placement
        }));

    private async Task<ControlReceipt> DecideAsync(ControlCommand command,
        Func<ReleaseCatalogDbContext, RunControl, CancellationToken, Task<string>>? execute, string phase,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var actor = authority.Actor;
        var intent = Intent(command, actor);
        var result = await registration.ExecuteGuardedAsync(async db =>
        {
            var token = cancellationToken;
            var run = command.RunId;
            var match = await TargetAsync(db, run, token);
            var target = match?.Target;
            var action = command.Action;
            var intervention = action is ControlAction.RetryOperation or ControlAction.Reconcile;
            var methodMatches = intervention == (execute != null);
            async Task<ControlReceipt> RejectAsync(string code) => await AppendAsync(db, command, actor, intent, "rejected",
                code, null, new(), new(), null, await NowAsync(db, token), token);

            if (target == null || !ControlCommand.Code(actor) || !Enum.IsDefined(action) ||
                !authority.Allows(target, action) || authority.Actor != actor)
            {
                return await RejectAsync("forbidden");
            }
            if (!methodMatches || !command.Valid)
            {
                return await RejectAsync("refused");
            }

            // Command keys span the catalog. Serialize even an absent key and never expose another target.
            var request = await db.Set<ControlAudit>().FromSqlInterpolated($"""
                SELECT * FROM [workflow_publication].[ControlAudit] WITH (UPDLOCK, HOLDLOCK)
                WHERE [ScopeId]={scope} AND [CommandId]={command.CommandId} AND [Phase]='request'
                """).SingleOrDefaultAsync(token);
            if (request != null && (request.RunId != run || request.Intent != intent || request.Actor != actor))
            {
                return await RejectAsync("conflict");
            }
            if (request == null && phase != "request")
            {
                return await RejectAsync("refused");
            }
            var proof = await CheckpointAsync(db, run, token, execution: !intervention);
            if (request != null)
            {
                var recorded = await LatestAsync(db, run, command.CommandId, token) ?? throw new ReleaseFailure("control-missing");
                if (phase == "request" || recorded.Disposition != (intervention ? "reserved" : "pending"))
                {
                    if (proof == null && recorded.Disposition != "refused" ||
                        !authority.Allows(target, action) || authority.Actor != actor)
                    {
                        return await RejectAsync("forbidden");
                    }
                    return Receipt(recorded, true);
                }
            }

            var gate = await db.Set<RunControl>().FromSqlInterpolated($"""
                SELECT * FROM [workflow_publication].[RunControls] WITH (UPDLOCK, HOLDLOCK)
                WHERE [ScopeId]={scope} AND [RunId]={run}
                """).SingleOrDefaultAsync(token);
            var before = Current(gate);
            var next = before;
            var now = await NowAsync(db, token);
            var row = gate ?? new RunControl { ScopeId = scope, RunId = run, Stage = "enabled", ChangedUtc = now };
            var disposition = "refused";
            if (authority.Actor != actor || !authority.Allows(target, action))
            {
                return await RejectAsync("forbidden");
            }
            if (proof != null)
            {
                if (phase == "confirmation")
                {
                    if (row.CommandId != command.CommandId)
                    {
                        return await RejectAsync("conflict");
                    }
                    (next, disposition) = before.Confirm(proof.Closed, proof.Busy, proof.Last, proof.Settled);
                }
                else if (!intervention)
                {
                    (next, disposition) = before.Request(command, proof.Closed);
                }
                else if (command.ExpectedRevision != before.Revision)
                {
                    disposition = "conflict";
                }
                else if (timed == null && !proof.Closed && (action == ControlAction.Reconcile || before.Stage == "enabled"))
                {
                    disposition = await execute!(db, row, token);
                }
            }
            if (next != before)
            {
                Change(row, next, command.CommandId, now);
                if (gate == null)
                {
                    db.Add(row);
                }
            }
            return await AppendAsync(db, command, actor, intent, phase, disposition, match!.Value.Correlation, before,
                next, proof, now, token);
        }, cancellationToken);
        return result.Disposition == "forbidden" ? throw new ReleaseFailure("control-forbidden") : result;
    }

    private async Task<(ControlTarget Target, string Correlation)?> TargetAsync(ReleaseCatalogDbContext db, Guid run,
        CancellationToken token)
    {
        var start = await db.Set<StartDispatch>().AsNoTracking().SingleOrDefaultAsync(x => x.ScopeId == scope &&
            x.RunId == run && db.Set<PurposeAdmission>().Any(a => a.ScopeId == scope && a.RunId == x.RunId &&
                a.GroupId == worker.Placement.GroupId && a.Generation == worker.Placement.Generation &&
                a.ConfigurationDigest == worker.ConfigurationDigest), token);
        return start == null ? null : (new(worker, run, start.Tenant, start.Workload), start.Correlation);
    }

    private void Demand(ControlTarget target, ControlAction action)
    {
        if (!ControlCommand.Code(authority.Actor) || !authority.Allows(target, action))
        {
            throw new ReleaseFailure("control-forbidden");
        }
    }

    private async Task<ControlTarget> DemandAsync(ReleaseCatalogDbContext db, Guid run, ControlAction action, CancellationToken token)
    {
        var match = await TargetAsync(db, run, token) ?? throw new ReleaseFailure("control-forbidden");
        Demand(match.Target, action);
        _ = await CheckpointAsync(db, run, token) ?? throw new ReleaseFailure("unsupported-control");
        return match.Target;
    }

    /// <summary>Reads the authoritative gate without granting permission to issue a command.</summary>
    /// <param name="runId">Admitted run.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Current gate with its last change time, or the initial observation.</returns>
    public Task<ControlReceipt> ReadAsync(Guid runId, CancellationToken cancellationToken = default) =>
        registration.ExecuteGuardedAsync<ControlReceipt>(async db =>
        {
            var target = await DemandAsync(db, runId, ControlAction.Read, cancellationToken);
            var gate = await GateAsync(db, scope, runId, cancellationToken);
            var observed = gate?.ChangedUtc ?? await NowAsync(db, cancellationToken);
            Demand(target, ControlAction.Read);
            return new(gate?.CommandId ?? Guid.Empty, "current", gate?.Stage ?? "enabled", gate?.Revision ?? 0, gate?.HoldId,
                gate?.Generation ?? 0, observed);
        }, cancellationToken);

    /// <summary>Reads the last durable result of one exact command, independently of the current gate.</summary>
    /// <param name="runId">Admitted run in the current placement.</param>
    /// <param name="commandId">Original command identity.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The restricted receipt, or null if the command is absent.</returns>
    public Task<ControlReceipt?> ReceiptAsync(Guid runId, Guid commandId, CancellationToken cancellationToken = default) =>
        registration.ExecuteGuardedAsync<ControlReceipt?>(async db =>
        {
            var target = await DemandAsync(db, runId, ControlAction.Read, cancellationToken);
            var row = await LatestAsync(db, runId, commandId, cancellationToken);
            Demand(target, ControlAction.Read);
            if (row == null)
            {
                return null;
            }
            Demand(target, Enum.Parse<ControlAction>(row.Action));
            return Receipt(row);
        }, cancellationToken);
}

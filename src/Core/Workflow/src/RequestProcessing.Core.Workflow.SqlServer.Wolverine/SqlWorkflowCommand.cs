using System.Transactions;
using Microsoft.Data.SqlClient;
using RequestProcessing.Core.Messaging;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Messaging.Wolverine;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Messaging;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Telemetry;
using RequestProcessing.Core.Workflow.SqlServer.Entries;

namespace RequestProcessing.Core.Workflow.SqlServer.Wolverine;

/// <summary>Commits Workflow command authorization and its durable SQL envelope together.</summary>
public static class SqlWorkflowCommand
{
    /// <summary>Stages one command through the expected producer while the catalog still owns the claim transaction.</summary>
    /// <typeparam name="TInput">Argument type installed for the operation.</typeparam>
    /// <typeparam name="TResult">Result type installed for the sole terminal outcome.</typeparam>
    /// <param name="catalog">Scoped catalog with the historical command profile installed.</param>
    /// <param name="worker">Trusted original deployment and placement.</param>
    /// <param name="claim">Unexpired claim on an operation awaiting authorization.</param>
    /// <param name="grant">Current authenticated response permission.</param>
    /// <param name="sender">Live producer issuing the connection and binding its outbox.</param>
    /// <param name="expected">Physical route selected independently by the deployment host.</param>
    /// <param name="ct">Cancels uncommitted work.</param>
    /// <returns>The committed authorization. Reconcile a lost acknowledgement by restoring the original attempt.</returns>
    public static async Task<EntryClaim> AuthorizeAsync<TInput, TResult>(ReleaseCatalogRegistration catalog,
        StartWorker worker, EntryClaim claim, AdmissionAccess grant, SqlMessageHost sender, SqlMessageRoute expected,
        CancellationToken ct = default)
    {
        if (Transaction.Current != null || sender == null || expected == null ||
            catalog.LocalEntry is not { IsCommand: true } profile || profile.DispatchUnit?.Id != expected.Unit ||
            sender.Route.Scope != expected.Scope || sender.Route.Unit != expected.Unit ||
            sender.Route.Destination != expected.Destination || sender.Route.IsRabbit != expected.IsRabbit)
        {
            throw new ReleaseFailure("invalid-transaction");
        }

        if (catalog.Binding is { } delivery)
        {
            delivery.Demand(worker, false);
            if (expected.Scope != delivery.Installation.CommandScope)
            {
                throw new ReleaseFailure("placement-mismatch");
            }
        }
        await using var connection = await sender.OpenConnectionAsync(ct);
        Guid? cause = null;
        var committed = await new SqlEntryStore(catalog).AuthorizeCommandAsync(worker, claim, grant, connection,
            async (transaction, authorization, token) =>
            {
                var command = Build<TInput, TResult>(authorization);
                await command.StageCommandAsync(sender.Bind(transaction), token);
                _ = await sender.AuthorizeAsync(transaction, token);
                cause = authorization.StartOccurrence;
            }, ct);
        var intent = committed.Intent;
        using var telemetry = WorkflowTelemetry.Begin("command", intent.RunId, intent.Wait.Correlation,
            cause?.ToString("N"), attempt: committed.Authorization?.AttemptId, operation: intent.Operation,
            visit: intent.Wait.Target.Visit, message: Guid.TryParseExact(intent.Wait.Cause, "N", out var id) ? id : null);
        telemetry?.Record("staged");
        return committed;
    }

    /// <summary>Checks the installed reply scope and enlists the actual result producer before any owner effect.</summary>
    /// <param name="delivery">Original delivery assignment restored for this command.</param>
    /// <param name="sender">Live result producer bound to the owner's outbox.</param>
    /// <param name="transaction">Current transaction on the connection issued by this producer.</param>
    /// <returns>The enlisted sender for staging the typed result in the same transaction.</returns>
    public static IEnlistedOutbox BindResult(PlacementBinding delivery, SqlMessageHost sender, SqlTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        ArgumentNullException.ThrowIfNull(sender);
        if (delivery.IsExecution || sender.Route.Scope != delivery.Installation.ResultScope)
        {
            throw new ReleaseFailure("placement-mismatch");
        }
        return sender.Bind(transaction);
    }

    /// <summary>Restores the original command for verified delivery or receipt processing without staging another envelope.</summary>
    /// <typeparam name="TInput">Historical argument type.</typeparam>
    /// <typeparam name="TResult">Historical terminal result type.</typeparam>
    /// <param name="catalog">Scoped catalog with the historical command profile installed.</param>
    /// <param name="worker">Trusted original deployment and placement.</param>
    /// <param name="runId">Public run with a committed authorization.</param>
    /// <param name="grant">Current authenticated response permission.</param>
    /// <param name="ct">Cancels verification.</param>
    /// <returns>The typed command reconstructed from the original intent and committed attempt.</returns>
    public static async Task<WorkflowCommand<TInput, TResult>> RestoreAsync<TInput, TResult>(
        ReleaseCatalogRegistration catalog, StartWorker worker, Guid runId, AdmissionAccess grant,
        CancellationToken ct = default) =>
        Build<TInput, TResult>(await new SqlEntryStore(catalog).RestoreCommandAsync(worker, runId, grant, ct));

    private static WorkflowCommand<TInput, TResult> Build<TInput, TResult>(SqlCommandAuthorization authorization)
    {
        var plan = authorization.Plan;
        return new(plan.Descriptor, authorization.Intent, plan.RequestState, authorization.AttemptId,
            authorization.StartOccurrence, plan.Profile.DispatchUnit!, plan.Profile.ResultUnit!);
    }
}

using Microsoft.Data.SqlClient;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.SqlServer.Entries;

/// <summary>Identifies the original authorized command independently of later delivery attempts.</summary>
/// <param name="Plan">Checked historical executable and installed transaction units.</param>
/// <param name="Intent">Protected argument, result association and stable command cause.</param>
/// <param name="StartOccurrence">Original admission occurrence that caused the command.</param>
/// <param name="AttemptId">Unique authorization for this operation.</param>
internal sealed record SqlCommandAuthorization(VerifiedEntryPlan Plan, LocalEntryIntent Intent, Guid StartOccurrence, Guid AttemptId);

/// <summary>Shares the entry authority and lease checks with the dedicated SQL message connector.</summary>
internal sealed partial class SqlEntryStore
{
    /// <summary>Stages the original message between the authorization insert and the final SQL clock fence.</summary>
    /// <param name="worker">Installed execution profile and placement.</param>
    /// <param name="claim">Current claim for an immutable intent.</param>
    /// <param name="grant">Live response permission.</param>
    /// <param name="connection">Open connection issued by the verified producer.</param>
    /// <param name="stage">The connector's enlisted durable outbox operation.</param>
    /// <param name="token">Cancels work before commit.</param>
    /// <returns>The authorization after both writes commit.</returns>
    internal async Task<EntryClaim> AuthorizeCommandAsync(StartWorker worker, EntryClaim claim, AdmissionAccess grant,
        SqlConnection connection, Func<SqlTransaction, SqlCommandAuthorization, CancellationToken, Task> stage,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(stage);
        return await registration.ExecuteAsync(db => ApplyAsync(db, worker, claim.Intent.RunId, claim, grant,
            Change.Authorize, stage, token), token, sender: connection) ?? throw new ReleaseFailure("entry-failed");
    }

    /// <summary>Reads the committed attempt under the original deployment and current response authority.</summary>
    /// <param name="worker">Installed execution profile and placement.</param>
    /// <param name="runId">Original public run identifier.</param>
    /// <param name="grant">Live response permission.</param>
    /// <param name="token">Cancels the read.</param>
    /// <returns>Original command evidence with no new authorization or envelope.</returns>
    internal Task<SqlCommandAuthorization> RestoreCommandAsync(StartWorker worker, Guid runId, AdmissionAccess grant,
        CancellationToken token) => registration.ExecuteGuardedAsync(async db =>
    {
        var (work, history, intent) = await LoadAsync(db, worker, runId, token);
        await CheckGrantAsync(db, history, intent, grant, token);
        if (history.Entry is not { IsCommand: true } plan ||
            await EntryEvidence.AuthorizationAsync(db, work, history, token) is not { } authorization)
        {
            throw new ReleaseFailure("admission-forbidden");
        }
        return new SqlCommandAuthorization(plan, intent, history.Start.Context.Occurrence, authorization.AttemptId);
    }, token);
}

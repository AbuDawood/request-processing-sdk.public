using RequestProcessing.Core.Workflow.Controls;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Entries;

namespace RequestProcessing.Core.Workflow.SqlServer.Controls;

public sealed partial class SqlRunControls
{
    /// <summary>Requests an owner lookup or the separately permitted final read of a failed direct operation.</summary>
    /// <typeparam name="TInput">Original operation argument.</typeparam>
    /// <typeparam name="TResult">Approved result type.</typeparam>
    /// <param name="command">Current control revision, original operation and expected attempt journal sequence.</param>
    /// <param name="wrapper">Host-installed direct entry and typed receipt reader.</param>
    /// <param name="replies">Live owner reply authority, independent of control permission.</param>
    /// <param name="allowance">Host-only permission required to invoke the reserved read.</param>
    /// <param name="cancellationToken">Cancels without replaying a committed request.</param>
    /// <returns>The audited command receipt. A received result still requires normal ordered application.</returns>
    public async Task<ControlReceipt> RecoverAsync<TInput, TResult>(ControlCommand command,
        LocalEntryWrapper<TInput, TResult> wrapper, IIngressAuthority replies, EntryRecoveryAllowance? allowance = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(wrapper);
        ArgumentNullException.ThrowIfNull(replies);
        if (command?.Action is not (ControlAction.RetryOperation or ControlAction.Reconcile))
        {
            throw new ReleaseFailure("invalid-control");
        }

        var actor = authority.Actor;
        var entries = new SqlEntryStore(registration);
        var receipt = await ApplyAsync(command, async (db, gate, token) =>
            await entries.ClaimRecoveryAsync(db, worker, gate, command, authority, actor, allowance, token)
                ? "reserved" : "refused", cancellationToken);
        if (receipt.Replayed || receipt.Disposition != "reserved")
        {
            return receipt;
        }

        // The control transaction has committed. The ordinary typed boundary verifies and consumes the
        // claimed right, enforces the owner identity, and submits only authenticated results to ingress.
        var delivery = new DurableLocalEntry<TInput, TResult>(worker, entries, wrapper, replies, registration.SignalStore());
        string disposition;
        try
        {
            await delivery.ExecuteAsync(command.RunId, cancellationToken);
            disposition = "received";
        }
        catch (OperationCanceledException)
        {
            await RecordOutcomeAsync(command, "unresolved", actor);
            throw;
        }
        catch (ReleaseFailure failure)
        {
            disposition = failure.Code switch
            {
                "entry-failed" => "failed",
                "admission-forbidden" or "control-forbidden" or "control-held" => "refused",
                _ => "unresolved"
            };
        }
        catch (Exception)
        {
            // Host callbacks can fail after the durable request. Do not expose private errors or infer a result.
            disposition = "unresolved";
        }
        return await RecordOutcomeAsync(command, disposition, actor);
    }
}

using System.Diagnostics;
using System.Transactions;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Operations;

/// <summary>Maps one installed direct operation to its typed handler and independent receipt reader.</summary>
/// <typeparam name="TInput">Installed argument type.</typeparam>
/// <typeparam name="TResult">Installed result type.</typeparam>
public sealed class LocalEntryWrapper<TInput, TResult>
{
    private readonly LocalEntryProfile _profile;
    private readonly VerifiedEntryPlan _plan;
    private readonly WorkflowDataContract<TInput> _input;
    private readonly Func<ILocalEntryScope<TInput, TResult>> _resolve;
    private readonly Action<LocalEntryObservation>? _observe;

    /// <summary>Checks reader types, release and installed binding before taking work.</summary>
    /// <param name="profile">Trusted installation bound to a single deployment.</param>
    /// <param name="plan">Verified historical entry plan.</param>
    /// <param name="resolve">Factory opening a new host DI scope for each authorization or probe.</param>
    /// <param name="observe">Optional metadata-only observation sink.</param>
    public LocalEntryWrapper(LocalEntryProfile profile, VerifiedEntryPlan plan,
        Func<ILocalEntryScope<TInput, TResult>> resolve, Action<LocalEntryObservation>? observe = null)
    {
        ArgumentNullException.ThrowIfNull(resolve);
        var contract = profile.Descriptor.Contract;
        if (profile.IsCommand || plan.IsCommand || profile.Deployment == null || profile.Deployment.ReleaseDigest != plan.Graph.Digest ||
            profile.Manifest.Reference != plan.Manifest.Reference || profile.Descriptor.Reference != plan.Descriptor.Reference ||
            plan.Profile.Deployment != null && plan.Profile.Deployment != profile.Deployment ||
            !contract.Matches(plan.Descriptor.Contract) || contract.Input is not WorkflowDataContract<TInput> input ||
            contract.Outcomes[plan.Outcome] is not WorkflowDataContract<TResult> result)
        {
            throw new ReleaseFailure("deployment-mismatch");
        }
        _profile = profile;
        _plan = plan;
        _input = input;
        Result = result;
        _resolve = resolve;
        _observe = observe;
    }

    /// <summary>Identifies the direct deployment checked before authorization.</summary>
    internal LocalEntryProfile Profile => _profile;

    /// <summary>Supplies the original typed reader to authenticated reply ingress.</summary>
    internal WorkflowDataContract<TResult> Result
    {
        get;
    }

    /// <summary>Validates the historical association and input before consuming a send or lookup right.</summary>
    /// <param name="worker">Current execution placement.</param>
    /// <param name="run">Expected public run.</param>
    /// <param name="intent">Stored immutable association and payload.</param>
    /// <returns>The checked, detached argument.</returns>
    internal TInput Check(StartWorker worker, Guid run, LocalEntryIntent intent)
    {
        var wait = intent.Wait;
        if (worker.Deployment != _profile.Deployment || worker.Scope != worker.Deployment.Manifest.Scope ||
            worker.Scope != wait.Scope || worker.Placement != wait.Target.Placement || run != wait.Target.Run)
        {
            throw new ReleaseFailure("entry-conflict");
        }
        try
        {
            wait.ValidateEntry(_plan);
        }
        catch (ReleaseFailure)
        {
            throw new ReleaseFailure("entry-conflict");
        }
        return intent.ReadInput(_input).Read();
    }

    /// <summary>Creates a delivery context for a committed interaction.</summary>
    /// <param name="claim">Authorization or lookup receipt.</param>
    /// <param name="lookup">Whether the prior mutation is being reconciled.</param>
    /// <returns>Independent delivery context with buffered observations.</returns>
    internal LocalEntryInvocation Context(EntryClaim claim, bool lookup) =>
        new(claim, _profile.Deployment!, _profile.Descriptor.Reference, lookup, _observe);

    /// <summary>Consumes one already committed right, bounded by the installed policy and lease.</summary>
    /// <param name="claim">Newly authorized claim or recorded lookup.</param>
    /// <param name="input">Validated argument for the initial call.</param>
    /// <param name="context">Delivery and its original attempt.</param>
    /// <param name="started">Monotonic timestamp preceding the database authorization.</param>
    /// <param name="token">Cancellation without permission to repeat the mutation.</param>
    /// <returns>Verified original typed result.</returns>
    internal async Task<OperationResult<TResult>> CallAsync(EntryClaim claim, TInput input, LocalEntryInvocation context,
        long started, CancellationToken token)
    {
        var lookup = context.IsLookup;
        var descriptor = _profile.Descriptor;
        var limits = descriptor.Limits;
        var auth = claim.Authorization ?? throw new ReleaseFailure("entry-blocked");
        var issued = claim.IssuedUtc ?? throw new ReleaseFailure("entry-blocked");
        var end = issued.AddSeconds(lookup ? limits.ReplySeconds : limits.InvocationSeconds);
        if (end > auth.DeadlineUtc)
        {
            end = auth.DeadlineUtc;
        }
        // Subtract the entire store round trip from the database's remaining lease. Wall clocks may differ.
        var remaining = (claim.ExpiresUtc < end ? claim.ExpiresUtc : end) - issued - Stopwatch.GetElapsedTime(started);
        var first = auth.FirstUtc ?? auth.AtUtc;
        if (issued < auth.AtUtc || !lookup && issued != auth.AtUtc || remaining <= TimeSpan.Zero ||
            auth.AttemptNumber < 1 || auth.AttemptNumber > limits.SendLimit ||
            auth.AttemptNumber == 1 && auth.FirstUtc != null ||
            auth.AttemptNumber > 1 && (limits.Retry == null || auth.FirstUtc == null || first >= auth.AtUtc ||
                auth.DeadlineUtc - auth.AtUtc < TimeSpan.FromSeconds(limits.InvocationSeconds)) ||
            auth.DeadlineUtc - first != TimeSpan.FromSeconds(limits.ExpirySeconds) ||
            auth.AttemptId == Guid.Empty || claim.Probes > limits.ProbeLimit ||
            (lookup ? claim.Probes < 1 : claim.Probes != 0 || auth.AttemptId != claim.ClaimId))
        {
            throw new ReleaseFailure("entry-blocked");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(remaining);
        try
        {
            var receipt = await ExecuteAsync(context, input, timeout.Token).WaitAsync(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            if (receipt == null)
            {
                throw new ReleaseFailure("entry-blocked");
            }
            if (receipt.OperationId != context.OperationId || receipt.Key != context.Key ||
                receipt.InputDigest != context.InputDigest || receipt.CorrelationId != context.CorrelationId ||
                receipt.Owner != descriptor.Evidence.Authority || receipt.Producer != descriptor.Evidence.Producer ||
                receipt.Result?.Outcome != _profile.Outcome || receipt.Result.Payload.Contract.Digest != Result.Digest)
            {
                throw new ReleaseFailure("entry-conflict");
            }
            return receipt.Result;
        }
        catch (EntryFailure failure) when (!lookup && ReferenceEquals(failure.Invocation, context))
        {
            token.ThrowIfCancellationRequested();
            throw;
        }
        catch (OperationCanceledException) when (!lookup && limits.Retry?.ReadOnly == true &&
            timeout.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // Only an installed read can guarantee no effect when its local timeout wins.
            throw context.NoEffect(transient: true);
        }
        catch (Exception error)
        {
            token.ThrowIfCancellationRequested();
            throw new ReleaseFailure(error is ReleaseFailure { Code: "entry-conflict" } ? "entry-conflict" : "entry-blocked");
        }
    }

    private async Task<LocalEntryReceipt<TResult>?> ExecuteAsync(LocalEntryInvocation context, TInput input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var scope = _resolve();
        if (scope.Binding != _profile.Descriptor.Reference || Transaction.Current != null)
        {
            throw new ReleaseFailure("entry-conflict");
        }
        token.ThrowIfCancellationRequested();
        return context.IsLookup
            ? await scope.LookupAsync(context, token)
            : await scope.InvokeAsync(context, input, token);
    }
}

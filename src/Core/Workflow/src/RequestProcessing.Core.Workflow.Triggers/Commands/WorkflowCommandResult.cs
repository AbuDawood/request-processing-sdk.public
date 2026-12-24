using System.Text;
using System.Text.Json;
using RequestProcessing.Core.Messaging;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;

namespace RequestProcessing.Core.Workflow.Messaging;

/// <summary>Verifies <typeparamref name="TResult"/> receipts against the original <typeparamref name="TInput"/> command.</summary>
public sealed partial class WorkflowCommand<TInput, TResult>
{
    /// <summary>Stages the result in the same owner transaction as the business effect and receipt.</summary>
    /// <param name="outbox">Enlisted owner outbox, independent of Workflow dispatch.</param>
    /// <param name="resultId">Stable logical identity recorded with this result.</param>
    /// <param name="result">Typed evidence for the original outcome.</param>
    /// <param name="ct">Cancels staging. The caller must roll back on failure.</param>
    /// <returns>Completion after staging, before the caller commits.</returns>
    public Task StageResultAsync(IEnlistedOutbox outbox, Guid resultId, OperationResult<TResult> result,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        ct.ThrowIfCancellationRequested();
        var staged = ResultMessage(resultId, result.Payload.ToArray());
        return CommandProtocol.StageAsync(outbox, _replies, staged.Message, ct);
    }

    private (DurableMessage Message, WorkflowPayload<TResult> Payload) ResultMessage(Guid id, byte[] bytes)
    {
        if (id == Guid.Empty || id == _command.Id || id == _attempt || id == _start ||
            bytes.Length is 0 or > 65536)
        {
            throw CommandProtocol.Conflict();
        }
        try
        {
            var payload = WorkflowDataCodec.Decode(bytes, _reader);
            if (payload.Outcome != _intent.Wait.Signal || !payload.ToArray().AsSpan().SequenceEqual(bytes))
            {
                throw CommandProtocol.Conflict();
            }
            return (CommandProtocol.Encode(_binding.Evidence.ResultEvent!, id, _command.Id, _association, _intent, bytes),
                payload);
        }
        catch (WorkflowDataException)
        {
            throw CommandProtocol.Conflict();
        }
    }

    /// <summary>Authenticates an event or recovered receipt afresh without recording acceptance or waking a workflow.</summary>
    /// <param name="message">Received or recovered original result envelope.</param>
    /// <param name="authority">Current authenticated producer grant and independent historical reader.</param>
    /// <param name="ct">Cancels verification before evidence disclosure.</param>
    /// <returns>Canonical evidence for the exact original operation and producer.</returns>
    public async Task<OperationResult<TResult>> VerifyResultAsync(DurableMessage message, ReplyAuthorization<TResult> authority,
        CancellationToken ct = default) => (await CheckAsync(message, authority, ct)).Result;

    /// <summary>Accepts an authenticated command result or independently recovered receipt under its original identity.</summary>
    /// <param name="message">Exact owner result with the original cause and typed payload.</param>
    /// <param name="authority">Current permission and independent historical association.</param>
    /// <param name="store">Ordered inbox rechecking the committed dispatch and installation.</param>
    /// <param name="ct">Cancels pending work without issuing another command.</param>
    /// <returns>The first durable receipt for this operation, including for an equivalent alias.</returns>
    public async Task<SignalReceipt> ReceiveResultAsync(DurableMessage message, ReplyAuthorization<TResult> authority,
        ISignalStore store, CancellationToken ct = default)
    {
        var (result, grant) = await CheckAsync(message, authority, ct);
        var input = new SignalInput(grant, message.Id.ToString("N"), _intent.Wait,
            Encoding.UTF8.GetString(result.Payload.ToArray()), _binding, (_attempt, _start, _dispatch, _replies));
        return await DurableSignalIngress<TResult>.AcceptAsync(store, input, ct);
    }

    private Task<(OperationResult<TResult> Result, AdmissionAccess Grant)> CheckAsync(DurableMessage message,
        ReplyAuthorization<TResult> authority, CancellationToken ct) => IngressDiagnostics.RunAsync("Reply", null, async () =>
    {
        var body = message.Body;
        if (body.Length > 131072)
        {
            throw CommandProtocol.Conflict();
        }
        using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 1 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("payload", out var field) ||
            field.ValueKind != JsonValueKind.String || !field.TryGetBytesFromBase64(out var bytes))
        {
            throw CommandProtocol.Conflict();
        }
        var expected = ResultMessage(message.Id, bytes);
        CommandProtocol.Match(message, expected.Message);
        var wait = _intent.Wait;
        var control = JsonSerializer.SerializeToUtf8Bytes(new
        {
            reference = wait.Reference,
            correlation = wait.Correlation
        });
        var meta = new IngressMetadata(control, null, "reference");
        var verified = await authority.CheckAsync(meta, bytes, wait.Target, true, ct);
        if (SignalWaitSpec.From(verified.Association) != wait)
        {
            throw new ReleaseFailure("admission-forbidden");
        }
        return (new OperationResult<TResult>(expected.Payload), verified.Grant);
    }, ct);
}

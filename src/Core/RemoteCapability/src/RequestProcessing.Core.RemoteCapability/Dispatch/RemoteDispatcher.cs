using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace RequestProcessing.Core.RemoteCapability;

/// <summary>Private protocol coordinates for one dispatch or one independent receipt read.</summary>
/// <param name="Call">Original owner key and request coordinates.</param>
/// <param name="Delivery">Fresh attempt at transport.</param>
/// <param name="Contract">Exact approved declaration hash.</param>
/// <param name="Revision">Approved binding revision.</param>
/// <param name="Digest">Original typed input hash with its binding and subject.</param>
/// <param name="Body">Typed request bytes, absent during lookup.</param>
internal sealed record RemoteFrame(RemoteCall Call, Guid Delivery, string Contract, int Revision, string Digest, byte[]? Body);

/// <summary>Response bound to one exchange and original operation.</summary>
/// <param name="Delivery">Exchange that produced the reply.</param>
/// <param name="Operation">Original operation ID.</param>
/// <param name="Digest">Original input fingerprint.</param>
/// <param name="Result">Typed owner result.</param>
internal sealed record RemoteReply(Guid Delivery, Guid Operation, string Digest, byte[] Result);

/// <summary>Shared service boundary for verified local and HTTPS callers.</summary>
internal static class RemoteDispatcher
{
    private static void Check(string value)
    {
        if (value is not { Length: > 0 and <= 128 } || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or ':')))
            throw new RemoteFailure(RemoteError.Invalid);
    }

    /// <summary>Rejects malformed identifiers before staging in an owner unit.</summary>
    /// <param name="message">Original publication.</param>
    internal static void ValidatePublication(RemotePublication message)
    {
        if (message is null || message.Id == Guid.Empty)
            throw new RemoteFailure(RemoteError.Invalid);
        Check(message.Subject);
        Check(message.BusinessKey);
        Check(message.Cause);
        Check(message.Correlation);
    }

    /// <summary>Checks metadata without treating it as authority.</summary>
    /// <param name="call">Original request.</param>
    internal static void Validate(RemoteCall call)
    {
        if (call == null || call.OperationId == Guid.Empty || call.AttemptId == Guid.Empty)
            throw new RemoteFailure(RemoteError.Invalid);
        Check(call.Subject);
        Check(call.IdempotencyKey);
        Check(call.Cause);
        Check(call.Correlation);
    }

    /// <summary>Binds the operation, subject and preconditions independently of delivery and diagnostic IDs.</summary>
    /// <param name="caller">Authenticated route.</param>
    /// <param name="contract">Approved description hash.</param>
    /// <param name="revision">Original binding revision.</param>
    /// <param name="subject">Owner subject.</param>
    /// <param name="body">Serialized typed facts.</param>
    /// <returns>Fingerprint to save atomically with the owner's effect.</returns>
    internal static string Digest(RemoteCaller caller, string contract, int revision, string subject, byte[] body) =>
        RemoteJson.Hash(new
        {
            caller,
            contract,
            revision,
            subject,
            body = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(body))
        });

    /// <summary>Invokes the one registered handler or reader after transport authentication.</summary>
    /// <param name="services">Application service root.</param>
    /// <param name="trust">Current business registration.</param>
    /// <param name="grant">Authenticated route and scope.</param>
    /// <param name="payload">Complete protocol request, empty for discovery.</param>
    /// <param name="ct">Caller cancellation.</param>
    /// <returns>Bounded reply bytes.</returns>
    internal static async Task<byte[]> DispatchAsync(IServiceProvider services, RemoteTrust trust, RemoteGrant grant,
        byte[] payload, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        trust.Demand(grant);
        var catalogue = services.GetRequiredService<RemoteCatalogue>();
        var document = catalogue.Document(trust, grant.Application);
        if (grant.Scope == "manifest")
            return RemoteJson.Write(document);
        var route = catalogue.Applications[grant.Application].SingleOrDefault(r =>
            r.Description.ServiceId == grant.ServiceId && r.Description.Operation == grant.Operation &&
            r.Description.Version == grant.Version);
        var frame = RemoteJson.Read<RemoteFrame>(payload);
        Validate(frame.Call);
        if (route?.Invoke == null || frame.Delivery == Guid.Empty || frame.Revision < 1 ||
            frame.Digest is not { Length: 64 } || !frame.Digest.All(char.IsAsciiHexDigitLower) ||
            frame.Contract != route.Description.Digest)
            throw new RemoteFailure(RemoteError.Conflict);
        var caller = new RemoteCaller(trust.Environment, trust.Server, grant.Application, route.Description.ServiceId,
            grant.Operation, grant.Version);
        await using var scope = services.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        IDisposable? logging = null;
        try
        {
            logging = provider.GetService<ILogger<RemoteCatalogue>>()?.BeginScope(
                "Remote {Application} {ServiceId} {Operation} v{Version} {Scope} operation={OperationId} attempt={AttemptId} delivery={DeliveryId} correlation={CorrelationHash} cause={CauseHash}",
                grant.Application, grant.ServiceId, grant.Operation, grant.Version, grant.Scope, frame.Call.OperationId, frame.Call.AttemptId,
                frame.Delivery, RemoteJson.Hash(frame.Call.Correlation), RemoteJson.Hash(frame.Call.Cause));
        }
        catch
        {
            // A host logging provider is optional.
        }
        string outcome = "uncertain";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            byte[] result;
            if (grant.Scope == "receipt" && route.Lookup != null && frame.Body == null)
            {
                result = await route.Lookup(provider, new(caller, frame.Call, frame.Digest, frame.Delivery), ct);
            }
            else if (grant.Scope == "invoke" && frame.Body != null &&
                Digest(caller, frame.Contract, frame.Revision, frame.Call.Subject, frame.Body) == frame.Digest)
            {
                result = await route.Invoke(provider, frame.Body, new(caller, frame.Call, frame.Digest, frame.Delivery), ct);
            }
            else
            {
                throw new RemoteFailure(RemoteError.Invalid);
            }
            var reply = RemoteJson.Reply(new RemoteReply(frame.Delivery, frame.Call.OperationId, frame.Digest, result));
            outcome = "completed";
            return reply;
        }
        catch (RemoteFailure failure)
        {
            outcome = failure.Error.ToString();
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { throw new RemoteFailure(RemoteError.Unavailable); }
        finally
        {
            Observe(provider, grant, frame, outcome, clock.ElapsedMilliseconds);
            try
            {
                logging?.Dispose();
            }
            catch { /* The host's log sink cannot change an owner result. */ }
        }
    }

    private static void Observe(IServiceProvider provider, RemoteGrant grant, RemoteFrame frame, string outcome, long elapsed)
    {
        try
        {
            provider.GetService<ILogger<RemoteCatalogue>>()?.LogInformation(
                "Remote {Application} {ServiceId} {Operation} v{Version} {Scope} {Outcome} {ElapsedMs}ms correlation={CorrelationHash} cause={CauseHash} operation={OperationId} attempt={AttemptId} delivery={DeliveryId}",
                grant.Application, grant.ServiceId, grant.Operation, grant.Version, grant.Scope, outcome, elapsed, RemoteJson.Hash(frame.Call.Correlation),
                RemoteJson.Hash(frame.Call.Cause), frame.Call.OperationId, frame.Call.AttemptId, frame.Delivery);
        }
        catch
        {
            // A diagnostic failure must never turn a completed effect into a retry.
        }
    }
}

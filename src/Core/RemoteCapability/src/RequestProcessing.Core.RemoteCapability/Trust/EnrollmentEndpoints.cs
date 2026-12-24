using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;

namespace RequestProcessing.Core.RemoteCapability;

/// <summary>Mounts narrowly scoped enrollment routes on the host's private listener.</summary>
public static class EnrollmentEndpoints
{
    private static readonly ConditionalWeakTable<IServiceProvider, List<RemoteTrust>> Installed = new();

    /// <summary>Registers the predeclared peer and refuses duplicate identities or business addresses.</summary>
    /// <param name="endpoints">The owning application's private endpoint builder.</param>
    /// <param name="trust">One independently provisioned side of the trust relationship.</param>
    public static void MapRemoteEnrollment(this IEndpointRouteBuilder endpoints, RemoteTrust trust)
    {
        var peers = Installed.GetOrCreateValue(endpoints.ServiceProvider);
        lock (peers)
        {
            if (peers.Any(peer => peer.Side == trust.Side && peer.Environment == trust.Environment &&
                (peer.Server == trust.Server || peer.Business == trust.Business)))
            {
                throw new RemoteTrustException("trust-configuration");
            }
            peers.Add(trust);
        }
        trust.MapEnrollment(endpoints);
    }
}

public sealed partial class RemoteTrust
{
    private static readonly TimeSpan ExchangeLimit = TimeSpan.FromSeconds(20);
    private static readonly JsonSerializerOptions Wire = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 8
    };

    private sealed record Pair(string Binding, Guid Id, Guid KeyId, string Verifier, string Challenge);
    private sealed record Callback(string Binding, Guid Id, Guid Offered, Key Incoming);
    private sealed record Offer(Guid Enrollment, Handover Handover);
    private sealed record Confirmation(Guid Enrollment, Guid ChangeId, Guid KeyId);

    private string Prefix => $"remote/enrollment/v1/{Environment}/{Server}/";

    private static bool Lifetime(TimeSpan life) => life > TimeSpan.Zero && life <= TimeSpan.FromDays(365);
    private static bool Window(TimeSpan window) => window > TimeSpan.Zero && window <= TimeSpan.FromDays(1);

    /// <summary>Creates a single-use invitation after provisioning, expiration or explicit revocation.</summary>
    /// <param name="actor">Operator authorized by the Workflow host.</param>
    /// <param name="validFor">Maximum enrollment window, up to one day.</param>
    /// <param name="keyLife">Initial key lifetime, up to one year.</param>
    /// <returns>A secret invitation for private delivery to the configured business address.</returns>
    public RemoteInvitation Invite(string actor, TimeSpan validFor, TimeSpan keyLife) => _store.Access((state, now) =>
    {
        Require(Side == RemoteSide.Workflow && state.Phase is "new" or "revoked" && Window(validFor) && Lifetime(keyLife));
        var ticket = NewKey(now + validFor);
        state.Phase = "invited";
        state.Enrollment = ticket.Id;
        state.Life = keyLife;
        state.Invitation = Public(ticket);
        state.Events.Add(new(now, Name(actor), "invitation", ticket.Id, null, "issued"));
        return new RemoteInvitation(Bearer(ticket, now).Parameter!);
    }, update: true);

    /// <summary>Pairs this application host through the approved Workflow URL and a fresh private callback.</summary>
    /// <param name="invitation">Privately delivered single-use invitation.</param>
    /// <param name="cancellationToken">Bounds the exchange. An uncertain first exchange requires operator revocation.</param>
    /// <returns>Completion after both proofs and local activation.</returns>
    public async Task PairAsync(RemoteInvitation invitation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invitation);
        cancellationToken.ThrowIfCancellationRequested();
        var pair = _store.Access((state, now) =>
        {
            Require(Side == RemoteSide.Business && state.Phase is "new" or "revoked");
            var callback = new Key(invitation.Id, Secret(), now + ExchangeLimit);
            var outgoing = NewKey(callback.Expires);
            state.Phase = "pairing";
            state.Enrollment = invitation.Id;
            state.Invitation = Public(callback);
            state.Outgoing = outgoing;
            state.Events.Add(new(now, "business", "enrollment", invitation.Id, outgoing.Id, "pending"));
            return new Pair(_binding, invitation.Id, outgoing.Id, Verifier(outgoing.Value), callback.Value);
        }, update: true);
        await SendAsync("pair", pair, new("Bearer", invitation.Export()), cancellationToken);
        Activate(pair.Id, "verified");
    }

    private async Task PairAsync(Pair pair, AuthenticationHeaderValue token, CancellationToken ct)
    {
        var callback = _store.Access((state, now) =>
        {
            Require(state.Phase == "invited" && state.Enrollment == pair.Id && pair.Binding == _binding
                && pair.KeyId != Guid.Empty && IsDigest(pair.Verifier) && IsDigest(pair.Challenge));
            Verify(state.Invitation, token, now);
            state.Invitation = null;
            state.Phase = "pairing";
            var outgoing = NewKey(now + state.Life);
            state.Outgoing = outgoing;
            state.Incoming = new(pair.KeyId, pair.Verifier, outgoing.Expires);
            state.Events.Add(new(now, "workflow", "enrollment", pair.Id, outgoing.Id, "pending"));
            return new Callback(_binding, pair.Id, pair.KeyId, Public(outgoing));
        }, update: true);
        // The callback challenge is independent of the consumed invitation. No caller-supplied URL is accepted.
        await SendAsync("callback", callback, new("Bearer", $"{pair.Id:N}.{pair.Challenge}"), ct);
        Activate(pair.Id, "pairing");
    }

    private Task CallbackAsync(Callback reply, AuthenticationHeaderValue token, CancellationToken ct)
    {
        _store.Access((state, now) =>
        {
            Require(state.Phase == "pairing" && reply.Binding == _binding && state.Enrollment == reply.Id
                && state.Outgoing?.Id == reply.Offered && ValidKey(reply.Incoming, now));
            Verify(state.Invitation, token, now);
            state.Invitation = null;
            state.Phase = "verified";
            state.Incoming = reply.Incoming;
            state.Outgoing = state.Outgoing with
            {
                Expires = reply.Incoming.Expires
            };
            return true;
        }, update: true);
        return Task.CompletedTask;
    }

    private void Activate(Guid id, string phase) => _store.Access((state, now) =>
    {
        Require(state.Phase == phase && state.Enrollment == id && state.Outgoing?.Expires > now && state.Incoming?.Expires > now);
        state.Phase = "active";
        state.Events.Add(new(now, "peer", "enrollment", id, state.Outgoing.Id, "active"));
        return true;
    }, update: true);

    private static bool ValidKey(Key key, DateTimeOffset now) => key.Id != Guid.Empty && IsDigest(key.Value)
        && key.Expires.Offset == TimeSpan.Zero && Lifetime(key.Expires - now);

    /// <summary>Rotates this host's presenting credential and reconciles the same command after an interrupted handover.</summary>
    /// <param name="changeId">Stable, nonempty operator command identity.</param>
    /// <param name="actor">Operator authorized by the presenting host.</param>
    /// <param name="overlap">Maximum handover window up to one day, bounded also by the current key.</param>
    /// <param name="keyLife">Next credential lifetime, longer than the window and up to one year.</param>
    /// <param name="cancellationToken">Cancels transport. Retry the original command to resolve uncertainty.</param>
    /// <returns>Completion after durable confirmation or an identical prior success.</returns>
    public async Task RotateAsync(Guid changeId, string actor, TimeSpan overlap, TimeSpan keyLife,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var command = new Change(changeId, Name(actor), overlap, keyLife);
        Require(Valid(command), "trust-configuration");
        var pending = _store.Access<Handover?>((state, now) =>
        {
            if (Completed(state, command))
            {
                return null;
            }
            if (state.Sending is { } pending)
            {
                Require(pending.Command == command, "rotation-conflict");
                return pending;
            }
            var current = state.Outgoing!;
            Require(current.Expires > now, "trust-unauthorized");
            var until = now + overlap;
            var next = NewKey(now + keyLife);
            state.Sending = new(command, next, until < current.Expires ? until : current.Expires);
            state.Events.Add(new(now, actor, "outbound", changeId, next.Id, "pending"));
            return state.Sending;
        }, update: true);
        if (pending == null)
        {
            return;
        }
        try
        {
            if (!pending.Offered)
            {
                var offer = _store.Access((state, now) =>
                {
                    Require(state.Phase == "active" && state.Sending == pending);
                    return (Body: new Offer(state.Enrollment, pending with
                    {
                        Next = Public(pending.Next)
                    }),
                        Token: Bearer(state.Outgoing!, now));
                });
                await SendAsync("stage", offer.Body, offer.Token, cancellationToken);
            }
            var confirmation = _store.Access((state, now) =>
            {
                Require(state.Phase == "active" && state.Sending?.Next == pending.Next);
                state.Sending = pending with
                {
                    Offered = true
                };
                return (Body: new Confirmation(state.Enrollment, changeId, pending.Next.Id), Token: Bearer(pending.Next, now));
            }, update: true);
            await SendAsync("confirm", confirmation.Body, confirmation.Token, cancellationToken);
            _store.Access((state, now) =>
            {
                if (!Completed(state, command))
                {
                    Require(state.Sending?.Next == pending.Next);
                    state.Retire(true, now, "confirmed");
                }
                return true;
            }, update: true);
        }
        catch (RemoteTrustException error)
        {
            // Concurrent identical commands can race the original response. A missing reply proves nothing.
            if (_store.Access((state, now) =>
            {
                if (Completed(state, command))
                {
                    return true;
                }
                if (error.Code == "rotation-expired" && state.Sending?.Next == pending.Next)
                {
                    state.Retire(true, now, "expired");
                }
                return false;
            }, update: true))
            {
                return;
            }
            throw;
        }
    }

    private static bool Valid(Change change) => change.Id != Guid.Empty && ValidName(change.Actor)
        && Window(change.Overlap) && Lifetime(change.Life) && change.Life > change.Overlap;

    private static bool Completed(Relationship state, Change command)
    {
        Require(state.Phase == "active");
        if (!state.Sent.TryGetValue(command.Id, out var outcome))
        {
            return false;
        }
        Require(outcome.Command == command, "rotation-conflict");
        Require(outcome.Status == "confirmed", outcome.Status == "expired" ? "rotation-expired" : "trust-denied");
        return true;
    }

    private Task StageAsync(Offer offer, AuthenticationHeaderValue token, CancellationToken ct)
    {
        _store.Access((state, now) =>
        {
            var pending = offer.Handover;
            var command = pending.Command;
            Require(state.Phase == "active" && state.Enrollment == offer.Enrollment && Valid(command));
            Verify(state.Incoming, token, now);
            Require(!pending.Offered && ValidKey(pending.Next, now) && pending.Next.Id != state.Incoming!.Id
                && pending.Until <= state.Incoming.Expires && pending.Until > now && pending.Until <= now + command.Overlap
                && pending.Next.Expires > pending.Until && pending.Next.Expires <= now + command.Life
                && !state.Received.ContainsKey(command.Id));
            if (state.Receiving is { } current)
            {
                Require(current == pending, "rotation-conflict");
                return true;
            }
            state.Receiving = pending;
            state.Events.Add(new(now, command.Actor, "inbound", command.Id, pending.Next.Id, "pending"));
            return true;
        }, update: true);
        return Task.CompletedTask;
    }

    private Task ConfirmAsync(Confirmation confirmation, AuthenticationHeaderValue token, CancellationToken ct)
    {
        _store.Access((state, now) =>
        {
            Require(state.Phase == "active" && state.Enrollment == confirmation.Enrollment);
            if (state.Received.TryGetValue(confirmation.ChangeId, out var result))
            {
                Require(result.KeyId == confirmation.KeyId);
                Require(result.Status == "confirmed", result.Status == "expired" ? "rotation-expired" : "trust-denied");
                Require(state.Incoming?.Id == confirmation.KeyId);
                Verify(state.Incoming, token, now);
                return true;
            }
            var pending = state.Receiving;
            Require(pending != null && pending.Command.Id == confirmation.ChangeId && pending.Next.Id == confirmation.KeyId);
            Verify(pending.Next, token, now);
            state.Retire(false, now, "confirmed");
            return true;
        }, update: true);
        return Task.CompletedTask;
    }

    /// <summary>Registers only the role's protected enrollment and key proof requests.</summary>
    /// <param name="endpoints">Host-owned endpoint collection.</param>
    internal void MapEnrollment(IEndpointRouteBuilder endpoints)
    {
        void Map<T>(string action, Func<T, AuthenticationHeaderValue, CancellationToken, Task> receive) where T : class
        {
            var path = Inbound.AbsolutePath + Prefix + action;
            endpoints.MapPost(path, async context =>
            {
                try
                {
                    var request = context.Request;
                    var length = request.ContentLength;
                    Require(request.IsHttps && request.Host.Value == Inbound.Authority
                        && context.Features.Get<IHttpRequestFeature>()?.RawTarget == path
                        && request.ContentType == "application/json" && length is > 0 and <= 4096
                        && request.Headers.Authorization.Count == 1);
                    Require(AuthenticationHeaderValue.TryParse(request.Headers.Authorization[0], out var token)
                        && token.Scheme == "Bearer", "trust-unauthorized");
                    var bytes = new byte[length.Value];
                    await request.Body.ReadExactlyAsync(bytes, context.RequestAborted);
                    var body = JsonSerializer.Deserialize<T>(bytes, Wire) ?? throw new JsonException();
                    await receive(body, token, context.RequestAborted);
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                }
                catch (RemoteTrustException error)
                {
                    context.Response.StatusCode = error.Code switch
                    {
                        "trust-unauthorized" => StatusCodes.Status401Unauthorized,
                        "rotation-expired" => StatusCodes.Status410Gone,
                        "trust-unavailable" => StatusCodes.Status503ServiceUnavailable,
                        _ => StatusCodes.Status403Forbidden
                    };
                }
                catch (Exception error) when (error is IOException or JsonException or BadHttpRequestException)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                }
            });
        }
        if (Side == RemoteSide.Workflow)
        {
            Map<Pair>("pair", PairAsync);
        }
        else
        {
            Map<Callback>("callback", CallbackAsync);
        }
        Map<Offer>("stage", StageAsync);
        Map<Confirmation>("confirm", ConfirmAsync);
    }

    private async Task SendAsync<T>(string action, T body, AuthenticationHeaderValue token, CancellationToken ct)
    {
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ActivityHeadersPropagator = null,
            MaxResponseHeadersLength = 16
        };
        if (LoopbackCertificateSha256 is { } pin)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 &&
                certificate?.GetCertHashString(HashAlgorithmName.SHA256) == pin;
        }
        using var client = new HttpClient(handler) { Timeout = ExchangeLimit };
        using var message = new HttpRequestMessage(HttpMethod.Post, Target(Prefix + action));
        message.Headers.Authorization = token;
        message.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, Wire));
        message.Content.Headers.ContentType = new("application/json");
        try
        {
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
            Require(response.StatusCode == HttpStatusCode.NoContent, response.StatusCode == HttpStatusCode.Gone
                ? "rotation-expired" : "trust-exchange-failed");
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or OperationCanceledException)
        {
            throw new RemoteTrustException("trust-unavailable");
        }
    }
}

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace RequestProcessing.Core.RemoteCapability.IntegrationTests;

internal static partial class Program
{
    private sealed record Query(string Subject, int Limit);
    private sealed record Snapshot(string Subject, int Revision, string Status);
    private sealed record Decision(string Subject, int ExpectedRevision, string Note);
    private sealed record Confirmation(Guid ReceiptId, int Revision, string Status);
    private sealed record Effect(RemoteInvocation Invocation, Confirmation Receipt);
    private sealed record Observation(Guid Scope, Guid Delivery, RemoteCaller Caller, RemoteCall Call, bool Read);

    private const string App = "attendance";
    private const string Movements = "movements";
    private const string Reviews = "reviews";
    private const string Server = "people";
    private const string Zone = "test";
    private const string Close = "presence.close";
    private const string LostSubject = "private-interrupted";
    private const string LocalClosure = "private-local-closed";
    private const int ParallelCalls = 8;

    private static readonly Dictionary<string, (string ServiceId, RestOperation Kind)> Operations = new()
    {
        ["movement.search"] = (Movements, RestOperation.Search),
        ["movement.read"] = (Movements, RestOperation.Selected),
        ["movement.create"] = (Movements, RestOperation.Create),
        ["movement.edit"] = (Movements, RestOperation.Edit),
        ["movement.unassign"] = (Movements, RestOperation.Unassign),
        ["movement.delete"] = (Movements, RestOperation.Delete),
        ["presence.apply"] = (Reviews, RestOperation.Execute),
        [Close] = (Reviews, RestOperation.Execute)
    };

    private static RemoteCatalogue Declare(IServiceCollection services) =>
        services.AddRemoteCapability(Zone, Server, remote => remote.AddApplication(App, app =>
        {
            foreach (var group in Operations.GroupBy(entry => entry.Value.ServiceId))
            {
                app.AddService(group.Key, service =>
                {
                    foreach (var (name, declaration) in group)
                    {
                        if (declaration.Kind is RestOperation.Search or RestOperation.Selected)
                        {
                            service.Query<Query, Snapshot, MovementReader>(name, 1, declaration.Kind);
                        }
                        else
                        {
                            service.Command<Decision, Confirmation, DecisionService, ReceiptReader>(name, 1, declaration.Kind);
                        }
                    }
                });
            }
        }));

    private static IEnumerable<RemoteGrant> Grants()
    {
        yield return new(App, null, RemoteDirection.ToBusiness, "manifest", "manifest", 1);
        foreach (var (name, declaration) in Operations)
        {
            var invoke = new RemoteGrant(App, declaration.ServiceId, RemoteDirection.ToBusiness, "invoke", name, 1);
            yield return invoke;
            if (declaration.Kind is not (RestOperation.Search or RestOperation.Selected))
            {
                yield return invoke with
                {
                    Scope = "receipt"
                };
            }
        }
    }

    // Each host has a single writer. The application replaces its private effect and receipt journal together.
    private sealed class Owner
    {
        private readonly string _path;
        private readonly IDataProtector _protector;
        private readonly object _gate = new();
        private readonly List<Effect> _effects;
        private readonly TaskCompletionSource _concurrent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrivals;
        private readonly ConcurrentQueue<Observation> _observations = new();

        /// <summary>Restores the application's committed state independently of SDK enrollment.</summary>
        /// <param name="directory">Private business folder.</param>
        /// <param name="keys">Business application's durable key provider.</param>
        public Owner(string directory, IDataProtectionProvider keys)
        {
            _path = Path.Combine(directory, "effects.bin");
            _protector = keys.CreateProtector("example.owner");
            _effects = File.Exists(_path) ? Load<List<Effect>>(_path, _protector) : [];
        }

        /// <summary>Checks owner permissions and captures the actual dispatch identities in this process.</summary>
        /// <param name="scope">Fresh scoped service identity.</param>
        /// <param name="caller">Authenticated registration.</param>
        /// <param name="call">Original operation and caller coordinates.</param>
        /// <param name="delivery">Fresh transport delivery.</param>
        /// <param name="read">Whether the owner was asked for an original receipt.</param>
        public void Authorize(Guid scope, RemoteCaller caller, RemoteCall call, Guid delivery, bool read = false)
        {
            _observations.Enqueue(new(scope, delivery, caller, call, read));
            if (caller.Environment != Zone || caller.Server != Server || caller.Application != App || caller.Version != 1 ||
                !Operations.TryGetValue(caller.Operation, out var registered) || caller.ServiceId != registered.ServiceId ||
                call.Subject is not ("private-local" or "private-https" or LostSubject or LocalClosure) ||
                call.IdempotencyKey != "private-key-" + call.OperationId.ToString("N") ||
                call.Cause != "private-cause-" + call.Subject || call.Correlation != "private-correlation-" + call.Subject)
            {
                throw new RemoteFailure(RemoteError.Forbidden);
            }
        }

        /// <summary>Reads the authorized subject's last committed state.</summary>
        /// <param name="subject">Owner-checked subject.</param>
        /// <returns>Current revision including a tombstone after deletion.</returns>
        public Snapshot Current(string subject)
        {
            lock (_gate)
            {
                var last = _effects.LastOrDefault(e => e.Invocation.Call.Subject == subject)?.Receipt;
                return new(subject, last?.Revision ?? 0, last?.Status ?? "missing");
            }
        }

        /// <summary>Requires two concurrent create invocations and then serializes each authorized change.</summary>
        /// <param name="input">Owner-checked precondition and decision.</param>
        /// <param name="request">Authenticated dispatch with its input digest.</param>
        /// <param name="ct">Caller deadline.</param>
        /// <returns>Stored result and whether this invocation actually changed the record.</returns>
        public async Task<(Confirmation Result, bool Changed)> CommitAsync(Decision input, RemoteInvocation request, CancellationToken ct)
        {
            var operation = request.Caller.Operation;
            if (operation == "movement.create")
            {
                if (Interlocked.Increment(ref _arrivals) >= 2)
                {
                    _concurrent.TrySetResult();
                }
                await _concurrent.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            lock (_gate)
            {
                var prior = Find(request.Caller, request.Call);
                if (prior != null)
                {
                    if (prior.Invocation.InputDigest != request.InputDigest)
                    {
                        throw new RemoteFailure(RemoteError.Conflict);
                    }
                    return (prior.Receipt, false);
                }
                var current = Current(input.Subject);
                if (current.Revision != input.ExpectedRevision)
                {
                    throw new RemoteFailure(RemoteError.Conflict);
                }
                var status = (operation, current.Status) switch
                {
                    ("movement.create", "missing") => "created",
                    ("movement.edit", "created") => "edited",
                    ("movement.unassign", "edited") => "unassigned",
                    ("presence.apply", "unassigned") => "approved",
                    ("presence.apply", "approved") => "recorded",
                    ("movement.delete", "recorded") => "deleted",
                    (Close, "missing") when input.Subject is LostSubject or LocalClosure => "closed",
                    _ => throw new RemoteFailure(RemoteError.Forbidden)
                };
                var receipt = new Confirmation(Guid.NewGuid(), current.Revision + 1, status);
                var effect = new Effect(request, receipt);
                Save(_path, _protector, _effects.Append(effect).ToArray());
                _effects.Add(effect);
                return (receipt, true);
            }
        }

        private Effect? Find(RemoteCaller caller, RemoteCall call)
        {
            var prior = _effects.SingleOrDefault(e => e.Invocation.Caller == caller && e.Invocation.Call.Subject == call.Subject &&
                e.Invocation.IdempotencyKey == call.IdempotencyKey);
            if (prior != null && prior.Invocation.Call with
            {
                AttemptId = call.AttemptId
            } != call)
            {
                throw new RemoteFailure(RemoteError.Conflict);
            }
            return prior;
        }

        /// <summary>Reads an original effect's evidence without invoking its handler.</summary>
        /// <param name="request">Authorized lookup with original coordinates.</param>
        /// <returns>Stored result with the original digest, or no evidence.</returns>
        public ReceiptLookup<Confirmation>? Read(ReceiptRequest request)
        {
            lock (_gate)
            {
                var prior = Find(request.Caller, request.Call);
                return prior == null ? null : new(prior.Invocation.IdempotencyKey, prior.Invocation.InputDigest, prior.Receipt);
            }
        }

        /// <summary>Verifies private owner state, scoped instances, diagnostic redaction and delivery identities.</summary>
        /// <param name="mode">The local, initial or restarted host's assigned duties.</param>
        /// <param name="sink">All records seen by the deliberately failing SDK sink.</param>
        public void Verify(string mode, FailingSink sink)
        {
            var calls = _observations.ToArray();
            Require(calls.Length != 0 && calls.DistinctBy(c => c.Scope).Count() == calls.Length &&
                calls.DistinctBy(c => c.Delivery).Count() == calls.Length && sink.Entries.Count == calls.Length);
            foreach (var item in calls)
            {
                var entry = sink.Entries.Single(line => line.Contains(item.Delivery.ToString(), StringComparison.Ordinal));
                Require(entry.Contains(item.Call.OperationId.ToString(), StringComparison.Ordinal) &&
                    entry.Contains(item.Call.AttemptId.ToString(), StringComparison.Ordinal) &&
                    entry.Contains(Hash(item.Call.Correlation), StringComparison.Ordinal) &&
                    entry.Contains(Hash(item.Call.Cause), StringComparison.Ordinal) &&
                    !entry.Contains("private-", StringComparison.Ordinal) && !entry.Contains("Bearer", StringComparison.OrdinalIgnoreCase));
            }
            var lost = _effects.Single(e => e.Invocation.Caller.ServiceId == Reviews &&
                e.Invocation.Caller.Operation == Close && e.Invocation.Call.Subject == LostSubject);
            Require(lost.Receipt.Status == "closed" && lost.Receipt.Revision == 1);
            if (mode == "recover")
            {
                var read = calls.Single();
                Require(read.Read && read.Caller == lost.Invocation.Caller && read.Call == lost.Invocation.Call &&
                    read.Delivery != lost.Invocation.DeliveryId);
                return;
            }
            var subject = mode == "serve" ? "private-https" : "private-local";
            Require(Current(subject) == new Snapshot(subject, 6, "deleted"));
            Require(_effects.Count(e => e.Invocation.Call.Subject == subject) == 6);
            var creation = _effects.Single(e => e.Invocation.Caller.ServiceId == Movements &&
                e.Invocation.Caller.Operation == "movement.create" && e.Invocation.Call.Subject == subject);
            var writes = calls.Where(c => !c.Read && c.Caller.Operation == "movement.create").ToArray();
            Require(writes.Length == ParallelCalls + 1 && writes.All(c => c.Call == creation.Invocation.Call));
            Require(calls.Any(c => c.Read && c.Call.AttemptId != creation.Invocation.Call.AttemptId &&
                c.Call with
                {
                    AttemptId = creation.Invocation.Call.AttemptId
                } == creation.Invocation.Call));
            Require(calls.Count(c => !c.Read && c.Caller.Operation == "presence.apply") == 2);
            if (mode == "serve")
            {
                var original = calls.Single(c => c.Caller.Operation == Close);
                Require(!original.Read && original.Delivery == lost.Invocation.DeliveryId);
            }

            static string Hash(string text) =>
                Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(text)));
        }
    }

    private sealed class MovementReader(Owner owner) : IRemoteHandler<Query, Snapshot>
    {
        private readonly Guid _scope = Guid.NewGuid();

        /// <inheritdoc/>
        public Task<Snapshot> HandleAsync(Query input, RemoteInvocation request, CancellationToken cancellationToken)
        {
            owner.Authorize(_scope, request.Caller, request.Call, request.DeliveryId);
            if (input.Subject != request.Call.Subject || input.Limit != 1)
            {
                throw new RemoteFailure(RemoteError.Forbidden);
            }
            return Task.FromResult(owner.Current(input.Subject));
        }
    }

    private sealed class DecisionService(Owner owner, HttpClient payroll) : IRemoteHandler<Decision, Confirmation>
    {
        private readonly Guid _scope = Guid.NewGuid();

        /// <inheritdoc/>
        public async Task<Confirmation> HandleAsync(Decision input, RemoteInvocation request, CancellationToken cancellationToken)
        {
            owner.Authorize(_scope, request.Caller, request.Call, request.DeliveryId);
            if (input.Subject != request.Call.Subject || input.Note.Length > 64)
            {
                throw new RemoteFailure(RemoteError.Forbidden);
            }
            var (result, changed) = await owner.CommitAsync(input, request, cancellationToken);
            if (changed && input.Note == "private-notify")
            {
                // This ordinary client runs after the application's commit. A lost response cannot undo the record.
                using var response = await payroll.PostAsync("notify", null, cancellationToken);
                response.EnsureSuccessStatusCode();
            }
            return result;
        }
    }

    private sealed class ReceiptReader(Owner owner) : IRemoteReceiptReader<Confirmation>
    {
        private readonly Guid _scope = Guid.NewGuid();

        /// <inheritdoc/>
        public Task<ReceiptLookup<Confirmation>?> ReadAsync(ReceiptRequest request, CancellationToken cancellationToken)
        {
            owner.Authorize(_scope, request.Caller, request.Call, request.DeliveryId, true);
            return Task.FromResult(owner.Read(request));
        }
    }

    private sealed class FailingSink : ILogger<RemoteCatalogue>
    {
        /// <summary>Captures formatted entries for private checks only.</summary>
        public ConcurrentQueue<string> Entries { get; } = new();

        /// <inheritdoc/>
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        /// <inheritdoc/>
        public bool IsEnabled(LogLevel logLevel) => true;

        /// <inheritdoc/>
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            // Keep a failing assertion observable even though dispatcher logs intentionally swallow sink failures.
            var unsafeFields = state is IEnumerable<KeyValuePair<string, object?>> fields &&
                fields.Any(pair => pair.Value is byte[] || pair.Value?.ToString()?.Contains("private-", StringComparison.Ordinal) == true);
            Entries.Enqueue(exception == null && !unsafeFields ? formatter(state, null) : "private-diagnostic-leak");
            throw new InvalidOperationException("private-log-sink-failure");
        }
    }
}

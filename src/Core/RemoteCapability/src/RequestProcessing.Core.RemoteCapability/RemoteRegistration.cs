using System.Collections.Immutable;
using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace RequestProcessing.Core.RemoteCapability;

/// <summary>Explicit composition for the application's private communication surface.</summary>
public static class RemoteRegistration
{
    /// <summary>Registers one server and freezes all declarations before serving requests.</summary>
    /// <param name="services">Owning host's service collection.</param>
    /// <param name="environment">Environment shared with the enrolled authority.</param>
    /// <param name="server">Stable enrolled server identifier.</param>
    /// <param name="declare">Explicit application registrations.</param>
    /// <returns>The immutable server catalogue including its enrollment digest.</returns>
    public static RemoteCatalogue AddRemoteCapability(this IServiceCollection services, string environment,
        string server, Action<RemoteServer> declare)
    {
        if (services.Any(d => d.ServiceType == typeof(RemoteCatalogue)))
            throw new RemoteFailure(RemoteError.Conflict);
        var author = new RemoteServer(services);
        declare(author);
        var catalogue = author.Build(RemoteJson.Name(environment), RemoteJson.Name(server));
        services.AddSingleton(catalogue);
        return catalogue;
    }
}

/// <summary>Application declarations belonging to one registered server.</summary>
public sealed class RemoteServer
{
    private readonly IServiceCollection services;
    private readonly Dictionary<string, ImmutableArray<RemoteRoute>> applications = new(StringComparer.Ordinal);

    /// <summary>Starts declaration for the owning host.</summary>
    /// <param name="services">Service collection for scoped handlers.</param>
    internal RemoteServer(IServiceCollection services) => this.services = services;

    /// <summary>Declares one bounded application. Duplicate registrations are refused.</summary>
    /// <param name="application">Canonical application ID.</param>
    /// <param name="configure">Only explicitly registered contracts will be reachable.</param>
    public void AddApplication(string application, Action<RemoteApplication> configure)
    {
        RemoteJson.Name(application);
        if (applications.Count >= 64 || applications.ContainsKey(application))
            throw new RemoteFailure(RemoteError.Conflict);
        var app = new RemoteApplication(services, application);
        configure(app);
        applications.Add(application, app.Freeze());
    }

    /// <summary>Captures the declared operations and detaches them from the mutable builder.</summary>
    /// <param name="environment">Enrolled environment.</param>
    /// <param name="server">Enrolled server.</param>
    /// <returns>Immutable catalogue.</returns>
    internal RemoteCatalogue Build(string environment, string server) =>
        new(environment, server, applications.ToImmutableDictionary(StringComparer.Ordinal));
}

/// <summary>Groups the services exposed by one host miniapp.</summary>
public sealed class RemoteApplication
{
    private readonly IServiceCollection services;
    private readonly HashSet<string> serviceIds = new(StringComparer.Ordinal);
    private readonly List<RemoteRoute> routes = [];
    private readonly string application;
    private bool frozen;

    /// <summary>Collects only types explicitly supplied by the application.</summary>
    /// <param name="services">Application service registrations.</param>
    /// <param name="application">Application identity for sender registration.</param>
    internal RemoteApplication(IServiceCollection services, string application)
    {
        this.services = services;
        this.application = application;
    }

    /// <summary>Declares a nonempty service with a unique identifier in this application.</summary>
    /// <param name="serviceId">Stable, canonical service name shared with the approved callers.</param>
    /// <param name="configure">Typed operations and versions exposed by this service.</param>
    public void AddService(string serviceId, Action<RemoteService> configure)
    {
        RemoteJson.Name(serviceId);
        ArgumentNullException.ThrowIfNull(configure);
        if (frozen || serviceIds.Count >= 128 || !serviceIds.Add(serviceId))
            throw new RemoteFailure(RemoteError.Conflict);
        var service = new RemoteService(services, application, serviceId);
        configure(service);
        routes.AddRange(service.Freeze());
        if (routes.Count > 128)
            throw new RemoteFailure(RemoteError.Conflict);
    }

    /// <summary>Closes the application and orders its operations by service for discovery.</summary>
    /// <returns>Deterministic contracts within the application limit.</returns>
    internal ImmutableArray<RemoteRoute> Freeze()
    {
        if (frozen || routes.Count is 0 or > 128)
            throw new RemoteFailure(RemoteError.Invalid);
        frozen = true;
        return [.. routes.OrderBy(r => r.Description.ServiceId, StringComparer.Ordinal)];
    }
}

/// <summary>Declares typed operations and publishers belonging to a single service.</summary>
public sealed class RemoteService
{
    private readonly IServiceCollection services;
    private readonly string application;
    private readonly string serviceId;
    private readonly List<RemoteRoute> routes = [];
    private bool frozen;

    /// <summary>Scopes operation declarations and sender registrations to their service.</summary>
    /// <param name="services">Host service registrations.</param>
    /// <param name="application">Owning miniapp.</param>
    /// <param name="serviceId">Unique identifier inside the miniapp.</param>
    internal RemoteService(IServiceCollection services, string application, string serviceId)
    {
        this.services = services;
        this.application = application;
        this.serviceId = serviceId;
    }

    /// <summary>Declares one typed publisher backed by a registered transaction adapter.</summary>
    /// <typeparam name="T">Published facts.</typeparam>
    /// <typeparam name="TSender">Enlisted application sender.</typeparam>
    /// <param name="operation">Trigger name.</param>
    /// <param name="version">Trigger version.</param>
    /// <param name="kind">Start or referral.</param>
    public void Publishes<T, TSender>(string operation, int version, RestOperation kind)
        where TSender : class, IRemoteSender<T>
    {
        var description = new RemoteDescription(serviceId, operation, version, kind, RemoteJson.Schema<T>(), null, "publish", false);
        var grant = new RemoteGrant(application, serviceId, RemoteDirection.ToWorkflow, "publish", operation, version);
        Add(new RemoteRoute(description, null, null, provider => provider.GetRequiredKeyedService<TSender>(grant)));
        services.TryAddKeyedScoped<TSender>(grant);
    }

    /// <summary>Registers a read-only search or selected-record handler.</summary>
    /// <typeparam name="TIn">Filter or selected identifiers.</typeparam>
    /// <typeparam name="TOut">Authorized records.</typeparam>
    /// <typeparam name="THandler">Application query handler.</typeparam>
    /// <param name="operation">Query name.</param>
    /// <param name="version">Contract version.</param>
    /// <param name="kind">Search or selected read.</param>
    public void Query<TIn, TOut, THandler>(string operation, int version, RestOperation kind)
        where THandler : class, IRemoteHandler<TIn, TOut>
    {
        if (kind is not (RestOperation.Search or RestOperation.Selected))
            throw new RemoteFailure(RemoteError.Invalid);
        Register<TIn, TOut, THandler>(operation, version, kind, null);
    }

    /// <summary>Declares a mutation and a distinct read-only receipt reader.</summary>
    /// <typeparam name="TIn">Owner request with applicable preconditions.</typeparam>
    /// <typeparam name="TOut">Owner receipt.</typeparam>
    /// <typeparam name="THandler">Scoped owner write handler.</typeparam>
    /// <typeparam name="TReader">Scoped authoritative reader.</typeparam>
    /// <param name="operation">Command name.</param>
    /// <param name="version">Contract version.</param>
    /// <param name="kind">Declared mutation method.</param>
    public void Command<TIn, TOut, THandler, TReader>(string operation, int version, RestOperation kind)
        where THandler : class, IRemoteHandler<TIn, TOut>
        where TReader : class, IRemoteReceiptReader<TOut>
    {
        Register<TIn, TOut, THandler>(operation, version, kind, async (provider, request, ct) =>
        {
            var receipt = await provider.GetRequiredService<TReader>().ReadAsync(request, ct);
            if (receipt == null)
                throw new RemoteFailure(RemoteError.Pending);
            if (receipt.InputDigest != request.InputDigest || receipt.Key != request.Call.IdempotencyKey)
                throw new RemoteFailure(RemoteError.Conflict);
            return RemoteJson.Reply(receipt.Result);
        });
        services.TryAddScoped<TReader>();
    }

    private void Register<TIn, TOut, THandler>(string operation, int version, RestOperation kind, ReceiptRead? receipt)
        where THandler : class, IRemoteHandler<TIn, TOut>
    {
        var description = new RemoteDescription(serviceId, operation, version, kind, RemoteJson.Schema<TIn>(),
            RemoteJson.Schema<TOut>(), "invoke", receipt != null);
        Add(new RemoteRoute(description, async (provider, bytes, call, ct) =>
        {
            var input = RemoteJson.Read<TIn>(bytes);
            if (!bytes.AsSpan().SequenceEqual(RemoteJson.Write(input)))
                throw new RemoteFailure(RemoteError.Invalid);
            return RemoteJson.Reply(await provider.GetRequiredService<THandler>().HandleAsync(input, call, ct));
        }, receipt, null));
        services.TryAddScoped<THandler>();
    }

    private void Add(RemoteRoute route)
    {
        route.Description.Validate();
        if (frozen || routes.Count >= 128 || routes.Any(r => r.Description.Operation == route.Description.Operation &&
            r.Description.Version == route.Description.Version))
            throw new RemoteFailure(RemoteError.Conflict);
        routes.Add(route);
    }

    /// <summary>Closes declarations once and preserves deterministic ordering.</summary>
    /// <returns>One immutable nonempty service.</returns>
    internal ImmutableArray<RemoteRoute> Freeze()
    {
        if (routes.Count == 0 || frozen)
            throw new RemoteFailure(RemoteError.Invalid);
        frozen = true;
        return [.. routes.OrderBy(r => r.Description.Operation, StringComparer.Ordinal).ThenBy(r => r.Description.Version)];
    }
}

/// <summary>Dispatches only a declared operation.</summary>
/// <param name="provider">Current service scope.</param>
/// <param name="input">Canonical request bytes.</param>
/// <param name="call">Verified invocation metadata.</param>
/// <param name="ct">Request cancellation.</param>
/// <returns>Typed response bytes.</returns>
internal delegate Task<byte[]> HandlerCall(IServiceProvider provider, byte[] input, RemoteInvocation call, CancellationToken ct);

/// <summary>Dispatches an authorized read without resolving a write handler.</summary>
/// <param name="provider">Current service scope.</param>
/// <param name="request">Verified receipt lookup.</param>
/// <param name="ct">Request cancellation.</param>
/// <returns>Original verified result.</returns>
internal delegate Task<byte[]> ReceiptRead(IServiceProvider provider, ReceiptRequest request, CancellationToken ct);

/// <summary>Stores the locally registered delegates separately from the discoverable data.</summary>
/// <param name="Description">Public contract.</param>
/// <param name="Invoke">Input reader and handler for inbound calls.</param>
/// <param name="Lookup">Authoritative receipt reader for commands.</param>
/// <param name="Sender">Outbound transaction adapter resolver.</param>
internal sealed record RemoteRoute(RemoteDescription Description, HandlerCall? Invoke, ReceiptRead? Lookup,
    Func<IServiceProvider, object>? Sender);

/// <summary>Immutable server declarations with no implicit reflection-based discovery.</summary>
public sealed class RemoteCatalogue
{
    private readonly ImmutableDictionary<string, RemoteManifest.Document> manifests;

    /// <summary>Gets all explicitly declared per-application endpoints.</summary>
    internal ImmutableDictionary<string, ImmutableArray<RemoteRoute>> Applications
    {
        get;
    }

    /// <summary>Gets the server fingerprint to predeclare on both sides of enrollment.</summary>
    public string Digest
    {
        get;
    }

    /// <summary>Captures independently addressable application views.</summary>
    /// <param name="environment">Deployment environment.</param>
    /// <param name="server">Canonical server.</param>
    /// <param name="applications">Local, explicit declarations.</param>
    internal RemoteCatalogue(string environment, string server, ImmutableDictionary<string, ImmutableArray<RemoteRoute>> applications)
    {
        if (applications.Count == 0)
            throw new RemoteFailure(RemoteError.Invalid);
        Applications = applications;
        var sets = applications.ToDictionary(p => p.Key, p => p.Value.Select(r => r.Description).ToImmutableArray());
        var hashes = sets.ToDictionary(p => p.Key, p => RemoteManifest.Leaf(p.Key, p.Value));
        Digest = RemoteManifest.Commit(environment, server, hashes.Values);
        manifests = sets.ToImmutableDictionary(p => p.Key, p => new RemoteManifest.Document(1, environment, server, p.Key,
            p.Value, [.. hashes.Where(h => h.Key != p.Key).Select(h => h.Value).Order(StringComparer.Ordinal)]));
        foreach (var manifest in manifests.Values)
            _ = RemoteJson.Write(manifest);
    }

    /// <summary>Reads the application declaration for an enrolled installation.</summary>
    /// <param name="trust">Business host enrollment.</param>
    /// <param name="application">Requested application.</param>
    /// <returns>Verified application document for authenticated discovery.</returns>
    internal RemoteManifest.Document Document(RemoteTrust trust, string application)
    {
        if (trust.Side != RemoteSide.Business || trust.ManifestDigest != Digest ||
            !manifests.TryGetValue(application, out var data) || data.Environment != trust.Environment || data.Server != trust.Server)
            throw new RemoteFailure(RemoteError.Forbidden);
        return data;
    }

    /// <summary>Resolves a sender by application, service, name, version and CLR type inside the caller's scope.</summary>
    /// <typeparam name="T">Trigger facts.</typeparam>
    /// <param name="services">Owner's current service scope.</param>
    /// <param name="trust">Current business-side authority.</param>
    /// <param name="application">Declaring application.</param>
    /// <param name="serviceId">Publishing service in the application.</param>
    /// <param name="operation">Registered trigger.</param>
    /// <param name="version">Exact installed version.</param>
    /// <returns>An adapter retaining caller ownership of the transaction.</returns>
    public IRemoteSender<T> Publisher<T>(IServiceProvider services, RemoteTrust trust, string application,
        string serviceId, string operation, int version)
    {
        if (!ReferenceEquals(services.GetService<RemoteCatalogue>(), this))
            throw new RemoteFailure(RemoteError.Forbidden);
        _ = Document(trust, application);
        RemoteJson.Name(serviceId);
        var route = Applications[application].SingleOrDefault(r => r.Description.ServiceId == serviceId &&
            r.Description.Operation == operation && r.Description.Version == version);
        var grant = new RemoteGrant(application, serviceId, RemoteDirection.ToWorkflow, "publish", operation, version);
        trust.Demand(grant);
        if (route?.Sender?.Invoke(services) is not IRemoteSender<T> sender || route.Description.InputSchema != RemoteJson.Schema<T>())
            throw new RemoteFailure(RemoteError.Invalid);
        return new Enlisted<T>(trust, grant, sender);
    }

    private sealed class Enlisted<T>(RemoteTrust trust, RemoteGrant grant, IRemoteSender<T> sender) : IRemoteSender<T>
    {
        /// <inheritdoc />
        public async Task StageAsync(T input, RemotePublication publication, DbTransaction transaction, CancellationToken cancellationToken)
        {
            trust.Demand(grant);
            RemoteDispatcher.ValidatePublication(publication);
            if (transaction.Connection?.State != System.Data.ConnectionState.Open)
                throw new RemoteFailure(RemoteError.Invalid);
            _ = RemoteJson.Write(input);
            await sender.StageAsync(input, publication, transaction, cancellationToken);
        }
    }
}

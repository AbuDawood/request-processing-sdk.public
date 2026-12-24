using System.Data.Common;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace RequestProcessing.Core.RemoteCapability.UnitTests.Contracts;

/// <summary>Checks discovery and identity using real declared types and literal protocol documents.</summary>
public sealed class RegistrationTests
{
    private sealed record Input(Guid Id, int Revision, Guid? Manager);
    private sealed record Result(Guid Id, long Revision);
    private sealed record Page(IReadOnlyList<Guid> Items, bool HasMore);
    private sealed class Command : IRemoteHandler<Input, Result>, IRemoteReceiptReader<Result>
    {
        public Task<Result> HandleAsync(Input input, RemoteInvocation call, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Discovery cannot dispatch.");
        public Task<ReceiptLookup<Result>?> ReadAsync(ReceiptRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Discovery cannot read a receipt.");
    }

    private sealed class Search : IRemoteHandler<Input, Page>
    {
        public Task<Page> HandleAsync(Input input, RemoteInvocation call, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Discovery cannot search.");
    }

    private sealed class Sender : IRemoteSender<Input>
    {
        public Task StageAsync(Input input, RemotePublication publication, DbTransaction transaction, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Discovery cannot stage work.");
    }

    private static void Declare(RemoteApplication app) => app.AddService("requests", Register);

    private static void Register(RemoteService app)
    {
        app.Publishes<Input, Sender>("presence.referred", 1, RestOperation.Referral);
        app.Command<Input, Result, Command, Command>("request.approve", 1, RestOperation.Execute);
        app.Query<Input, Page, Search>("request.search", 1, RestOperation.Search);
    }

    private static RemoteCatalogue Server(string server = "people", bool reverse = false) =>
        new ServiceCollection().AddRemoteCapability("test", server, host =>
        {
            foreach (var app in reverse ? new[] { "leave", "attendance" } : new[] { "attendance", "leave" })
                host.AddApplication(app, Declare);
        });

    private static RemoteTrust Trust(RemoteCatalogue catalogue) => new(Directory.CreateTempSubdirectory("rc-manifest-").FullName,
        new EphemeralDataProtectionProvider(), RemoteSide.Business, "test", "people", new Uri("https://workflow.example/"),
        new Uri("https://people.example/"), [new("attendance", null, RemoteDirection.ToBusiness, "manifest", "manifest", 1)], catalogue.Digest);

    /// <summary>Same operation names in two applications preserve a stable, server-scoped fingerprint.</summary>
    [Fact]
    public void DeclarationOrderCannotAffectScope()
    {
        var first = Server();
        Assert.Equal(first.Digest, Server(reverse: true).Digest);
        Assert.NotEqual(first.Digest, Server("finance").Digest);
        var trust = Trust(first);
        var view = first.Document(trust, "attendance");
        var bytes = RemoteJson.Write(view);
        var copy = new RemoteManifest(RemoteJson.Read<RemoteManifest.Document>(bytes), trust, "attendance");
        Assert.Equal(first.Digest, copy.Digest);
        Assert.Single(view.Siblings);
        Assert.DoesNotContain("leave", System.Text.Encoding.UTF8.GetString(bytes));
        var command = copy.Operations.Single(o => o.Receipt);
        Assert.Equal("requests", command.ServiceId);
        Assert.Equal("request.approve", command.Operation);
        Assert.Equal("invoke", command.Grant);
        Assert.Contains("revision", command.InputSchema);
        Assert.Contains("uuid", command.InputSchema);
        Assert.Contains("array", copy.Operations.Single(d => d.Kind == RestOperation.Search).ResultSchema);
        Assert.Null(copy.Operations.Single(d => d.Kind == RestOperation.Referral).ResultSchema);
        Assert.Throws<RemoteFailure>(() => new RemoteManifest(view, trust, "leave"));
        Assert.Throws<RemoteFailure>(() => new RemoteManifest(view with { Protocol = 2 }, trust, "attendance"));
        Assert.Throws<RemoteFailure>(() => new RemoteManifest(view with { Siblings = [] }, trust, "attendance"));
        Assert.Throws<RemoteFailure>(() => new RemoteManifest(view with { Operations = [command, command] }, trust, "attendance"));
    }

    /// <summary>Identical CLR types still require distinct owner registrations in the correct container.</summary>
    [Fact]
    public void SendersAreScopedByGrantAndProvider()
    {
        var services = new ServiceCollection();
        var catalogue = services.AddRemoteCapability("test", "people", host =>
        {
            host.AddApplication("attendance", app =>
            {
                Declare(app);
                app.AddService("exceptions", Register);
            });
            host.AddApplication("leave", Declare);
        });
        using var root = services.BuildServiceProvider(validateScopes: true);
        using var scope = root.CreateScope();
        var owner = scope.ServiceProvider;
        var key = new RemoteGrant("attendance", "requests", RemoteDirection.ToWorkflow, "publish", "presence.referred", 1);
        var sender = owner.GetRequiredKeyedService<Sender>(key);
        Assert.Same(sender, owner.GetRequiredKeyedService<Sender>(key));
        Assert.NotSame(sender, owner.GetRequiredKeyedService<Sender>(key with
        {
            Application = "leave"
        }));
        Assert.NotSame(sender, owner.GetRequiredKeyedService<Sender>(key with
        {
            ServiceId = "exceptions"
        }));
        Assert.Null(owner.GetKeyedService<Sender>(key with
        {
            ServiceId = "unknown"
        }));
        Assert.Null(owner.GetService<Sender>());
        using var foreign = new ServiceCollection().BuildServiceProvider();
        Assert.Equal(RemoteError.Forbidden, Assert.Throws<RemoteFailure>(() =>
            catalogue.Publisher<Input>(foreign, Trust(catalogue), "attendance", "requests", "presence.referred", 1)).Error);
    }

    private sealed record Narrow(int Revision, int? Limit);
    private sealed record Wide(long Revision, long? Limit);

    /// <summary>Incompatible scalar readers must fail before the owner can accept a mutation.</summary>
    [Fact]
    public void ScalarWidthsArePartOfTheApprovedReader()
    {
        var description = new RemoteDescription("requests", "request.approve", 1, RestOperation.Execute,
            RemoteJson.Schema<int>(), RemoteJson.Schema<long>(), "invoke", true);
        var caller = new RemoteCaller("test", "people", "attendance", description.ServiceId, description.Operation, 1);
        var pin = new RemotePin(caller, new Uri("https://people.example/"), new string('a', 64), description.Digest, 1, "owner");
        _ = new RemoteBinding<int, long>(pin, description);
        Assert.Throws<RemoteFailure>(() => new RemoteBinding<long, long>(pin, description));
        Assert.Throws<RemoteFailure>(() => new RemoteBinding<int, int>(pin, description));
        Assert.NotEqual(RemoteJson.Schema<Narrow>(), RemoteJson.Schema<Wide>());
        Assert.NotEqual(RemoteJson.Schema<int?>(), RemoteJson.Schema<long?>());
        Assert.NotEqual(RemoteJson.Schema<float>(), RemoteJson.Schema<double>());
        Assert.NotEqual(RemoteJson.Schema<decimal>(), RemoteJson.Schema<double>());
        Assert.NotEqual(RemoteJson.Schema<DateTime>(), RemoteJson.Schema<DateTimeOffset>());
    }

    /// <summary>Restoring the host ledger cannot change the meaning of a version or an existing revision.</summary>
    [Fact]
    public void HistoryRequiresExactCoordinatesAndCanonicalDestination()
    {
        var caller = new RemoteCaller("test", "people", "attendance", "requests", "request.approve", 1);
        var pin = new RemotePin(caller, new Uri("https://people.example/"), new string('a', 64), new string('b', 64), 1, "owner");
        var history = new RemoteBindings([pin, pin, pin with { Revision = 2 }]);
        Assert.Equal(pin, history.At(caller, 1));
        Assert.Null(history.At(caller with
        {
            Application = "leave"
        }, 1));
        var sibling = caller with
        {
            ServiceId = "exceptions"
        };
        Assert.Null(history.At(sibling, 1));
        var separate = pin with
        {
            Caller = sibling,
            Contract = new string('d', 64)
        };
        Assert.Equal(separate, new RemoteBindings([pin, separate]).At(sibling, 1));
        Assert.Throws<RemoteFailure>(() => new RemoteBindings([pin with { Caller = caller with { ServiceId = "" } }]));
        Assert.Null(history.At(caller, 3));
        Assert.Throws<RemoteFailure>(() => new RemoteBindings([pin, pin with { Publisher = "second" }]));
        Assert.Throws<RemoteFailure>(() => new RemoteBindings([pin, pin with { Revision = 2, Contract = new string('c', 64) }]));
        Assert.Throws<RemoteFailure>(() => new RemoteBindings([pin with { Revision = -1 }]));
        Assert.Throws<RemoteFailure>(() => new RemoteBindings([pin with { Address = new Uri("https://people.example") }]));
        Assert.Throws<RemoteTrustException>(() => new RemoteBindings([pin with { Address = new Uri("https://other@people.example/") }]));
    }

    /// <summary>Changed schema, verb or recovery terms cannot inherit an enrollment.</summary>
    [Fact]
    public void UnverifiedSchemaCannotSelectAnOperation()
    {
        var catalogue = Server();
        var trust = Trust(catalogue);
        var view = catalogue.Document(trust, "attendance");
        int index = view.Operations.IndexOf(view.Operations.Single(o => o.Receipt));
        var item = view.Operations[index];
        foreach (var modified in new[]
        {
            item with { ServiceId = "exceptions" }, item with { ServiceId = "" }, item with { Version = 2 }, item with { Kind = RestOperation.Delete }, item with { Receipt = false },
            item with { InputSchema = RemoteJson.Schema<Result>() }, item with { ResultSchema = null },
            item with { InputSchema = """{"type":"object","properties":{"v":{"$ref":"https://not-fetched.invalid"}}}""" },
            item with { ResultSchema = """{"type":"object","$type":"not-executable"}""" },
            item with { Grant = "publish" }, item with { InputSchema = new string('a', 16385) }
        })
        {
            var changed = view with
            {
                Operations = view.Operations.SetItem(index, modified)
            };
            Assert.Throws<RemoteFailure>(() => new RemoteManifest(changed, trust, "attendance"));
        }
        Assert.Throws<RemoteFailure>(() => RemoteJson.Read<RemoteCall>("""{"subject":"a","subject":"b"}"""u8.ToArray()));
        Assert.Throws<RemoteFailure>(() => RemoteJson.Read<Input>(new byte[RemoteJson.Limit + 1]));
    }

    /// <summary>Only canonical, unique service declarations with operations can reach a catalogue.</summary>
    [Fact]
    public void MiniappRejectsMissingDuplicateAndLateServices()
    {
        static RemoteCatalogue Build(Action<RemoteApplication> configure) =>
            new ServiceCollection().AddRemoteCapability("test", "people", s => s.AddApplication("attendance", configure));

        Assert.Throws<RemoteFailure>(() => Build(_ => { }));
        Assert.Throws<RemoteFailure>(() => Build(a => a.AddService("empty", _ => { })));
        foreach (var id in new[] { null!, "", " ", "Requests", "a/b", "requests..v1", new string('x', 129) })
            Assert.Throws<RemoteFailure>(() => Build(a => a.AddService(id, Register)));
        Assert.Equal(RemoteError.Conflict, Assert.Throws<RemoteFailure>(() => Build(a =>
        {
            Declare(a);
            a.AddService("requests", _ => throw new InvalidOperationException("Duplicate callback ran."));
        })).Error);

        RemoteApplication? app = null;
        RemoteService? service = null;
        Build(a =>
        {
            app = a;
            a.AddService("requests", s =>
            {
                service = s;
                Register(s);
            });
        });
        Assert.Throws<RemoteFailure>(() => app!.AddService("late", Register));
        Assert.Throws<RemoteFailure>(() => service!.Query<Input, Page, Search>("late", 1, RestOperation.Search));
    }

    /// <summary>Checks canonical ordering and independent digests for identical operations in sibling services.</summary>
    [Fact]
    public void ServiceIsPartOfDiscoveryAndVersionIdentity()
    {
        static RemoteCatalogue Build(params string[] ids) =>
            new ServiceCollection().AddRemoteCapability("test", "people", s => s.AddApplication("attendance", a =>
            {
                foreach (string id in ids)
                    a.AddService(id, service =>
                    {
                        service.Query<Input, Page, Search>("search", 2, RestOperation.Search);
                        service.Query<Input, Page, Search>("search", 1, RestOperation.Search);
                    });
            }));
        var first = Build("requests", "exceptions");
        Assert.Equal(first.Digest, Build("exceptions", "requests").Digest);
        Assert.NotEqual(first.Digest, Build("requests", "other").Digest);
        var view = first.Document(Trust(first), "attendance");
        Assert.Equal(["exceptions", "exceptions", "requests", "requests"], view.Operations.Select(o => o.ServiceId));
        Assert.Equal([1, 2, 1, 2], view.Operations.Select(o => o.Version));
        Assert.Equal(4, view.Operations.Select(o => o.Digest).Distinct().Count());
    }

    /// <summary>Refuses conflicting names, invalid contracts and scope changes at registration.</summary>
    [Fact]
    public void OnlyDeclaredKindsAndDistinctNamesCanBeMounted()
    {
        static void Invalid(Action<RemoteService> action) =>
            Assert.Throws<RemoteFailure>(() => new ServiceCollection().AddRemoteCapability("test", "people",
                server => server.AddApplication("attendance", app => app.AddService("requests", action))));
        Invalid(a => { Register(a); Register(a); });
        Invalid(a => { Register(a); a.Publishes<Input, Sender>("request.approve", 1, RestOperation.Start); });
        Invalid(a => a.Publishes<Input, Sender>("post", 1, RestOperation.Create));
        Invalid(a => a.Query<Input, Page, Search>("q", 1, RestOperation.Delete));
        Invalid(a => a.Command<Input, Result, Command, Command>("change", 1, RestOperation.Selected));
        Invalid(a => a.Query<Input, Page, Search>("q", 0, RestOperation.Search));
        Invalid(a => a.Query<Input, Page, Search>("other/path", 1, RestOperation.Search));
        Invalid(a => a.Query<Input, Page, Search>("Unstable", 1, RestOperation.Search));
        var services = new ServiceCollection();
        services.AddRemoteCapability("test", "people", host => host.AddApplication("attendance", Declare));
        Assert.Throws<RemoteFailure>(() => services.AddRemoteCapability("test", "people", _ => { }));
    }
}

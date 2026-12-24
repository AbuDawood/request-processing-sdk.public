using System.Transactions;
using Microsoft.Extensions.DependencyInjection;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Operations;
using Xunit;
using Handler = RequestProcessing.Core.Workflow.Operations.ILocalEntryHandler<string, string>;
using Query = RequestProcessing.Core.Workflow.Operations.ILocalReceiptQuery<string>;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Embedded;

/// <summary>Exercises the embedded consumer against independently composed host scopes.</summary>
public sealed class ClientHostTests
{
    /// <summary>Verifies identical code and configuration pins with the public host's original typed readers.</summary>
    /// <returns>Completion after both consumers validate their own DI lifetimes.</returns>
    [Fact]
    public async Task BothDeclarationsPreserveTheInstalledOperation()
    {
        var code = ClientHost.Create(false);
        var json = ClientHost.Create(true);
        Assert.Equal(code.Registration.Descriptor.Encode(), json.Registration.Descriptor.Encode());
        Assert.Equal(code.Profile.Manifest.Encode(), json.Profile.Manifest.Encode());
        Assert.Equal(code.Plan.Graph.Digest, json.Plan.Graph.Digest);
        foreach (var host in new[] { code, json })
        {
            var descriptor = host.Registration.Descriptor;
            Assert.Same(descriptor, host.Profile.Descriptor);
            Assert.Same(descriptor, host.Plan.Descriptor);
            Assert.Equal(new EntryTransaction("noEnlistment"), Assert.Single(descriptor.Delivery.Transactions));
            Assert.NotEqual(descriptor.Delivery.Connector, descriptor.Evidence.ReceiptQuery);
            await host.VerifyAsync();
        }
    }

    /// <summary>Rejects mixing two installations with the same portable pin before opening a service scope.</summary>
    /// <returns>Completion after challenging each independently supplied dependency.</returns>
    [Fact]
    public async Task MatchingDigestsCannotSubstituteAnotherHostsReaders()
    {
        var first = ClientHost.Create(false);
        var other = ClientHost.Create(true);
        Assert.Equal(first.Registration.Descriptor.Reference, other.Registration.Descriptor.Reference);
        Assert.NotSame(first.Registration.Descriptor, other.Registration.Descriptor);
        foreach (var mixed in new[]
        {
            first with { Profile = other.Profile }, first with { Plan = other.Plan },
            first with { Registration = other.Registration }, first with { Registry = other.Registry }
        })
        {
            var failure = await Assert.ThrowsAsync<BindingFailure>(() => mixed.BindAsync(() => throw new InvalidOperationException()));
            Assert.Equal("wrong-host", failure.Code);
        }
    }

    /// <summary>Rejects an ambient transaction before creating services and leaves it with its caller.</summary>
    /// <returns>Completion with the original transaction still active.</returns>
    [Fact]
    public async Task IndependentDeliveryCannotJoinOrSuppressTheCallerTransaction()
    {
        var host = ClientHost.Create(false);
        using var scope = new TransactionScope(TransactionScopeOption.RequiresNew, TransactionScopeAsyncFlowOption.Enabled);
        var current = Transaction.Current!;
        var failure = await Assert.ThrowsAsync<BindingFailure>(() => host.BindAsync(() => throw new InvalidOperationException()));
        Assert.Equal("unsupported-execution", failure.Code);
        Assert.Same(current, Transaction.Current);
        Assert.Equal(TransactionStatus.Active, current.TransactionInformation.Status);
    }

    /// <summary>Checks both roles inside the live provider and closes the validation scope on all outcomes.</summary>
    /// <param name="scenario">One controlled change to the installed service set.</param>
    /// <param name="expected">Expected refusal, or null for a healthy validation.</param>
    /// <returns>Completion after observing disposal before closing the root.</returns>
    [Theory]
    [InlineData("valid", null)]
    [InlineData("missing-registry", "service-count")]
    [InlineData("duplicate-registry", "service-count")]
    [InlineData("foreign-registry", "wrong-host")]
    [InlineData("missing-handler", "service-count")]
    [InlineData("duplicate-handler", "service-count")]
    [InlineData("missing-query", "service-count")]
    [InlineData("duplicate-query", "service-count")]
    [InlineData("wrong-handler", "binding-mismatch")]
    [InlineData("wrong-connector", "binding-mismatch")]
    [InlineData("wrong-query", "binding-mismatch")]
    [InlineData("dual-role", "binding-mismatch")]
    [InlineData("dual-query", "binding-mismatch")]
    [InlineData("resolution-failed", "service-unavailable")]
    public async Task ValidationRequiresSeparateExactRolesAndDisposesTheScope(string scenario, string? expected)
    {
        var host = ClientHost.Create(true);
        var services = new ServiceCollection();
        if (scenario != "missing-registry")
        {
            services.AddSingleton(scenario == "foreign-registry"
                ? new ServiceRegistry(host.Registry.Scope, [host.Registration.Binding]) : host.Registry);
        }
        if (scenario == "duplicate-registry")
        {
            services.AddSingleton(host.Registry);
        }
        InstallRoles(services, host.Registration.Descriptor, scenario);
        var closed = 0;
        services.AddScoped(_ => new LifetimeProbe(() => closed++));
        services.AddScoped<object>(_ => throw new InvalidOperationException("Unrelated dependency resolved"));
        await using var root = services.BuildServiceProvider(validateScopes: true);
        var opened = 0;
        (IServiceProvider, IAsyncDisposable) Open()
        {
            var scope = root.CreateAsyncScope();
            opened++;
            _ = scope.ServiceProvider.GetRequiredService<LifetimeProbe>();
            return (scope.ServiceProvider, scope);
        }
        if (expected == null)
        {
            Assert.NotNull(await host.BindAsync(Open));
        }
        else
        {
            var failure = await Assert.ThrowsAsync<BindingFailure>(() => host.BindAsync(Open));
            Assert.Equal(expected, failure.Code);
            Assert.Null(failure.InnerException);
            Assert.DoesNotContain("private", failure.ToString());
        }
        Assert.Equal(1, opened);
        Assert.Equal(opened, closed);
    }

    private static void InstallRoles(IServiceCollection services, EntryBindingDescriptor entry, string scenario)
    {
        CapabilityRef Pin(string fault, CapabilityRef installed) => scenario == fault
            ? new(installed.Id, installed.Version, new string(installed.Digest[0] == 'a' ? 'b' : 'a', 64)) : installed;
        var handler = Pin("wrong-handler", entry.Delivery.Handler);
        var connector = Pin("wrong-connector", entry.Delivery.Connector);
        var query = Pin("wrong-query", entry.Evidence.ReceiptQuery!);
        services.AddScoped(_ => new DualRole(handler, connector, query));
        if (scenario != "missing-handler")
        {
            services.AddScoped<Handler>(provider => scenario == "dual-role"
                ? provider.GetRequiredService<DualRole>() : new Mutation(handler, connector));
        }
        if (scenario == "duplicate-handler")
        {
            services.AddScoped<Handler>(_ => new Mutation(handler, connector));
        }
        if (scenario != "missing-query")
        {
            services.AddScoped<Query>(provider => scenario switch
            {
                "dual-role" or "dual-query" => provider.GetRequiredService<DualRole>(),
                "resolution-failed" => throw new InvalidOperationException("private-diagnostic"),
                _ => new Lookup(query)
            });
        }
        if (scenario == "duplicate-query")
        {
            services.AddScoped<Query>(_ => new Lookup(query));
        }
    }

    private sealed class LifetimeProbe(Action close) : IAsyncDisposable
    {
        /// <summary>Records disposal of the actual scoped dependency.</summary>
        /// <returns>Completed disposal.</returns>
        public ValueTask DisposeAsync()
        {
            close();
            return ValueTask.CompletedTask;
        }
    }

    private class Mutation(CapabilityRef handler, CapabilityRef connector) : Handler
    {
        /// <summary>Reports the selected handler revision.</summary>
        public CapabilityRef Handler => handler;

        /// <summary>Reports the selected service connector revision.</summary>
        public CapabilityRef Connector => connector;

        /// <summary>Fails if validation attempts to debit an account.</summary>
        /// <param name="context">Unexpected mutation context.</param>
        /// <param name="input">Unexpected business input.</param>
        /// <param name="cancellationToken">Unexpected deadline.</param>
        /// <returns>No receipt during validation.</returns>
        public Task<LocalEntryReceipt<string>?> InvokeAsync(LocalEntryInvocation context, string input,
            CancellationToken cancellationToken) => throw new InvalidOperationException();
    }

    private sealed class Lookup(CapabilityRef reader) : Query
    {
        /// <summary>Reports the selected lookup revision.</summary>
        public CapabilityRef Reader => reader;

        /// <summary>Fails if validation attempts to read a business receipt.</summary>
        /// <param name="context">Unexpected lookup context.</param>
        /// <param name="cancellationToken">Unexpected deadline.</param>
        /// <returns>No receipt during validation.</returns>
        public Task<LocalEntryReceipt<string>?> LookupAsync(LocalEntryInvocation context,
            CancellationToken cancellationToken) => throw new InvalidOperationException();
    }

    private sealed class DualRole(CapabilityRef handler, CapabilityRef connector, CapabilityRef query)
        : Mutation(handler, connector), Query
    {
        /// <summary>Claims a lookup revision on the same service as the mutation.</summary>
        public CapabilityRef Reader => query;

        /// <summary>Fails if the host permits this combined service to read a receipt.</summary>
        /// <param name="context">Unexpected lookup context.</param>
        /// <param name="cancellationToken">Unexpected deadline.</param>
        /// <returns>No receipt during validation.</returns>
        public Task<LocalEntryReceipt<string>?> LookupAsync(LocalEntryInvocation context,
            CancellationToken cancellationToken) => throw new InvalidOperationException();
    }
}

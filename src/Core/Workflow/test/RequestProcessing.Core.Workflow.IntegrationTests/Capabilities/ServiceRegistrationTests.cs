using Microsoft.Extensions.DependencyInjection;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Releases;
using Xunit;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Capabilities;

/// <summary>Exercises real .NET scoped services without starting an engine or invoking a business method.</summary>
public sealed class ServiceRegistrationTests
{
    private static readonly ReleaseScope Catalog = new("test", "shared");
    private static readonly CapabilityRef Old = new("router", 2, new string('a', 64));
    private static readonly CapabilityRef Current = new("router", 3, new string('b', 64));
    private static readonly ServiceContract Contract = new("review.route", 2, "entry",
        new WorkflowDataContract<string>("arguments", 1, WorkflowDataRole.OperationInput, [],
            _ => new Dictionary<string, object?>(), _ => ""),
        [new("assigned", new WorkflowDataContract<string>("receipt", 1, WorkflowDataRole.OperationResult, [],
            _ => new Dictionary<string, object?>(), _ => ""))]);

    /// <summary>Resolves both versions in independent hosts and scopes with matching service identities.</summary>
    /// <returns>Completion after both roots have disposed their independent scoped adapters.</returns>
    [Fact]
    public async Task TwoHostsAndMultipleScopesStayIsolated()
    {
        using var first = Build(Services());
        using var second = Build(Services());
        var results = await Task.WhenAll(Task.Run(() => Exercise(first)), Task.Run(() => Exercise(second)));
        Assert.NotSame(results[0], results[1]);
        using var other = second.CreateScope();
        var wrong = new BindingValidator(first.GetRequiredService<ServiceRegistry>());
        Assert.Equal("wrong-host", Assert.Throws<BindingFailure>(() =>
            wrong.Validate(other.ServiceProvider, Plan(Old))).Code);
        Assert.Throws<BindingFailure>(() => wrong.Validate(first, Plan(Old)));
        Assert.All(results, counter =>
        {
            Assert.Equal(0, counter.Invoked);
            Assert.Equal(3, counter.Created);
            Assert.Equal(counter.Created, counter.Disposed);
        });
    }

    /// <summary>Verifies old pins in a rebuilt host, an absent or changed deployment and a restored host.</summary>
    [Fact]
    public void HistoricalResolutionRequiresAllOriginalMetadata()
    {
        HostManifestRef pin;
        using (var original = Build(Services(includeCurrent: false)))
        using (var scope = original.CreateScope())
        {
            var registry = original.GetRequiredService<ServiceRegistry>();
            pin = new BindingValidator(registry).Validate(scope.ServiceProvider, Plan(Old)).Reference;
        }
        using (var missing = Build(Services(includeOld: false)))
        {
            Refuse(missing, Plan(Old), pin, "missing-binding");
        }
        var changed = Services(includeOld: false);
        changed.AddSingleton(ServiceBinding.For<Older>(new(Old.Id, Old.Version, Current.Digest), Contract));
        using (var drifted = Build(changed))
        {
            Refuse(drifted, Plan(Old), pin, "binding-mismatch");
        }
        using var restored = Build(Services());
        Refuse(restored, Plan(Current), pin, "manifest-mismatch");
        Refuse(restored, Plan(Old), pin with
        {
            Digest = Current.Digest
        }, "manifest-mismatch");
        Refuse(restored, Plan(Old), pin with
        {
            Scope = new("other", "shared")
        }, "manifest-mismatch");
        using var fresh = restored.CreateScope();
        var host = restored.GetRequiredService<ServiceRegistry>();
        var service = host.Resolve<Older>(fresh.ServiceProvider, Plan(Old), pin, "route");
        var latest = new BindingValidator(host).Validate(fresh.ServiceProvider, Plan(Current));
        Assert.IsType<Newer>(host.Resolve<Router>(fresh.ServiceProvider, Plan(Current), latest.Reference, "route"));
        Assert.Same(service, host.Resolve<Router>(fresh.ServiceProvider, Plan(Old), pin, "route"));
        Assert.Throws<BindingFailure>(() => host.Resolve<Newer>(fresh.ServiceProvider, Plan(Old), pin, "route"));
        Assert.Throws<BindingFailure>(() => host.Resolve<Router>(fresh.ServiceProvider, Plan(Old), pin, "other"));
    }

    /// <summary>Blocks an unconstructable service, ambiguous registration and failures without disclosing details.</summary>
    /// <param name="problem">Fault injected into the existing .NET service collection.</param>
    /// <param name="code">Expected safe reason.</param>
    [Theory]
    [InlineData("missing", "service-count")]
    [InlineData("duplicate", "service-count")]
    [InlineData("factory", "service-unavailable")]
    public void NoLastRegistrationWinsOrFailedFactoryEscape(string problem, string code)
    {
        var services = Services(includeOld: false);
        services.AddSingleton(ServiceBinding.For<Older>(Old, Contract));
        if (problem == "duplicate")
        {
            services.AddScoped(s => new Older(s.GetRequiredService<Counter>()));
            services.AddScoped(s => new Older(s.GetRequiredService<Counter>()));
        }
        if (problem == "factory")
        {
            services.AddScoped<Older>(_ => throw new InvalidOperationException("sensitive-factory-message"));
        }
        using var provider = Build(services);
        using var scope = provider.CreateScope();
        var registry = provider.GetRequiredService<ServiceRegistry>();
        var validator = new BindingValidator(registry);
        var error = Assert.Throws<BindingFailure>(() => validator.Validate(scope.ServiceProvider, Plan(Old)));
        Assert.Equal(code, error.Code);
        Assert.DoesNotContain("sensitive-factory-message", error.ToString());
        Assert.Null(error.InnerException);
        Assert.Equal(0, provider.GetRequiredService<Counter>().Invoked);
    }

    /// <summary>Ensures that a later missing link prevents even an earlier valid adapter from being constructed.</summary>
    [Fact]
    public void WholeMetadataCheckPrecedesAnyServiceLookup()
    {
        using var provider = Build(Services());
        using var scope = provider.CreateScope();
        var original = Plan(Old);
        var plan = new BindingPlan("host", 1, original.Profile, original.Selection,
            [new("z", Contract), new("route", Contract), new("x", Contract)], original.Links.Values);
        var validator = new BindingValidator(provider.GetRequiredService<ServiceRegistry>());
        var error = Assert.Throws<BindingFailure>(() => validator.Validate(scope.ServiceProvider, plan));
        Assert.Equal(("missing-binding", "/slots/x"), (error.Code, error.Path));
        Assert.Equal(0, provider.GetRequiredService<Counter>().Created);
    }

    private static Counter Exercise(ServiceProvider provider)
    {
        var registry = provider.GetRequiredService<ServiceRegistry>();
        var plan = Plan(Old);
        HostManifest manifest;
        Older previous;
        using (var scope = provider.CreateScope())
        {
            var services = scope.ServiceProvider;
            var validator = new BindingValidator(registry);
            manifest = validator.Validate(services, plan);
            previous = registry.Resolve<Older>(services, plan, manifest.Reference, "route");
            Assert.Same(services.GetRequiredService<Older>(), previous);
            var next = validator.Validate(services, Plan(Current));
            Assert.Same(services.GetRequiredService<Newer>(),
                registry.Resolve<Router>(services, Plan(Current), next.Reference, "route"));
        }
        using (var scope = provider.CreateScope())
        {
            var instance = registry.Resolve<Router>(scope.ServiceProvider, plan, manifest.Reference, "route");
            Assert.NotSame(previous, instance);
        }
        return provider.GetRequiredService<Counter>();
    }

    private static void Refuse(ServiceProvider host, BindingPlan plan, HostManifestRef pin, string code)
    {
        using var scope = host.CreateScope();
        var registry = host.GetRequiredService<ServiceRegistry>();
        Assert.Equal(code, Assert.Throws<BindingFailure>(() =>
            registry.Resolve<Router>(scope.ServiceProvider, plan, pin, "route")).Code);
        Assert.Equal(0, host.GetRequiredService<Counter>().Created);
    }

    private static BindingPlan Plan(CapabilityRef binding)
    {
        var route = new ReleaseRouteKey(Catalog, "article", "review", "standard");
        var approval = new SlotApproval(Contract, new("route", binding, []));
        var profile = new BindingProfile("review", binding.Version, route, [approval]);
        var rule = new SelectionRule("review", binding.Version, route, new("article", binding.Version), profile.Reference);
        return new("host", binding.Version, profile, rule, [new("route", Contract)], [new("route", binding, [])]);
    }

    private static ServiceCollection Services(bool includeOld = true, bool includeCurrent = true)
    {
        var services = new ServiceCollection();
        services.AddSingleton(Catalog);
        services.AddSingleton(new Counter());
        if (includeOld)
        {
            services.AddScoped(s => new Older(s.GetRequiredService<Counter>()));
            services.AddSingleton(ServiceBinding.For<Older>(Old, Contract));
        }
        if (includeCurrent)
        {
            services.AddScoped(s => new Newer(s.GetRequiredService<Counter>()));
            services.AddSingleton(ServiceBinding.For<Newer>(Current, Contract));
        }
        services.AddSingleton<ServiceRegistry>();
        return services;
    }

    private static ServiceProvider Build(ServiceCollection services) =>
        services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

    private sealed class Counter
    {
        /// <summary>Counts adapters created by this root.</summary>
        public int Created
        {
            get; set;
        }

        /// <summary>Counts disposal by the owning scopes.</summary>
        public int Disposed
        {
            get; set;
        }

        /// <summary>Detects any accidental business operation.</summary>
        public int Invoked
        {
            get; set;
        }
    }

    private abstract class Router : IDisposable
    {
        private readonly Counter _counter;

        /// <summary>Records construction by this test host.</summary>
        /// <param name="counter">Host-local observations.</param>
        protected Router(Counter counter)
        {
            _counter = counter;
            counter.Created++;
        }

        /// <summary>Detects business behavior, which registration and lookup must never invoke.</summary>
        public void Route() => _counter.Invoked++;

        /// <summary>Records release by the caller-owned scope.</summary>
        public void Dispose() => _counter.Disposed++;
    }

    private sealed class Older(Counter counter) : Router(counter);
    private sealed class Newer(Counter counter) : Router(counter);
}

using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Placement;

/// <summary>Checks placement authorization independently of SQL and the installed execution engine.</summary>
public sealed class PlacementInstallationTests
{
    private static readonly string Digest = new('a', 64);
    private static readonly string Another = new('b', 64);

    private static PlacementInstallation Slot(string id, string environment = "test")
    {
        var scope = new ReleaseScope(environment, "invoices");
        var pin = new DeploymentPin(new ReleaseKey("settlement", 1), Digest,
            new HostManifestRef(scope, "host", 1, Digest), "sample", 1, new ExecutableRef("graph", "1", Digest));
        return new(new StartWorker(scope, new PlacementRef(id, 1), pin, Digest, TimeSpan.FromMinutes(1)),
            "tenant", "batch", "execute-" + id, "deliver-" + id, new("east", id, "dispatch-" + id),
            new("east", id, "native-" + id), "commands-" + id, "results-" + id);
    }

    private static void Refused(Action action) =>
        Assert.Equal("placement-mismatch", Assert.Throws<ReleaseFailure>(action).Code);

    /// <summary>Rejects missing or duplicate assignments, invalid credentials, role aliasing and empty pins.</summary>
    [Fact]
    public void InstallationFailsBeforeAnyResolution()
    {
        var a = Slot("a");
        Assert.Throws<ArgumentException>(() => new PlacementRegistry());
        Assert.Throws<ArgumentException>(() => new PlacementRegistry(a, a));
        foreach (var invalid in new[]
        {
            a with { DeliveryWorker = a.ExecutionWorker.ToUpperInvariant() },
            a with { CommandScope = a.ResultScope },
            a with { Sharing = (PlacementSharing)32 },
            a with { Worker = a.Worker with { ConfigurationDigest = Digest.ToUpperInvariant() } },
            a with { Worker = a.Worker with { Lease = TimeSpan.Zero } },
            a with { Worker = a.Worker with { Scope = new("production", "invoices") } },
            a with { Worker = a.Worker with { Deployment = a.Worker.Deployment with {
                Manifest = a.Worker.Deployment.Manifest with { Digest = "missing" } } } },
            a with { Native = a.Catalog },
            a with { Native = a.Native with { Server = "east;alias" } },
            a with { Catalog = a.Catalog with { Principal = " " } }
        })
        {
            Assert.ThrowsAny<ArgumentException>(() => new PlacementRegistry(invalid));
        }
    }

    /// <summary>Every shared resource needs consent on both sides, even for a previous generation.</summary>
    [Fact]
    public void SharingIsExplicitAndBilateral()
    {
        var a = Slot("hot") with
        {
            Sharing = PlacementSharing.All
        };
        var next = a with
        {
            Worker = a.Worker with
            {
                Placement = new("hot", 2)
            }
        };
        foreach (var flag in new[] { PlacementSharing.Catalog, PlacementSharing.Native, PlacementSharing.Execution,
            PlacementSharing.Delivery, PlacementSharing.Queues })
        {
            var limited = next with
            {
                Sharing = PlacementSharing.All & ~flag
            };
            Assert.Throws<ArgumentException>(() => new PlacementRegistry(a, limited));
            Assert.Throws<ArgumentException>(() => new PlacementRegistry(limited, a));
        }
        var placements = new[] { a, next };
        var registry = new PlacementRegistry(placements);
        placements[0] = next;
        Assert.Equal(a, registry.Execution(a.Worker, a.ExecutionWorker, "tenant", "batch").Installation);
        Assert.Equal(next, registry.Delivery(next.Worker, next.DeliveryWorker, "tenant", "batch").Installation);
    }

    /// <summary>Separate roles cannot share credentials, cross environments or silently redirect a queue.</summary>
    [Fact]
    public void SharingCannotAuthorizeCrossRoleOrCrossEnvironmentUse()
    {
        var a = Slot("a") with
        {
            Sharing = PlacementSharing.All
        };
        var b = Slot("b") with
        {
            Sharing = PlacementSharing.All
        };
        var separate = Slot("a", "production") with
        {
            Sharing = PlacementSharing.All
        };
        _ = new PlacementRegistry(a, b);
        foreach (var collision in new[]
        {
            separate,
            b with { Catalog = b.Catalog with { Principal = a.Catalog.Principal.ToUpperInvariant() } },
            b with { Native = b.Native with { Principal = a.Native.Principal } },
            b with { Native = a.Catalog },
            b with { ExecutionWorker = a.DeliveryWorker },
            b with { CommandScope = a.CommandScope },
            b with { ResultScope = a.CommandScope },
            b with { Catalog = a.Catalog, Native = a.Catalog with { Principal = a.Catalog.Principal.ToUpperInvariant() } }
        })
        {
            Assert.Throws<ArgumentException>(() => new PlacementRegistry(a, collision));
        }
        var exclusive = Slot("x");
        var alias = exclusive with
        {
            Catalog = exclusive.Catalog with
            {
                Database = "A",
                Server = "EAST"
            }
        };
        Assert.Throws<ArgumentException>(() => new PlacementRegistry(a, alias));
    }

    /// <summary>Independent activations can reuse a group, never change where a retained generation runs.</summary>
    [Fact]
    public void HistoricalGroupMayHostAnotherDefinitionButCannotBeRebound()
    {
        var a = Slot("a");
        var worker = a.Worker with
        {
            ConfigurationDigest = Another,
            Deployment = a.Worker.Deployment with
            {
                Target = new("review", 1)
            }
        };
        var other = a with
        {
            Worker = worker
        };
        var registry = new PlacementRegistry(a, other);
        Assert.Equal(worker, registry.Execution(worker, a.ExecutionWorker, a.Tenant, a.Workload).Installation.Worker);
        Refused(() => registry.Execution(a.Worker with { ConfigurationDigest = Another }, a.ExecutionWorker, a.Tenant, a.Workload));
        Assert.Throws<ArgumentException>(() => new PlacementRegistry(a, other with { Native = Slot("b").Native }));
        Assert.Throws<ArgumentException>(() => new PlacementRegistry(a, other with { CommandScope = "elsewhere" }));
        Assert.Throws<ArgumentException>(() => new PlacementRegistry(a, other with { ExecutionWorker = "another" }));
    }

    /// <summary>Resolves the exact historical tenant, workload, role and worker without defaults.</summary>
    [Fact]
    public void NoFallbackToAValidSibling()
    {
        var a = Slot("priority");
        var worker = a.Worker;
        var registry = new PlacementRegistry(a);
        var binding = registry.Execution(worker, a.ExecutionWorker, a.Tenant, a.Workload);
        var delivery = registry.Delivery(worker, a.DeliveryWorker, a.Tenant, a.Workload);
        Assert.Equal(a.ExecutionWorker, binding.WorkerId);
        Assert.Equal(a.DeliveryWorker, delivery.WorkerId);
        Refused(() => registry.Execution(worker, a.DeliveryWorker, a.Tenant, a.Workload));
        Refused(() => registry.Delivery(worker, a.ExecutionWorker, a.Tenant, a.Workload));
        Refused(() => registry.Execution(worker, a.ExecutionWorker, null, a.Workload));
        Refused(() => registry.Delivery(worker, a.DeliveryWorker, a.Tenant, null));
        Refused(() => registry.Execution(worker, a.ExecutionWorker, "Tenant", a.Workload));
        Refused(() => registry.Delivery(worker, a.DeliveryWorker, a.Tenant, "Batch"));
        var origin = new PlacementOrigin(worker.Scope, worker.Placement, worker.ConfigurationDigest, a.Tenant, a.Workload);
        binding.Demand(origin, worker.Deployment, true);
        delivery.Demand(origin, worker.Deployment, false);
        Refused(() => delivery.Demand(origin, worker.Deployment, true));
        Refused(() => binding.Demand(null, worker.Deployment, true));
        Refused(() => binding.Demand(origin with { Tenant = null }, worker.Deployment, true));
        Refused(() => binding.Demand(origin with { Workload = null }, worker.Deployment, true));
        Refused(() => binding.Demand(origin with { Placement = new("priority", 2) }, worker.Deployment, true));
        Refused(() => binding.Demand(origin with { ConfigurationDigest = Another }, worker.Deployment, true));
        Refused(() => binding.Demand(origin, worker.Deployment with { ProviderVersion = 2 }, true));
        Refused(() => delivery.Demand(worker with { Scope = new("other", "invoices") }, false));
    }

    /// <summary>Compares all physical coordinates exactly and hides them in ordinary diagnostics.</summary>
    [Fact]
    public void RequireInstalledPhysicalIdentity()
    {
        var a = Slot("internal");
        var role = a.Native;
        role.Demand(role.Server, role.Database, role.Principal);
        Refused(() => role.Demand("west", role.Database, role.Principal));
        Refused(() => role.Demand(role.Server, "other", role.Principal));
        Refused(() => role.Demand(role.Server, role.Database, a.Catalog.Principal));
        Assert.DoesNotContain("internal", a.ToString());
        Assert.DoesNotContain(role.Server, role.ToString());
        Assert.DoesNotContain(role.Principal, role.ToString());
    }
}

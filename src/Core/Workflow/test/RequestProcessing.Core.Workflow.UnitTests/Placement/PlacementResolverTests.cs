using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Placement;

/// <summary>Checks the public logical placement boundary and fail-closed policy selection.</summary>
public sealed class PlacementResolverTests
{
    /// <summary>Requires one verifiable answer and compares the complete scoped pair.</summary>
    [Fact]
    public void ExactPolicyOrExplicitRefusal()
    {
        var a = new PlacementDecision(new("pg_A", 7), 12);
        var b = new PlacementDecision(new("pg_B", 7), 12);
        Assert.NotEqual(a.Placement, b.Placement);
        Assert.NotEqual(a.Placement, new PlacementRef("pg_A", 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PlacementRef("pg_A", 0));
        Assert.Equal(a, DefaultPlacementResolver.Select([a]));
        Assert.Equal("placement-unmapped", Assert.Throws<ReleaseFailure>(() => DefaultPlacementResolver.Select([])).Code);
        Assert.Equal("placement-ambiguous", Assert.Throws<ReleaseFailure>(() => DefaultPlacementResolver.Select([a, b])).Code);
        Assert.Equal("placement-unavailable", Assert.Throws<ReleaseFailure>(() =>
            DefaultPlacementResolver.Select([a with { PolicyRevision = 0 }])).Code);
    }

    /// <summary>Keeps physical addresses and routing hints out of the new public command and resolver.</summary>
    [Fact]
    public void OnlyLogicalCoordinatesCrossTheBoundary()
    {
        var scope = new ReleaseScope("pilot", "editor");
        Assert.Throws<ArgumentException>(() => new PlacementRequest(scope, "test", ""));
        Assert.Throws<ArgumentException>(() => new PlacementRequest(scope, "test", workload: ""));
        Assert.NotEqual(new PlacementRequest(scope, "test"), new PlacementRequest(scope, "test", "tenant"));
        Assert.Equal(new[] { "DefinitionId", "Scope", "Tenant", "Workload" }, Names(typeof(PlacementRequest)));
        Assert.Equal(new[] { "Generation", "GroupId" }, Names(typeof(PlacementRef)));
        Assert.Equal(new[] { "Identity", "Key", "Purpose" }, Names(typeof(RequestProcessing.Core.Workflow.Admissions.AdmissionCommand)));
        static string[] Names(Type contract) => contract.GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
    }
}

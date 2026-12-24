using RequestProcessing.Core.Workflow.Definitions;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests;

/// <summary>Protects the standalone compiler's dependency boundary.</summary>
public sealed class DependencyTests
{
    /// <summary>Checks the compiler can load its public API independently of a host or engine assembly.</summary>
    [Fact]
    public void NeutralAssemblyHasNoEngineOrHostDependency()
    {
        var assembly = typeof(WorkflowCompiler).Assembly;
        Assert.NotEmpty(assembly.GetExportedTypes());
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference =>
            reference.Name!.Contains("WorkflowCore", StringComparison.OrdinalIgnoreCase)
            || reference.Name.StartsWith("RequestProcessing.", StringComparison.Ordinal)
            || reference.Name.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal));
    }
}

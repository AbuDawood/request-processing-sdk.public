using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Simulation;
using static RequestProcessing.Host.Simulation.SimulationConsole;

namespace RequestProcessing.Host.Simulation;

/// <summary>Compiles a local workflow document and prints one JSON result for a scripted run.</summary>
/// <param name="compiler">Validates the document before execution.</param>
/// <param name="createSimulator">Creates an isolated simulator with the selected per-checkpoint deadline.</param>
internal sealed class SimulationCommand(WorkflowCompiler compiler, Func<TimeSpan?, IWorkflowSimulator> createSimulator)
{
    /// <summary>Runs the supplied document through the last script input or a verified terminal state.</summary>
    /// <param name="limit">Optional observation deadline per checkpoint.</param>
    /// <param name="arguments">Document path and ordered editor signals.</param>
    /// <param name="cancellationToken">Requests cancellation of file access and simulation.</param>
    /// <returns>Zero for a verified result, two for invalid input, three for incomplete execution or 130 on cancellation.</returns>
    internal async Task<int> RunAsync(TimeSpan? limit, string[] arguments, CancellationToken cancellationToken)
    {
        if (arguments is not [var path, .. var signals])
        {
            return Invalid("Usage: simulate [--timeout-ms N] document.json|document.yaml [signal ...]");
        }

        var source = await WorkflowSource.ReadAsync(path, cancellationToken);
        var compilation = compiler.Compile(source.Text, source.Format);
        if (compilation.Plan is not { } plan)
        {
            return Write(new
            {
                status = "invalid",
                compilation.Diagnostics
            }, 2);
        }

        var result = await createSimulator(limit).SimulateAsync(plan, signals, cancellationToken);
        var exit = result.Status switch
        {
            SimulationStatus.Waiting or SimulationStatus.Completed => 0,
            SimulationStatus.Cancelled => 130,
            _ => 3
        };
        return Write(result, exit);
    }
}

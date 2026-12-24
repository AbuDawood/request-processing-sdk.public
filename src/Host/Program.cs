using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using RequestProcessing.Host.Simulation;

if (args is ["support", ..])
{
    return await RequestProcessing.Host.Support.SupportBoard.RunAsync(args);
}

if (args is ["studio", ..])
{
    return await RequestProcessing.Host.Authoring.ReleaseStudio.RunAsync(args);
}

if (args is ["simulate" or "rehearse", .. var scenario])
{
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, pending) =>
    {
        pending.Cancel = true;
        cancellation.Cancel();
    };
    Console.CancelKeyPress += cancel;
    try
    {
        var simulation = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(null);
        var services = simulation.Services;
        services.AddSingleton<WorkflowCompiler>();
        services.AddSingleton<Func<TimeSpan?, IWorkflowSimulator>>(_ => timeout => new WorkflowCoreSimulator(timeout));
        services.AddSingleton<Func<TimeSpan?, IWorkflowSessionFactory>>(_ => timeout => new WorkflowCoreSimulator(timeout));
        services.AddTransient<SimulationCommand>();
        services.AddTransient<RehearsalCommand>();
        using var runner = simulation.Build();
        return await SimulationConsole.RunAsync(scenario, args[0] == "simulate"
            ? runner.Services.GetRequiredService<SimulationCommand>().RunAsync
            : runner.Services.GetRequiredService<RehearsalCommand>().RunAsync, cancellation.Token);
    }
    finally
    {
        Console.CancelKeyPress -= cancel;
    }
}

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
app.MapGet("/health", () => Results.Ok());
await app.RunAsync();
return 0;

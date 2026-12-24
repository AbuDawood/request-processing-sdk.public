namespace RequestProcessing.Core.Workflow.Definitions;

/// <summary>Compiles a single service-free workflow/1 release without loading any execution engine.</summary>
public sealed class WorkflowCompiler
{
    /// <summary>Reads, validates and links the authored workflow entirely offline.</summary>
    /// <param name="source">Decoded UTF-8 text of one complete workflow document.</param>
    /// <param name="format">Source syntax, either <c>json</c> or <c>yaml</c>.</param>
    /// <returns>An immutable plan on success, otherwise a located diagnostic with a suggested correction.</returns>
    /// <exception cref="ArgumentNullException">The source or format is null.</exception>
    public CompilationResult Compile(string source, string format)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(format);

        var reader = new WorkflowDocumentReader();
        try
        {
            var document = reader.Read(source, format);
            return new CompilationResult(WorkflowValidator.Link(document, reader));
        }
        catch (WorkflowSourceException error)
        {
            return new CompilationResult(error.Diagnostic);
        }
    }
}

/// <summary>Returns exactly one of a fully linked plan and a compilation failure.</summary>
public sealed class CompilationResult
{
    /// <summary>Reports a successful compilation with no diagnostics.</summary>
    /// <param name="plan">Complete plan ready for translation.</param>
    internal CompilationResult(WorkflowPlan plan)
    {
        Plan = plan;
        Diagnostics = Array.Empty<WorkflowDiagnostic>();
    }

    /// <summary>Reports a rejected document without exposing a partial graph.</summary>
    /// <param name="diagnostic">First error to correct before compiling again.</param>
    internal CompilationResult(WorkflowDiagnostic diagnostic)
    {
        Diagnostics = Array.AsReadOnly(new[] { diagnostic });
    }

    /// <summary>Provides the compiled release or null if compilation failed.</summary>
    public WorkflowPlan? Plan
    {
        get;
    }

    /// <summary>Lists errors in the supplied source, empty when a plan is available.</summary>
    public IReadOnlyList<WorkflowDiagnostic> Diagnostics
    {
        get;
    }
}

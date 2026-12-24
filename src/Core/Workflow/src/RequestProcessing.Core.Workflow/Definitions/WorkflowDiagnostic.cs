namespace RequestProcessing.Core.Workflow.Definitions;

/// <summary>Explains why an authored source cannot be compiled and where to correct it.</summary>
public sealed class WorkflowDiagnostic
{
    /// <summary>Captures one source error and the suggested correction.</summary>
    /// <param name="code">Stable identifier for automated consumers.</param>
    /// <param name="path">JSON Pointer to the affected part of either source format.</param>
    /// <param name="position">One-based line and column in the original text.</param>
    /// <param name="message">Reason the source failed compilation.</param>
    /// <param name="suggestion">Action the author can take to correct the issue.</param>
    internal WorkflowDiagnostic(string code, string path, (int Line, int Column) position, string message, string suggestion)
    {
        Code = code;
        Path = path;
        Line = position.Line;
        Column = position.Column;
        Message = message;
        Suggestion = suggestion;
    }

    /// <summary>Identifies this category of error independently of the human-readable wording.</summary>
    public string Code
    {
        get;
    }

    /// <summary>Locates the affected field using JSON Pointer, with an empty string for the document root.</summary>
    public string Path
    {
        get;
    }

    /// <summary>Gives the one-based source line of the problem or nearest enclosing field.</summary>
    public int Line
    {
        get;
    }

    /// <summary>Gives the one-based column within the indicated source line.</summary>
    public int Column
    {
        get;
    }

    /// <summary>Explains why the source was rejected.</summary>
    public string Message
    {
        get;
    }

    /// <summary>Describes how the author can correct the rejected source.</summary>
    public string Suggestion
    {
        get;
    }
}

/// <summary>Propagates an expected authoring failure to the compilation boundary.</summary>
/// <param name="diagnostic">Located error to return to the caller.</param>
internal sealed class WorkflowSourceException(WorkflowDiagnostic diagnostic) : Exception(diagnostic.Message)
{
    /// <summary>Provides the first actionable error encountered during compilation.</summary>
    internal WorkflowDiagnostic Diagnostic { get; } = diagnostic;
}

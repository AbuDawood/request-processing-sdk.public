using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Simulation;

/// <summary>Describes why the observation of an isolated scenario stopped.</summary>
public enum SimulationStatus
{
    /// <summary>The provider committed a terminal state.</summary>
    Completed,

    /// <summary>The last observed visit has an open subscription after all scripted inputs.</summary>
    Waiting,

    /// <summary>The observation deadline elapsed or evidence was insufficient.</summary>
    Inconclusive,

    /// <summary>The provider observed a fault or the scenario could not finish as requested.</summary>
    Failed,

    /// <summary>The selected provider could not safely offer this scenario.</summary>
    Unavailable,

    /// <summary>The caller cancelled observation.</summary>
    Cancelled,

    /// <summary>The proposed input addressed a visit that is no longer current.</summary>
    StaleVisit
}

/// <summary>Identifies a state visit observed at a provider checkpoint.</summary>
/// <param name="State">Authored state name.</param>
/// <param name="VisitId">Opaque occurrence identity, stable while the same wait remains open.</param>
/// <param name="Disposition">How the provider handled this input, such as applied or unhandled.</param>
/// <param name="SourcePath">JSON Pointer identifying the authored state in either source format.</param>
/// <param name="Checkpoint">Opaque evidence of the provider state behind this observation.</param>
/// <param name="Issued">Business operation slots newly requested by this input, in order.</param>
public sealed record SimulationObservation(
    string State,
    string VisitId,
    string Disposition,
    string SourcePath,
    string Checkpoint,
    IReadOnlyList<string> Issued);

/// <summary>Identifies the release and execution artifacts used for one scenario.</summary>
/// <param name="ReleaseDigest">SHA-256 of the canonical release and its dependencies.</param>
/// <param name="DefinitionId">Private translated definition identity for diagnostics.</param>
/// <param name="DefinitionVersion">Opaque private revision selected at registration.</param>
/// <param name="CompilerVersion">Version of the neutral compiler.</param>
/// <param name="AdapterVersion">Version of the provider adapter.</param>
/// <param name="EngineVersion">Version of the engine that ran the scenario.</param>
/// <param name="StateSteps">Map from authored state names to opaque provider step identifiers.</param>
/// <param name="ReleaseId">Public release family selected by the author.</param>
/// <param name="ReleaseVersion">Public numeric revision, independent of provider identifiers.</param>
public sealed record SimulationEvidence(
    string ReleaseDigest,
    string DefinitionId,
    string DefinitionVersion,
    string CompilerVersion,
    string AdapterVersion,
    string EngineVersion,
    IReadOnlyDictionary<string, string> StateSteps,
    string ReleaseId,
    int ReleaseVersion)
{
    /// <summary>Retains the exact ordinal version across construction, deserialization and record copies.</summary>
    public string DefinitionVersion
    {
        get;
        init => field = ExecutableRef.RequireVersion(value);
    } = ExecutableRef.RequireVersion(DefinitionVersion);
}

/// <summary>Reports the result of observing a scenario through its stopping point.</summary>
/// <param name="Status">The stopping condition, distinguishing a verified wait from missing evidence.</param>
/// <param name="Observations">Ordered observations starting with the initial state, when available.</param>
/// <param name="Evidence">Versions and mappings used to interpret the observations.</param>
/// <param name="Message">Optional explanation for an incomplete or unsuccessful run.</param>
public sealed record SimulationResult(
    SimulationStatus Status,
    IReadOnlyList<SimulationObservation> Observations,
    SimulationEvidence Evidence,
    string? Message = null);

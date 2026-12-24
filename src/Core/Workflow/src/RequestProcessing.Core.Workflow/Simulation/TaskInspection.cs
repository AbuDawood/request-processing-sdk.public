using System.Collections.Immutable;

namespace RequestProcessing.Core.Workflow.Simulation;

/// <summary>Describes one verified change without exposing credentials or payloads.</summary>
/// <param name="Sequence">Monotone observation number.</param>
/// <param name="Visit">Native visit ordinal.</param>
/// <param name="State">Authored state name.</param>
/// <param name="Activation">Current task ordinal or zero.</param>
/// <param name="Assignment">Assignment revision or zero.</param>
/// <param name="Owner">Confirmed owner revision.</param>
/// <param name="Event">Safe event category or authored input.</param>
/// <param name="Status">Observed disposition.</param>
/// <param name="Issue">Safe attention code at this observation.</param>
public sealed record TaskObservation(int Sequence, int Visit, string State, int Activation, long Assignment, long Owner, string Event, string Status, string? Issue);

/// <summary>Provides a detached view of the private scenario.</summary>
/// <param name="Pins">Release and executable evidence.</param>
/// <param name="Status">Last observed engine state.</param>
/// <param name="Trace">Ordered safe observations.</param>
/// <param name="ResolverCalls">Issued assignment requests.</param>
/// <param name="OwnerCalls">Interactive invocations.</param>
/// <param name="Effects">Committed owner decisions.</param>
/// <param name="Applications">Confirmed native outcomes.</param>
/// <param name="Issue">Current attention code.</param>
/// <param name="Disposed">Whether the session has released its host.</param>
public sealed record TaskInspection(TaskPins Pins, SimulationStatus Status, ImmutableList<TaskObservation> Trace,
    int ResolverCalls, int OwnerCalls, int Effects, int Applications, string? Issue, bool Disposed);

/// <summary>Describes a permitted original decision without exposing command data.</summary>
/// <param name="Actor">Original synthetic reviewer.</param>
/// <param name="Target">Original individual or pool.</param>
/// <param name="Assignment">Confirmed assignment revision.</param>
/// <param name="Action">Requested action.</param>
/// <param name="Status">Current receipt disposition.</param>
/// <param name="Outcome">Confirmed outcome if known.</param>
public sealed record DecisionAudit(string Actor, string Target, long Assignment, string Action, string Status, string? Outcome);

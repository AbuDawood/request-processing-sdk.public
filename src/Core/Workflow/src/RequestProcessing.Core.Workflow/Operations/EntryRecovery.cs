using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Operations;

/// <summary>Supplies the trusted host's additional limit for one operator-requested recovery read.</summary>
/// <param name="Deployment">Exact original executable and configuration.</param>
/// <param name="Binding">Independently installed direct read descriptor, including the reserved budget.</param>
/// <param name="Operation">Original scoped logical operation, unchanged across invocations.</param>
/// <param name="UntilUtc">Exclusive UTC expiry of the permission. The original operation deadline still applies.</param>
public sealed record EntryRecoveryAllowance(DeploymentPin Deployment, CapabilityRef Binding, string Operation,
    DateTimeOffset UntilUtc);

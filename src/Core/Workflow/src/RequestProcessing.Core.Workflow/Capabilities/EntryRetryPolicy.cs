namespace RequestProcessing.Core.Workflow.Capabilities;

/// <summary>Declares the conditions under which a trusted direct adapter permits another invocation.</summary>
/// <param name="ReadOnly">The installed handler has no observable effect, even if its response is lost.</param>
/// <param name="DelaySeconds">Positive minimum delay after the first eligible failure.</param>
/// <param name="MaxDelaySeconds">Cap on exponential delay and jitter, before any service minimum.</param>
/// <param name="JitterSeconds">Maximum whole seconds sampled once when scheduling a retry.</param>
/// <param name="MaxAttempts">Installed invocation cap including the first call, matching the published budget.</param>
public sealed record EntryRetryPolicy(bool ReadOnly, int DelaySeconds, int MaxDelaySeconds, int JitterSeconds, int MaxAttempts)
{
    /// <summary>Requires a separate recovery grant for the final invocation of an installed read.</summary>
    public bool ReserveRecoveryRead
    {
        get; init;
    }
}

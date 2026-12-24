using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.UnitTests.Capabilities;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Operations;

/// <summary>Exercises the single policy clock, total invocation budget and independently installed limits.</summary>
public sealed class EntryRetryTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 14, 8, 12, 1, TimeSpan.Zero);
    private static readonly EntryPolicy Policy = new("routing-read", 1, 2, 5, 5, 2, 30, 60, false)
    {
        Retry = new(true, 10, 12, 2, 2)
    };

    private static EntryBindingDescriptor Bind(EntryPolicy policy, EntryRetryPolicy? installed) =>
        EntryFixture.Create(policy: policy, installed: new(EntryFixture.Evidence.Producer, null)
        {
            Retry = installed
        });

    /// <summary>Requires a matching installation before authorizing additional calls, even for reads.</summary>
    [Fact]
    public void RetryIsAnExplicitBindingDecision()
    {
        var approved = Bind(Policy, Policy.Retry);
        var write = Policy with
        {
            Retry = Policy.Retry! with
            {
                ReadOnly = false
            }
        };
        var changed = Bind(write, write.Retry);
        Assert.NotEqual(approved.Policy, changed.Policy);
        Assert.NotEqual(approved.Reference, changed.Reference);
        Assert.Throws<BindingFailure>(() => Bind(Policy, null));
        Assert.Throws<BindingFailure>(() => Bind(write, Policy.Retry));
        Assert.Throws<BindingFailure>(() => Bind(Policy with { SendLimit = 3 }, Policy.Retry));
        var excessive = Policy with
        {
            SendLimit = 17,
            Retry = Policy.Retry! with
            {
                MaxAttempts = 17
            }
        };
        Assert.Throws<BindingFailure>(() => Bind(excessive, excessive.Retry));
        Assert.Throws<BindingFailure>(() => Bind(Policy with { ReplayUnknown = true }, Policy.Retry));
        Assert.Throws<BindingFailure>(() => Bind(Policy with { RetentionSeconds = 29 }, Policy.Retry));
        var invalid = Policy with
        {
            Retry = new(true, 10, 9, 0, 2)
        };
        Assert.Throws<BindingFailure>(() => Bind(invalid, invalid.Retry));
    }

    /// <summary>Reserves exactly the last authorized read without changing ordinary policy encodings or budgets.</summary>
    [Fact]
    public void FinalReadNeedsIndependentOptInAndAnExhaustedAutomaticBudget()
    {
        var retry = new EntryRetryPolicy(true, 1, 2, 0, 3);
        var automatic = Policy with
        {
            SendLimit = 3,
            Retry = retry
        };
        var recovery = automatic with
        {
            Retry = retry with
            {
                ReserveRecoveryRead = true
            }
        };
        var original = Bind(automatic, automatic.Retry);
        var opted = Bind(recovery, recovery.Retry);
        Assert.DoesNotContain("reserveRecoveryRead", System.Text.Encoding.UTF8.GetString(original.Encode()));
        Assert.NotEqual(original.Policy, opted.Policy);
        Assert.NotEqual(original.Reference, opted.Reference);
        Assert.Throws<BindingFailure>(() => Bind(recovery, retry));
        var mutation = recovery with
        {
            Retry = recovery.Retry! with
            {
                ReadOnly = false
            }
        };
        Assert.Throws<BindingFailure>(() => Bind(mutation, mutation.Retry));

        EntryDecision Decide(EntryPolicy policy, int number, DateTimeOffset? floor = null) =>
            EntryRetry.Decide(policy, new(Guid.NewGuid(), Start.AddSeconds(number - 1), Start.AddSeconds(30),
                number, number == 1 ? null : Start), Start.AddSeconds(4), true, floor, 0);

        Assert.Equal("retry-scheduled", Decide(recovery, 1).Code);
        Assert.Equal("retry-scheduled", Decide(automatic, 2).Code);
        Assert.Equal(new EntryDecision("attempt-exhausted", null), Decide(recovery, 2));
        Assert.Equal("policy-denied", Decide(recovery, 2, Start.AddSeconds(8)).Code);
        Assert.Equal("policy-denied", Decide(mutation, 2).Code);
        Assert.Equal(new EntryDecision("attempt-exhausted", null), Decide(recovery, 3));
    }

    /// <summary>Rejects overlapping sender and connector retries even when the installed policy allows repetition.</summary>
    [Fact]
    public void DispatchOwnsTheOnlyBudget()
    {
        var policy = Policy with
        {
            Retry = Policy.Retry! with
            {
                ReadOnly = false
            }
        };
        var installation = new EntryInstallation(EntryFixture.Evidence.Producer, null) { Retry = policy.Retry };
        var direct = EntryFixture.Direct;
        Assert.Throws<BindingFailure>(() => EntryFixture.Create(direct with
        {
            ConnectorAttempts = 2
        },
            policy: policy, installed: installation));
        Assert.Throws<BindingFailure>(() => EntryFixture.Create(direct with
        {
            Deduplicate = false
        },
            policy: policy, installed: installation));
        var sender = EntryFixture.Pin("workflow.dispatch", '1');
        var command = direct with
        {
            Kind = "command",
            Transactions = [new("outbox", sender)]
        };
        var error = Assert.Throws<BindingFailure>(() => EntryFixture.Create(command, policy: policy,
            installed: installation with
            {
                SenderUnit = sender
            }));
        Assert.Equal("unsafe-policy", error.Code);
    }

    /// <summary>Uses the first reservation for every deadline and honors a later external minimum intact.</summary>
    [Fact]
    public void RetryRequiresTheFullTimeoutAtTheOriginalDeadline()
    {
        var first = new EntryAuthorization(Guid.NewGuid(), Start, Start.AddSeconds(30));
        var failed = Start.AddSeconds(2);
        EntryDecision Decide(DateTimeOffset? earliest, int jitter = 0) =>
            EntryRetry.Decide(Policy, first, failed, true, earliest, jitter);
        Assert.Equal(new EntryDecision("retry-scheduled", Start.AddSeconds(12)), Decide(null));
        Assert.Equal(new EntryDecision("retry-scheduled", Start.AddSeconds(14)), Decide(null, 2));
        var last = Start.AddSeconds(25);
        Assert.Equal(new EntryDecision("retry-scheduled", last), Decide(last));
        Assert.Equal(new EntryDecision("window-exhausted", null), Decide(last.AddTicks(1)));
        Assert.Equal(new EntryDecision("window-exhausted", null), Decide(DateTimeOffset.MaxValue));
        Assert.Equal(new EntryDecision("permanent", null), EntryRetry.Decide(Policy, first, failed, false, null, 0));
        var once = Policy with
        {
            SendLimit = 1,
            Retry = null
        };
        Assert.Equal(new EntryDecision("policy-denied", null), EntryRetry.Decide(once, first, failed, true, null, 0));
    }

    /// <summary>Counts the original invocation, doubles the delay and caps the sum including sampled jitter.</summary>
    [Fact]
    public void ExponentialBackoffCannotResetTheBudget()
    {
        var policy = Policy with
        {
            SendLimit = 4,
            Retry = new(true, 2, 7, 2, 4)
        };
        var now = Start.AddSeconds(15);
        EntryDecision Decide(int number) => EntryRetry.Decide(policy,
            new(Guid.NewGuid(), now.AddSeconds(-1), Start.AddSeconds(30), number, Start), now, true, null, 2);
        Assert.Equal(now.AddSeconds(6), Decide(2).DueUtc);
        Assert.Equal(now.AddSeconds(7), Decide(3).DueUtc);
        Assert.Equal(new EntryDecision("attempt-exhausted", null), Decide(4));
    }
}

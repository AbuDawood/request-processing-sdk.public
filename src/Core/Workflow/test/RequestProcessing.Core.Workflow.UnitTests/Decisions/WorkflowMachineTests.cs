using RequestProcessing.Core.Workflow.Decisions;
using RequestProcessing.Core.Workflow.Definitions;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Decisions;

/// <summary>Checks public decision semantics on validated plans without a host or provider.</summary>
public sealed class WorkflowMachineTests
{
    /// <summary>Follows just the named edge, including one returning to draft and one ending the machine.</summary>
    /// <param name="state">Current state recorded by the caller.</param>
    /// <param name="signal">Trusted input for this single step.</param>
    /// <param name="target">Expected destination in both source formats.</param>
    /// <param name="terminal">Whether the destination completes publication.</param>
    [Theory]
    [InlineData("draft", "submit", "review", false)]
    [InlineData("review", "revise", "draft", false)]
    [InlineData("review", "accept", "published", true)]
    public void EquivalentFormatsSelectTheSameEdge(string state, string signal, string target, bool terminal)
    {
        var json = WorkflowMachine.Decide(Article("json"), state, signal);
        var yaml = WorkflowMachine.Decide(Article("yaml"), state, signal);

        AssertDecision(json, DecisionDisposition.Applied, "matched-transition", target, terminal);
        Assert.Equal(json, yaml);
    }

    /// <summary>Distinguishes two case-sensitive edges, a self-loop and an absent edge at the name length limit.</summary>
    [Fact]
    public void ALoopIsAppliedEvenThoughTheNameIsUnchanged()
    {
        var name = "A_0.-" + new string('x', 75);
        var source = $$"""
            language: workflow/1
            machine:
              id: sample
              version: 1
              start: {{name}}
              states:
                {{name}}: { when: { {{name}}: {{name}}, Send: finish, send: {{name}} } }
                finish: { end: true }
            releases: [{ id: demo, version: 1, use: sample@1 }]
            """;
        var plan = Compile(source, "yaml");

        AssertDecision(WorkflowMachine.Decide(plan, name, name), DecisionDisposition.Applied, "matched-transition", name, false);
        AssertDecision(WorkflowMachine.Decide(plan, name, "send"), DecisionDisposition.Applied, "matched-transition", name, false);
        AssertDecision(WorkflowMachine.Decide(plan, name, "Send"), DecisionDisposition.Applied, "matched-transition", "finish", true);
        AssertDecision(WorkflowMachine.Decide(plan, name, "SEND"), DecisionDisposition.Unhandled, "no-transition", name, false);
        AssertInvalid(WorkflowMachine.Decide(plan, name + "x", name), "invalid-state");
        AssertInvalid(WorkflowMachine.Decide(plan, name, name + "x"), "invalid-signal");
    }

    /// <summary>Leaves early acceptance behind and refuses any further transition after a fresh acceptance.</summary>
    [Fact]
    public void EarlyAndLateSignalsDoNotCreateTransitions()
    {
        var plan = Article("json");

        AssertDecision(WorkflowMachine.Decide(plan, plan.Start, "accept"),
            DecisionDisposition.Unhandled, "no-transition", "draft", false);
        AssertDecision(WorkflowMachine.Decide(plan, plan.Start, "submit"),
            DecisionDisposition.Applied, "matched-transition", "review", false);
        AssertDecision(WorkflowMachine.Decide(plan, "review", "accept"),
            DecisionDisposition.Applied, "matched-transition", "published", true);
        AssertDecision(WorkflowMachine.Decide(plan, "published", "revise"),
            DecisionDisposition.Closed, "terminal-state", "published", true);
    }

    /// <summary>Refuses valid but unknown state names without inventing a destination or defaulting to start.</summary>
    /// <param name="state">A valid name missing from this exact release.</param>
    [Theory]
    [InlineData("Draft")]
    [InlineData("editing")]
    [InlineData("X")]
    public void UnknownStateHasNoTerminalClaim(string state)
    {
        AssertDecision(WorkflowMachine.Decide(Article("json"), state, "submit"),
            DecisionDisposition.UnknownState, "unknown-state", null, null);
    }

    /// <summary>Refuses malformed names in both argument positions using fixed, value-free reason codes.</summary>
    /// <param name="name">A missing name or a string outside the workflow/1 grammar.</param>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" draft")]
    [InlineData("draft ")]
    [InlineData("sub mit")]
    [InlineData("submit\n")]
    [InlineData("a\0b")]
    [InlineData("a/b")]
    [InlineData("a~b")]
    [InlineData("1start")]
    [InlineData("_start")]
    [InlineData("révise")]
    [InlineData("信号")]
    public void MalformedNamesCannotBecomeAnUnknownStateOrUnhandledSignal(string? name)
    {
        var plan = Article("json");
        AssertInvalid(WorkflowMachine.Decide(plan, name, "submit"), "invalid-state");
        AssertInvalid(WorkflowMachine.Decide(plan, "draft", name), "invalid-signal");
    }

    /// <summary>Checks the argument order before lookup, even for unknown and already closed states.</summary>
    [Fact]
    public void FirstInvalidArgumentWinsBeforeStateLookup()
    {
        var plan = Article("json");
        AssertInvalid(WorkflowMachine.Decide(null, null, null), "missing-plan");
        AssertInvalid(WorkflowMachine.Decide(plan, null, null), "invalid-state");
        AssertInvalid(WorkflowMachine.Decide(plan, "missing", null), "invalid-signal");
        AssertInvalid(WorkflowMachine.Decide(plan, "published", null), "invalid-signal");
    }

    /// <summary>Proves that mixed calls over a shared plan leave no cursor or pending work for another caller.</summary>
    [Fact]
    public void SharedPlanAndEarlierDecisionsSurviveConcurrentCalls()
    {
        var plan = Article("yaml");
        var digest = plan.Digest;
        var first = WorkflowMachine.Decide(plan, "review", "revise");
        var slots = Assert.IsAssignableFrom<IList<string>>(first.Issued);
        Assert.Throws<NotSupportedException>(() => slots.Add("unexpected"));

        Parallel.For(0, 128, index =>
        {
            if (index % 2 == 0)
            {
                Assert.Equal(first, WorkflowMachine.Decide(plan, "review", "revise"));
            }
            else
            {
                AssertDecision(WorkflowMachine.Decide(plan, "draft", "accept"),
                    DecisionDisposition.Unhandled, "no-transition", "draft", false);
            }
        });

        Assert.Equal("draft", plan.Start);
        Assert.Equal(digest, plan.Digest);
        Assert.Equal("draft", plan.States["review"].Transitions["revise"]);
        AssertDecision(first, DecisionDisposition.Applied, "matched-transition", "draft", false);
    }

    private static void AssertInvalid(WorkflowDecision decision, string reason) =>
        AssertDecision(decision, DecisionDisposition.InvalidInput, reason, null, null);

    private static void AssertDecision(WorkflowDecision decision, DecisionDisposition disposition, string reason,
        string? state, bool? terminal)
    {
        Assert.Equal(disposition, decision.Disposition);
        Assert.Equal(reason, decision.Reason);
        Assert.Equal(state, decision.State);
        Assert.Equal(terminal, decision.IsTerminal);
        Assert.Empty(decision.Issued);
    }

    private static WorkflowPlan Article(string format)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "examples", $"publication.{format}");
        return Compile(File.ReadAllText(path), format);
    }

    private static WorkflowPlan Compile(string source, string format)
    {
        var result = new WorkflowCompiler().Compile(source, format);
        Assert.Empty(result.Diagnostics);
        return Assert.IsType<WorkflowPlan>(result.Plan);
    }
}

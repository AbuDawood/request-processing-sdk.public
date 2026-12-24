using System.Transactions;
using RequestProcessing.Core.Messaging.Wolverine;
using Xunit;

namespace RequestProcessing.Core.Messaging.UnitTests;

/// <summary>Exercises SQL route and host admission without starting a provider or opening a connection.</summary>
public sealed class SqlMessageTests
{
    private const string Unit = "editor.referrals";
    private const string Database = "Data Source=unused;Initial Catalog=isolated;Integrated Security=true";
    private static readonly SqlMessageRoute Route = new("m0123456789abcdef", Unit);
    private static readonly CancellationToken Stop = new(true);

    /// <summary>Confines all transport resources to a single deployment and separates the two envelope stores.</summary>
    [Fact]
    public void DeploymentDerivesAllNames()
    {
        var other = new SqlMessageRoute("m0123456789abcdee", Unit);
        Assert.Equal(Unit, Route.Unit);
        Assert.Equal(Route.Scope + "_send", Route.ProducerSchema);
        Assert.Equal(Route.Scope + "_receive", Route.ConsumerSchema);
        Assert.Equal(Route.Scope + "_queues", Route.QueueSchema);
        Assert.Equal(Route.Scope + "_triggers", Route.QueueName);
        Assert.NotEqual(other.QueueSchema, Route.QueueSchema);
        Assert.NotEqual(other.QueueName, Route.QueueName);
    }

    /// <summary>Rejects ambiguous case, unsafe SQL identifiers and endpoint overrides.</summary>
    /// <param name="scope">Unapproved deployment name.</param>
    [Theory]
    [InlineData("")]
    [InlineData("x")]
    [InlineData("01scope")]
    [InlineData("Scope")]
    [InlineData("abc.def")]
    [InlineData("abc_send")]
    [InlineData("abc ")]
    [InlineData("sqlserver://other")]
    [InlineData("abc];drop")]
    [InlineData("m0123456789012345678901234567890")]
    public void RejectsScopeOverrides(string scope) =>
        Assert.Throws<ArgumentException>(() => new SqlMessageRoute(scope, Unit));

    /// <summary>Requires a declared logical sender without any queue address.</summary>
    /// <param name="unit">Missing, ambiguous or untrusted unit.</param>
    [Theory]
    [InlineData("")]
    [InlineData("unbound")]
    [InlineData("editor..referrals")]
    [InlineData("editor.referrals/other")]
    [InlineData("sqlserver://other")]
    public void RejectsMissingOrRoutedUnit(string unit) =>
        Assert.Throws<ArgumentException>(() => new SqlMessageRoute(Route.Scope, unit));

    /// <summary>Checks each entry point against unsafe connections before any provider activity.</summary>
    /// <param name="settings">An invalid or unsafe installation setting.</param>
    /// <returns>Completion after rejecting deployment, staging and listening.</returns>
    [Theory]
    [InlineData("Data Source=unused")]
    [InlineData("Initial Catalog=isolated")]
    [InlineData(Database + ";AttachDbFilename=C:\\other.mdf")]
    [InlineData(Database + ";Failover Partner=other")]
    [InlineData(Database + ";Persist Security Info=true")]
    [InlineData(Database + ";MultipleActiveResultSets=true")]
    [InlineData(Database + ";invalid-setting=private-marker")]
    public async Task RejectsUnsafeSettingsBeforeOpening(string settings)
    {
        var setup = await Assert.ThrowsAsync<ArgumentException>(() => SqlMessageHost.SetupAsync(Route, settings, Stop));
        Assert.DoesNotContain("private-marker", setup.ToString());
        await Assert.ThrowsAsync<ArgumentException>(() => SqlMessageHost.StartProducerAsync(Route, settings, Stop));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            SqlMessageHost.StartConsumerAsync(Route, settings, (_, _) => Task.CompletedTask, Stop));
    }

    /// <summary>Prevents a missing listener from silently turning into a producer or inheriting another transaction.</summary>
    /// <returns>Completion after all invalid entry points have failed closed.</returns>
    [Fact]
    public async Task RequiresExplicitRoleOutsideAmbientTransaction()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => SqlMessageHost.StartConsumerAsync(Route, Database, null!, Stop));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SqlMessageHost.StartProducerAsync(Route, Database, Stop));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SqlMessageHost.SetupAsync(Route, Database, Stop));
        using var transaction = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SqlMessageHost.StartProducerAsync(Route, Database, Stop));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqlMessageHost.StartConsumerAsync(Route, Database, (_, _) => Task.CompletedTask, Stop));
    }
}

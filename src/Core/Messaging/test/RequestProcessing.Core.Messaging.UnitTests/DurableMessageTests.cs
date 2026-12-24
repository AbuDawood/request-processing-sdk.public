using System.Runtime.InteropServices;
using System.Text.Json;
using Xunit;

namespace RequestProcessing.Core.Messaging.UnitTests;

/// <summary>Protects the application message independently of route, storage or wire transport.</summary>
public sealed class DurableMessageTests
{
    /// <summary>Checks that caller and recipient mutations cannot change a later delivery.</summary>
    [Fact]
    public void DetachesOnConstructionAndEveryRead()
    {
        var bytes = new byte[] { 42 };
        var item = Frame(bytes);
        bytes[0] = 11;
        Assert.True(MemoryMarshal.TryGetArray(item.Body, out var slice));
        slice.Array![slice.Offset] = 73;
        Assert.Equal(42, item.Body.Span[0]);
    }

    /// <summary>Preserves all business fields across a detached serialization round trip.</summary>
    [Fact]
    public void PreservesTheOriginalApplicationIdentity()
    {
        var item = Frame(new byte[] { 42 });
        var copy = JsonSerializer.Deserialize<DurableMessage>(JsonSerializer.SerializeToUtf8Bytes(item))!;
        Assert.Equal(item.Id, copy.Id);
        Assert.Equal(item.Contract, copy.Contract);
        Assert.Equal(item.Correlation, copy.Correlation);
        Assert.Equal(item.Cause, copy.Cause);
        Assert.Equal(item.Body.ToArray(), copy.Body.ToArray());
    }

    /// <summary>Bounds data before staging, including the exact upper limit.</summary>
    [Fact]
    public void RequiresIdentityAndBoundedPayload()
    {
        Assert.Equal(1_048_576, Frame(new byte[1_048_576]).Body.Length);
        Assert.Throws<ArgumentException>(() => Frame(new byte[1_048_577]));
        Assert.Throws<ArgumentException>(() => Frame([]));
        Assert.Throws<ArgumentException>(() => new DurableMessage("order@1", Guid.Empty, "link", "cause", new byte[1]));
    }

    /// <summary>Rejects unsafe or ambiguous values in each metadata slot.</summary>
    /// <param name="value">Untrusted field value.</param>
    [Theory]
    [InlineData("")]
    [InlineData("x\n")]
    [InlineData("x y")]
    [InlineData("a/b")]
    [InlineData(".name")]
    [InlineData("a\u202Et")]
    public void RejectsUnsafeMetadata(string value)
    {
        var id = Guid.NewGuid();
        Assert.Throws<ArgumentException>(() => new DurableMessage(value, id, "valid", "cause", new byte[1]));
        Assert.Throws<ArgumentException>(() => new DurableMessage("order@1", id, value, "cause", new byte[1]));
        Assert.Throws<ArgumentException>(() => new DurableMessage("order@1", id, "valid", value, new byte[1]));
    }

    private static DurableMessage Frame(byte[] content) =>
        new("order.created@1", Guid.NewGuid(), "request:7", "prior-command", content);
}

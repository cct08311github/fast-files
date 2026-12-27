using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

public sealed class TransactionLockTests
{
    [Theory]
    [InlineData(0u, 48u)]
    [InlineData(2u, 48u)]
    [InlineData(3u, 48u)]
    [InlineData(uint.MaxValue, 48u)]
    [InlineData(1u, 0u)]
    [InlineData(1u, 43u)]
    [InlineData(1u, 44u)]
    [InlineData(1u, 47u)]
    [InlineData(1u, 49u)]
    public void RequireTheFullActiveOwnerRecord(uint state, uint size)
    {
        var id = Guid.NewGuid();
        Assert.True(TransactionLock.ActiveOwner(id, id, 1, 48));
        Assert.False(TransactionLock.ActiveOwner(id, id, state, size));
    }

    [Fact]
    public void RequireTheSameNonemptyIdentifier()
    {
        var id = Guid.NewGuid();
        Assert.False(TransactionLock.ActiveOwner(Guid.Empty, Guid.Empty, 1, 48));
        Assert.False(TransactionLock.ActiveOwner(id, Guid.Empty, 1, 48));
        Assert.False(TransactionLock.ActiveOwner(id, Guid.NewGuid(), 1, 48));
    }
}

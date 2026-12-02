using JobScheduler.Dal.Connections;
using JobScheduler.Dal.Consistency;
using NSubstitute;

namespace JobScheduler.Dal.UnitTests;

public class ConsistencyResolverTests
{
    private static IReadAfterWriteTracker Tracker(bool inCooldown)
    {
        var tracker = Substitute.For<IReadAfterWriteTracker>();
        tracker.IsInCooldown(Arg.Any<string>()).Returns(inCooldown);
        return tracker;
    }

    [Theory]
    [InlineData(DbRole.ReadOnly)]
    [InlineData(DbRole.Reporting)]
    public void Strong_UsesThePrimary_WhateverTheEventualRole(DbRole eventualRole)
    {
        var decision = ConsistencyResolver.Resolve(ConsistencyLevel.Strong, eventualRole, Tracker(true), "k");

        Assert.Equal(new ConsistencyDecision(ConsistencyLevel.Strong, ConsistencyLevel.Strong, DbRole.ReadWrite, "requested"), decision);
    }

    [Theory]
    [InlineData(DbRole.ReadOnly)]
    [InlineData(DbRole.Reporting)]
    public void Eventual_UsesTheEventualRole_EvenInCooldown(DbRole eventualRole)
    {
        var tracker = Tracker(true);

        var decision = ConsistencyResolver.Resolve(ConsistencyLevel.Eventual, eventualRole, tracker, "k");

        Assert.Equal(new ConsistencyDecision(ConsistencyLevel.Eventual, ConsistencyLevel.Eventual, eventualRole, "requested"), decision);
        tracker.DidNotReceiveWithAnyArgs().IsInCooldown(default!);
    }

    [Fact]
    public void ReadAfterWrite_InCooldown_UsesThePrimary()
    {
        var tracker = Tracker(true);

        var decision = ConsistencyResolver.Resolve(ConsistencyLevel.ReadAfterWrite, DbRole.ReadOnly, tracker, "user:a");

        Assert.Equal(new ConsistencyDecision(ConsistencyLevel.ReadAfterWrite, ConsistencyLevel.Strong, DbRole.ReadWrite, "recent-write"), decision);
        tracker.Received(1).IsInCooldown("user:a");
    }

    [Theory]
    [InlineData(DbRole.ReadOnly)]
    [InlineData(DbRole.Reporting)]
    public void ReadAfterWrite_OutsideCooldown_UsesTheEventualRole(DbRole eventualRole)
    {
        var decision = ConsistencyResolver.Resolve(ConsistencyLevel.ReadAfterWrite, eventualRole, Tracker(false), "user:a");

        Assert.Equal(new ConsistencyDecision(ConsistencyLevel.ReadAfterWrite, ConsistencyLevel.Eventual, eventualRole, "no-recent-write"), decision);
    }

    [Fact]
    public void ReadAfterWrite_WithoutAKey_IsEventual() =>
        Assert.Equal("no-recent-write", ConsistencyResolver.Resolve(ConsistencyLevel.ReadAfterWrite, DbRole.ReadOnly, Tracker(true), null).Reason);

    [Theory]
    [InlineData(DbRole.ReadWrite, ConsistencyLevel.Strong)]
    [InlineData(DbRole.ReadOnly, ConsistencyLevel.Eventual)]
    [InlineData(DbRole.Reporting, ConsistencyLevel.Eventual)]
    public void Fixed_ReportsTheDesignedRole(DbRole role, ConsistencyLevel level) =>
        Assert.Equal(new ConsistencyDecision(level, level, role, "fixed"), ConsistencyResolver.Fixed(role));

    [Fact]
    public void ResolveUntracked_ReadAfterWrite_Throws() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => ConsistencyResolver.ResolveUntracked(ConsistencyLevel.ReadAfterWrite, DbRole.ReadOnly));
}

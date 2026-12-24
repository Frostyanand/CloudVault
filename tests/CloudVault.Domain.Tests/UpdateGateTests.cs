using CloudVault.Core.Domain.Startup;
using Xunit;

namespace CloudVault.Domain.Tests;

public class UpdateGateTests
{
    [Fact] public void Busy_is_not_idle()
    {
        Assert.False(UpdateGate.IsIdle(1, 0, false, 0));
        Assert.False(UpdateGate.IsIdle(0, 5, false, 0));
        Assert.False(UpdateGate.IsIdle(0, 0, true, 0));
        Assert.False(UpdateGate.IsIdle(0, 0, false, 4096));
        Assert.True(UpdateGate.IsIdle(0, 0, false, 0));
    }

    [Fact] public void Needs_an_unbroken_idle_streak()
    {
        var g = new UpdateGate(3);
        Assert.False(g.Observe(true)); Assert.False(g.Observe(true));
        Assert.False(g.Observe(false));           // activity: streak restarts
        Assert.False(g.Observe(true)); Assert.False(g.Observe(true));
        Assert.True(g.Observe(true));
    }
}

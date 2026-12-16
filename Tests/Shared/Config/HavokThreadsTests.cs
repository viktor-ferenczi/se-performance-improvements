using Shared.Config;
using Xunit;

namespace Tests.Shared.Config;

public class HavokThreadsTests
{
    [Fact]
    public void ClusterSizingDoesNotChangeTheStandaloneOrScriptBudget()
    {
        Assert.Equal(2, HavokThreads.AutoForServer("local-node-7"));
        Assert.Equal(HavokThreads.Auto, HavokThreads.AutoForServer(null));
        Assert.Equal(HavokThreads.Auto, HavokThreads.AutoForServer("  "));
        Assert.Equal(
            HavokThreads.AutoForServer(
                System.Environment.GetEnvironmentVariable("CLUSTER_NODE_ID")
            ),
            HavokThreads.ServerAuto
        );
        Assert.Equal(HavokThreads.Auto, ScriptThreads.Auto);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(3, 2)]
    [InlineData(4, 3)]
    [InlineData(7, 6)]
    [InlineData(16, 6)]
    public void AutoReservesOneCoreAndCapsWorkers(int cores, int expected)
    {
        Assert.Equal(expected, HavokThreads.AutoForCoreCount(cores));
    }
}

using System.Linq;
using ServerPlugin.Physics;
using Xunit;
using Cpu = ServerPlugin.Physics.HavokPlacement.Cpu;

namespace Tests.Server;

public class HavokPlacementTests
{
    private static Cpu[] Host(int caches, int cores) =>
        Enumerable
            .Range(0, caches * cores * 2)
            .Select(i =>
            {
                int core = i % (caches * cores);
                return new Cpu(i, core.ToString(), (core / cores).ToString(), 0);
            })
            .ToArray();

    [Theory]
    [InlineData("local-node-1", 1)]
    [InlineData("octahedron-us-node-32", 32)]
    [InlineData("node-x", null)]
    [InlineData(null, null)]
    [InlineData("node-2147483648", null)]
    public void ReadsNodeSuffix(string id, int? expected) =>
        Assert.Equal(expected, HavokPlacement.NodeIndex(id, null));

    [Theory]
    [InlineData("node-7", "0", 0)]
    [InlineData("node-13", "1", 1)]
    [InlineData("replacement", "2", 2)]
    [InlineData(null, "0", null)]
    [InlineData("node-7", "-1", null)]
    [InlineData("node-7", "2147483648", null)]
    [InlineData("node-7", "bad", null)]
    [InlineData("node-7", "", null)]
    public void UsesExplicitLocalIndexOnlyOnClusterNodes(
        string id,
        string localIndex,
        int? expected
    ) => Assert.Equal(expected, HavokPlacement.NodeIndex(id, localIndex));

    // SE-3388: seven nodes with four workers on two groups of eight cores. No node is confined to fewer CPUs than its group.
    [Fact]
    public void EachNodeGetsAllCpusOfOneCache()
    {
        var host = Host(2, 8);
        int[][] groups =
        {
            Enumerable.Range(0, 8).Concat(Enumerable.Range(16, 8)).ToArray(),
            Enumerable.Range(8, 8).Concat(Enumerable.Range(24, 8)).ToArray(),
        };
        for (int node = 0; node < 7; node++)
            Assert.Equal(groups[node % 2], HavokPlacement.Select(host, node, 4));
    }

    [Fact]
    public void SkipsUndersizedCaches()
    {
        // Two cores plus SMT in the first cache, eight cores in the second.
        var host = Host(2, 8).Where(c => c.Id % 16 < 2 || c.Id % 16 >= 8).ToArray();
        var second = Enumerable.Range(8, 8).Concat(Enumerable.Range(24, 8)).ToArray();
        Assert.Equal(second, HavokPlacement.Select(host, 0, 2));
        Assert.Equal(second, HavokPlacement.Select(host, 1, 2));
        Assert.Empty(HavokPlacement.Select(host, 0, 8));
    }

    [Fact]
    public void LeavesOneCacheAndInsufficientCoresAlone()
    {
        Assert.Empty(HavokPlacement.Select(Host(1, 8), 1, 2));
        Assert.Empty(HavokPlacement.Select(Host(2, 2), 1, 2));
        Assert.Equal(new[] { 3, 4, 5, 9, 10, 11 }, HavokPlacement.Select(Host(2, 3), 1, 2));
    }

    [Fact]
    public void UsesOnlyAllowedPerformanceCoresOnHybridHost()
    {
        var host = new[]
        {
            new Cpu(3, "a", "0", 1),
            new Cpu(5, "b", "0", 1),
            new Cpu(7, "c", "0", 1),
            new Cpu(9, "a", "0", 1),
            new Cpu(0, "e", "0", 0),
        };
        Assert.Equal(new[] { 3, 5, 7, 9 }, HavokPlacement.Select(host, 0, 2));
        Assert.Empty(HavokPlacement.Select(host, 0, 3));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(15, true)]
    [InlineData(16, false)]
    [InlineData(24, true)]
    [InlineData(64, true)]
    public void ParsesPerformanceCoreList(int cpu, bool expected) =>
        Assert.Equal(expected, LinuxCpu.Contains("0-15,24,64-67", cpu));
}

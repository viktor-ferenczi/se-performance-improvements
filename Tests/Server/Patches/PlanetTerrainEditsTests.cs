using System.Threading;
using System.Threading.Tasks;
using ServerPlugin.Patches;
using VRageMath;
using Xunit;

namespace Tests.Server.Patches;

public class PlanetTerrainEditsTests
{
    private static readonly BoundingBoxD World = new(new(-1000), new(1000));
    private readonly PlanetTerrainEdits edits = new();

    private bool Edit(int x) =>
        edits.Add(World, Vector3D.Zero, new Vector3I(x, 6, 6), new Vector3I(x, 6, 6));

    private static BoundingBoxD Grid(int x) => new(new(x, 5, 5), new(x + 1, 7, 7));

    [Fact]
    public void OneInvokeForConcurrentEditsAndNoWakeInTheGap()
    {
        int invokes = 0;
        Parallel.For(
            0,
            128,
            i =>
            {
                if (Edit(i % 2 == 0 ? 6 : 806))
                    Interlocked.Increment(ref invokes);
            }
        );
        Assert.Equal(1, invokes);
        Assert.True(edits.Take(out var box));
        Assert.True(box.Intersects(Grid(406)));
        Assert.False(edits.Affects(Grid(406), false));
        Assert.True(edits.Affects(Grid(6), true));
        Assert.True(edits.Affects(Grid(806), false));
    }

    [Fact]
    public void DrillInSameCellLeavesHeldGridAloneUntilItTouchesSupport()
    {
        Assert.True(Edit(6));
        Assert.True(edits.Take(out _));
        Assert.True(edits.Affects(Grid(13), false));
        Assert.False(edits.Affects(Grid(13), true));
        Assert.True(edits.Affects(Grid(8), true));
        Assert.True(Edit(13));
        Assert.False(edits.Affects(Grid(13), true));
        Assert.True(edits.Take(out _));
        Assert.True(edits.Affects(Grid(13), true));
        Assert.False(edits.Affects(Grid(6), true));
        Assert.False(edits.Take(out _));
    }

    [Fact]
    public void RemovedWorldCancelsQueuedWorkAndRejectsLateEdits()
    {
        Assert.False(Edit(2000));
        Assert.True(Edit(6));
        edits.Remove();
        Assert.False(edits.Take(out _));
        Assert.False(Edit(6));
    }
}

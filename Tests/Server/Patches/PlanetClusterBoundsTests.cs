using ServerPlugin.Patches;
using VRageMath;
using Xunit;

namespace Tests.Server.Patches;

public class PlanetClusterBoundsTests
{
    [Fact]
    public void NextMoonTileFitsWithoutChangingTheApproachSide()
    {
        var old = new BoundingBoxD(
            new(12812.5, 125644.5, -118211.5),
            new(22004.5, 129716.5, -110043.5)
        );
        var incoming = new BoundingBoxD(
            new(15360.5, 127168.5, -118735.5),
            new(16384.5, 128192.5, -117711.5)
        );
        var next = new BoundingBoxD(
            new(15360.5, 128192.5, -119759.5),
            new(16384.5, 129216.5, -118735.5)
        );
        var planned = old;
        planned.Min.Z = -119235.5;
        Assert.True(PlanetClusterBounds.TryExtend(old, planned, incoming, 100000, out var result));
        // AddObject checks an additional 10 m at 500 m padding.
        Assert.NotEqual(ContainmentType.Contains, planned.Contains(next.GetInflated(10)));
        Assert.Equal(ContainmentType.Contains, result.Contains(next.GetInflated(10)));
        Assert.Equal(planned.Max, result.Max);
        Assert.Equal(planned.Min.X, result.Min.X);
        Assert.Equal(planned.Min.Y, result.Min.Y);
        Assert.Equal(-120259.5, result.Min.Z);
    }

    [Fact]
    public void CornerOnlyExtendsTheTwoCrossedFaces()
    {
        var old = new BoundingBoxD(new(-2000), new(2000));
        var added = new BoundingBoxD(new(1500, -2524, -512), new(2524, -1500, 512));
        var planned = new BoundingBoxD(new(-2000, -3024, -2000), new(3024, 2000, 2000));
        Assert.True(PlanetClusterBounds.TryExtend(old, planned, added, 100000, out var result));
        Assert.Equal(new Vector3D(4048, 2000, 2000), result.Max);
        Assert.Equal(new Vector3D(-2000, -4048, -2000), result.Min);
        Assert.False(PlanetClusterBounds.TryExtend(old, planned, added, 6000, out _));
    }

    [Fact]
    public void InteriorAndUnrelatedTilesLeaveThePlanAlone()
    {
        var old = new BoundingBoxD(new(-2000), new(2000));
        var planned = new BoundingBoxD(new(-4000), new(4000));
        var inside = new BoundingBoxD(new(-512), new(512));
        var outside = new BoundingBoxD(new(2100), new(3124));
        Assert.False(PlanetClusterBounds.TryExtend(old, planned, inside, 100000, out _));
        Assert.False(PlanetClusterBounds.TryExtend(old, planned, outside, 100000, out _));
    }
}

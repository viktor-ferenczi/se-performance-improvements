using Shared.Patches;
using Xunit;

namespace Tests.Shared.Patches;

public class OreGpsListTest
{
    private static OreKey Key(int x, int material = 1) => new OreKey(7, x, 0, 0, material);

    [Fact]
    public void KeepsTheLatestUniquePositions()
    {
        var list = new OreGpsList(2);
        Assert.True(list.Add(Key(1), "Iron", 1, 2, 3));
        Assert.True(list.Add(Key(2), "Nickel", 4, 5, 6));

        // Found again: no change, keeps its place
        Assert.False(list.Add(Key(1), "Iron", 1, 2, 3));
        Assert.Equal("GPS:Iron:1.00:2.00:3.00:\nGPS:Nickel:4.00:5.00:6.00:\n", list.Text());

        // Another material in the same cell is another position; the oldest drops off
        Assert.True(list.Add(Key(2, 2), "Gold", 7, 8, 9.126));
        Assert.Equal("GPS:Nickel:4.00:5.00:6.00:\nGPS:Gold:7.00:8.00:9.13:\n", list.Text());
    }

    [Fact]
    public void MovedPositionIsUpdatedInPlace()
    {
        var list = new OreGpsList(3);
        list.Add(Key(1), "Iron", 1, 2, 3);
        list.Add(Key(2), "Ice", 0, 0, 0);
        Assert.True(list.Add(Key(1), "Iron", 1, 2, 4));
        Assert.Equal("GPS:Iron:1.00:2.00:4.00:\nGPS:Ice:0.00:0.00:0.00:\n", list.Text());
    }

    [Fact]
    public void CapacityIsClampedAndTrims()
    {
        var list = new OreGpsList(500);
        Assert.Equal(OreGpsList.MaxCapacity, list.Capacity);
        for (var i = 0; i < 150; i++)
            list.Add(Key(i), "Iron", i, 0, 0);

        Assert.Equal(100, list.Count);
        Assert.True(list.SetCapacity(3));
        Assert.Equal(
            "GPS:Iron:147.00:0.00:0.00:\nGPS:Iron:148.00:0.00:0.00:\nGPS:Iron:149.00:0.00:0.00:\n",
            list.Text()
        );
        Assert.False(list.SetCapacity(5));

        list.SetCapacity(-1);
        Assert.Equal(0, list.Count);
        Assert.False(list.Add(Key(1000), "Iron", 0, 0, 0));
        Assert.Equal("", list.Text());
    }
}

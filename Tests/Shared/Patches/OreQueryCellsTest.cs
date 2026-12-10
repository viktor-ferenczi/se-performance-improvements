using System;
using Shared.Patches;
using Xunit;

namespace Tests.Shared.Patches;

public class OreQueryCellsTest
{
    private const int Cell = OreQueryCells.CellSize;

    [Fact]
    public void HalvesCoverEveryCellOnce()
    {
        for (var low = -3; low <= 3; low++)
        for (var high = low; high <= low + 20; high++)
        {
            var middle = OreQueryCells.Middle(low, high);
            for (var cell = low - 2; cell <= high + 2; cell++)
            {
                var inFirst = cell >= low && cell <= middle - 1;
                var inSecond = cell >= middle && cell <= high;
                var expected = cell >= low && cell <= high ? 1 : 0;
                Assert.Equal(expected, (inFirst ? 1 : 0) + (inSecond ? 1 : 0));
            }
        }
    }

    // The vanilla split this replaces: the middle cell twice, and the last one never when
    // high - low is odd
    [Theory]
    [InlineData(0, 4, 5, 6)]
    [InlineData(0, 5, 5, 6)]
    public void VanillaHalvesOverlap(int low, int high, int distinct, int visits)
    {
        var n = Math.Max((high - low) / 2, 1);
        var seen = new System.Collections.Generic.HashSet<int>();
        var count = 0;
        for (var i = 0; i < 2; i++)
        for (var cell = low + i * n; cell <= low + i * n + n; cell++)
        {
            seen.Add(cell);
            count++;
        }

        Assert.Equal(distinct, seen.Count);
        Assert.Equal(visits, count);
    }

    // Every point within the range is in a kept cell
    [Theory]
    [InlineData(50)]
    [InlineData(150)]
    [InlineData(250)]
    public void KeepsEveryPointInRange(double radius)
    {
        var random = new Random(1607);
        for (var sphere = 0; sphere < 20; sphere++)
        {
            var cx = random.NextDouble() * 4096;
            var cy = random.NextDouble() * 4096;
            var cz = random.NextDouble() * 4096;
            for (var i = 0; i < 20000; i++)
            {
                // A point near the surface or inside the sphere
                double x,
                    y,
                    z;
                do
                {
                    x = (random.NextDouble() * 2 - 1) * radius;
                    y = (random.NextDouble() * 2 - 1) * radius;
                    z = (random.NextDouble() * 2 - 1) * radius;
                } while (x * x + y * y + z * z > radius * radius);

                if (i % 2 == 0)
                {
                    var scale = radius / Math.Sqrt(x * x + y * y + z * z + 1e-9) * 0.999999;
                    x *= scale;
                    y *= scale;
                    z *= scale;
                }

                var px = cx + x;
                var py = cy + y;
                var pz = cz + z;
                Assert.True(
                    OreQueryCells.Touches(
                        (int)Math.Floor(px / Cell),
                        (int)Math.Floor(py / Cell),
                        (int)Math.Floor(pz / Cell),
                        cx,
                        cy,
                        cz,
                        radius
                    )
                );
            }
        }
    }

    // A skipped cell has no point within the range: its nearest corner, edge or face is beyond it
    [Fact]
    public void SkipsOnlyCellsOutOfRange()
    {
        var random = new Random(2565);
        for (var sphere = 0; sphere < 50; sphere++)
        {
            var cx = random.NextDouble() * 1024;
            var cy = random.NextDouble() * 1024;
            var cz = random.NextDouble() * 1024;
            var radius = 1 + random.NextDouble() * 250;
            foreach (var (x, y, z) in BoxCells(cx, cy, cz, radius))
            {
                if (OreQueryCells.Touches(x, y, z, cx, cy, cz, radius))
                    continue;

                var nx = Math.Clamp(cx, x * Cell, x * Cell + Cell);
                var ny = Math.Clamp(cy, y * Cell, y * Cell + Cell);
                var nz = Math.Clamp(cz, z * Cell, z * Cell + Cell);
                var d2 = (nx - cx) * (nx - cx) + (ny - cy) * (ny - cy) + (nz - cz) * (nz - cz);
                Assert.True(d2 > radius * radius);
            }
        }
    }

    // At most two thirds of the cells vanilla reads, often about half: its four quarters overlap,
    // n + 1 cells of each half
    [Theory]
    [InlineData(150, 0.7)]
    [InlineData(250, 0.65)]
    public void ReadsAboutHalfOfVanilla(double radius, double maxRatio)
    {
        var random = new Random(4);
        for (var sphere = 0; sphere < 20; sphere++)
        {
            var cx = random.NextDouble() * 1024;
            var cy = random.NextDouble() * 1024;
            var cz = random.NextDouble() * 1024;
            var kept = 0;
            foreach (var (x, y, z) in BoxCells(cx, cy, cz, radius))
            {
                if (OreQueryCells.Touches(x, y, z, cx, cy, cz, radius))
                    kept++;
            }

            int Low(double c) => (int)Math.Floor(c - radius) >> 5;
            int High(double c) => (int)Math.Floor(c + radius) >> 5;
            var nx = Math.Max((High(cx) - Low(cx)) / 2, 1);
            var ny = Math.Max((High(cy) - Low(cy)) / 2, 1);
            var vanilla = 4 * (nx + 1) * (ny + 1) * (High(cz) - Low(cz) + 1);
            Assert.True(kept < vanilla * maxRatio, $"{kept} of {vanilla} cells");
        }
    }

    private static System.Collections.Generic.IEnumerable<(int, int, int)> BoxCells(
        double cx,
        double cy,
        double cz,
        double radius
    )
    {
        int Low(double c) => (int)Math.Floor(c - radius) >> 5;
        int High(double c) => (int)Math.Floor(c + radius) >> 5;
        for (var x = Low(cx); x <= High(cx); x++)
        for (var y = Low(cy); y <= High(cy); y++)
        for (var z = Low(cz); z <= High(cz); z++)
            yield return (x, y, z);
    }
}

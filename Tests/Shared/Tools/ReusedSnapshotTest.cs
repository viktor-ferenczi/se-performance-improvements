using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Shared.Tools;
using Xunit;

namespace Tests.Shared.Tools;

public class ReusedSnapshotTest
{
    private static List<KeyValuePair<int, string>> Walk(ConcurrentDictionary<int, string> d)
    {
        var result = new List<KeyValuePair<int, string>>();
        using var e = ReusedSnapshot<int, string>.Enumerate(d);
        while (e.MoveNext())
            result.Add(e.Current);
        return result;
    }

    [Fact]
    public void EveryWalkOfAPassSeesTheEntries()
    {
        var d = new ConcurrentDictionary<int, string>();
        d[1] = "a";
        d[2] = "b";

        ReusedSnapshot.NewPass();
        var expected = d.OrderBy(kv => kv.Key).ToList();
        Assert.Equal(expected, Walk(d).OrderBy(kv => kv.Key));
        Assert.Equal(expected, Walk(d).OrderBy(kv => kv.Key));
    }

    [Fact]
    public void ANewPassSeesChanges()
    {
        var d = new ConcurrentDictionary<int, string>();
        d[1] = "a";
        ReusedSnapshot.NewPass();
        Assert.Single(Walk(d));

        d[2] = "b";
        ReusedSnapshot.NewPass();
        Assert.Equal(2, Walk(d).Count);

        d.Clear();
        ReusedSnapshot.NewPass();
        Assert.Empty(Walk(d));
    }

    // The point of it: after the first walk of a pass, the walks allocate nothing
    [Fact]
    public void LaterWalksOfAPassDoNotAllocate()
    {
        var d = new ConcurrentDictionary<int, string>();
        for (var i = 0; i < 10; i++)
            d[i] = i.ToString();

        ReusedSnapshot.NewPass();
        Count(d);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var total = 0;
        for (var i = 0; i < 1000; i++)
            total += Count(d);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(10_000, total);
        Assert.Equal(0, allocated);
    }

    private static int Count(ConcurrentDictionary<int, string> d)
    {
        var n = 0;
        var e = ReusedSnapshot<int, string>.Enumerate(d);
        try
        {
            while (e.MoveNext())
                n++;
        }
        finally
        {
            e.Dispose();
        }

        return n;
    }
}

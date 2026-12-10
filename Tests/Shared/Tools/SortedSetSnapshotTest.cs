using System;
using System.Collections.Generic;
using System.Linq;
using Shared.Tools;
using Xunit;

namespace Tests.Shared.Tools;

public class SortedSetSnapshotTest
{
    private static int[] Walk(SortedSet<int> set)
    {
        var items = SortedSetSnapshot<int>.Items(set, out var count);
        return items.Take(count).ToArray();
    }

    [Fact]
    public void ItemsInTheSetsOrder()
    {
        var set = new SortedSet<int>(Comparer<int>.Create((a, b) => b.CompareTo(a))) { 3, 1, 2 };
        Assert.Equal(set.ToArray(), Walk(set));
    }

    [Fact]
    public void FollowsAddsAndRemoves()
    {
        var set = new SortedSet<int> { 1, 2, 3 };
        Assert.Equal(new[] { 1, 2, 3 }, Walk(set));

        set.Add(0);
        Assert.Equal(new[] { 0, 1, 2, 3 }, Walk(set));

        set.Remove(2);
        set.Remove(3);
        Assert.Equal(new[] { 0, 1 }, Walk(set));

        // Remove one and add another: same count, new content
        set.Remove(1);
        set.Add(5);
        Assert.Equal(new[] { 0, 5 }, Walk(set));

        set.Clear();
        Assert.Empty(Walk(set));
    }

    [Fact]
    public void SetsAreCopiedSeparately()
    {
        var a = new SortedSet<int> { 1, 2 };
        var b = new SortedSet<int> { 7 };
        Assert.Equal(new[] { 1, 2 }, Walk(a));
        Assert.Equal(new[] { 7 }, Walk(b));
        Assert.Equal(new[] { 1, 2 }, Walk(a));
    }

    [Fact]
    public void UnchangedSetWithoutGarbage()
    {
        var set = new SortedSet<int>(Enumerable.Range(0, 100));
        SortedSetSnapshot<int>.Items(set, out _);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var sum = 0;
        for (var walk = 0; walk < 1000; walk++)
        {
            var items = SortedSetSnapshot<int>.Items(set, out var count);
            for (var i = 0; i < count; i++)
                sum += items[i];
        }

        // A walk of the SortedSet itself allocates its enumerator's stack; what is left here is
        // the runtime's own warm-up, a few hundred bytes for all walks together
        Assert.Equal(1000 * 4950, sum);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 999);
    }
}

using System.Collections.Generic;
using Shared.Tools;
using Xunit;

namespace Tests.Shared.Tools;

// FixSafeZoneLoop rebuilds a zone's cached entities only when the zone's id set changed, which
// HashSetVersion tells from the set's version and count (SE-2600)
public class HashSetVersionTest
{
    private readonly HashSet<long> set = new HashSet<long>();
    private int version;
    private int count;

    private bool Changed()
    {
        var changed = HashSetVersion<long>.Changed(set, version, count);
        version = HashSetVersion<long>.Of(set);
        count = set.Count;
        return changed;
    }

    [Fact]
    public void EveryChangeOfContentsIsSeen()
    {
        Changed();

        set.Add(1);
        Assert.True(Changed());
        set.Add(2);
        Assert.True(Changed());
        set.Remove(1);
        Assert.True(Changed());

        // A removal and an add of another id keep the count
        set.Remove(2);
        set.Add(3);
        Assert.True(Changed());

        set.UnionWith(new long[] { 4, 5 });
        Assert.True(Changed());
        set.ExceptWith(new long[] { 4 });
        Assert.True(Changed());
        set.Clear();
        Assert.True(Changed());

        // Removing and adding back the same id: same contents, seen as a change, which only
        // costs a rebuild
        set.Add(6);
        Changed();
        set.Remove(6);
        set.Add(6);
        Assert.True(Changed());
    }

    [Fact]
    public void ReadsAreNoChange()
    {
        set.UnionWith(new long[] { 1, 2, 3 });
        Changed();

        Assert.True(set.Contains(2));
        Assert.False(set.Add(2));
        Assert.False(set.Remove(9));
        foreach (var _ in set) { }

        Assert.False(Changed());
    }
}

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace Shared.Tools;

// The items of a SortedSet as an array, copied again only after the set changed. Walking a
// SortedSet allocates: its enumerator keeps a stack of tree nodes. The copy is per set, so
// keep the walks of one set on one thread.
public static class SortedSetSnapshot<T>
{
    private static readonly AccessTools.FieldRef<SortedSet<T>, int> Version =
        AccessTools.FieldRefAccess<SortedSet<T>, int>("version");

    private sealed class Copy
    {
        public int Version = int.MinValue;
        public int Count;
        public T[] Items = Array.Empty<T>();
    }

    private static readonly ConditionalWeakTable<SortedSet<T>, Copy> Copies =
        new ConditionalWeakTable<SortedSet<T>, Copy>();

    // Sets count to the number of items; the array may be longer
    public static T[] Items(SortedSet<T> set, out int count)
    {
        var copy = Copies.GetOrCreateValue(set);
        var version = Version(set);
        if (copy.Version != version || copy.Count != set.Count)
        {
            if (copy.Items.Length < set.Count)
                copy.Items = new T[set.Count];
            else
                Array.Clear(copy.Items, 0, copy.Items.Length);
            set.CopyTo(copy.Items);
            copy.Count = set.Count;
            copy.Version = version;
        }

        count = copy.Count;
        return copy.Items;
    }
}

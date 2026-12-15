using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace ServerPlugin.Patches;

// IsNpcFaction looks up the same immutable tag in both dictionaries on every
// relay hop. Share only its hash, never the lookup result or access decision.
internal sealed class FactionTagComparer : IEqualityComparer<string>
{
    public static readonly FactionTagComparer Instance = new();
    private const int Size = 128;

    [ThreadStatic]
    private static (string Tag, int Hash)[] entries;

    internal static void Install<T>(ref Dictionary<string, T> index)
    {
        if (
            index.Count == 0
            && ReferenceEquals(index.Comparer, StringComparer.InvariantCultureIgnoreCase)
        )
            index = new Dictionary<string, T>(FactionTagComparer.Instance);
    }

    public bool Equals(string x, string y) =>
        StringComparer.InvariantCultureIgnoreCase.Equals(x, y);

    public int GetHashCode(string tag)
    {
        if (tag == null)
            throw new ArgumentNullException(nameof(tag));

        var cache = entries ??= new (string, int)[Size];
        ref var entry = ref cache[RuntimeHelpers.GetHashCode(tag) & (Size - 1)];
        if (!ReferenceEquals(entry.Tag, tag))
            entry = (tag, StringComparer.InvariantCultureIgnoreCase.GetHashCode(tag));
        return entry.Hash;
    }
}

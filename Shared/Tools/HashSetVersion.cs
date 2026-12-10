using System.Collections.Generic;
using HarmonyLib;

namespace Shared.Tools;

// A HashSet<T> counts its modifications in a private field, which its enumerator checks:
// _version on .NET, m_version on .NET Framework. On .NET, Remove does not count (removal while
// enumerating is allowed there), but every add does. So a set whose version and count are both
// unchanged since the last look has the same contents: an add changes the version, and
// removals alone change the count. Changed() compares both.
public static class HashSetVersion<T>
{
    public static readonly AccessTools.FieldRef<HashSet<T>, int> Of = AccessTools.FieldRefAccess<
        HashSet<T>,
        int
    >(AccessTools.Field(typeof(HashSet<T>), "_version") != null ? "_version" : "m_version");

    public static bool Changed(HashSet<T> set, int version, int count) =>
        Of(set) != version || set.Count != count;
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ServerPlugin.Physics;

internal static class HavokPlacement
{
    internal sealed class Cpu(int id, string core, string cache, int performance)
    {
        internal readonly int Id = id;
        internal readonly string Core = core;
        internal readonly string Cache = cache;
        internal readonly int Performance = performance;
    }

    internal static int? NodeIndex(string name, string localIndex)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        var value = localIndex ?? name.Substring(name.LastIndexOf('-') + 1);
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            ? index
            : null;
    }

    // The CPUs of one L3 group for all threads of a node, with SMT siblings. Not one CPU per thread: a host can have more
    // nodes than room for that, and .NET gives every later thread the game thread's mask (SE-3388).
    internal static int[] Select(IReadOnlyList<Cpu> topology, int index, int workers)
    {
        if (topology.Count == 0 || workers < 1)
            return Array.Empty<int>();
        var best = topology.Max(c => c.Performance);
        if (topology.All(c => c.Performance == best && c.Cache == topology[0].Cache))
            return Array.Empty<int>();
        var groups = topology
            .Where(c => c.Performance == best)
            .OrderBy(c => c.Id)
            .GroupBy(c => c.Cache)
            .Where(g => g.Select(c => c.Core).Distinct().Count() > workers)
            .Select(g => g.Select(c => c.Id).ToArray())
            .ToArray();
        return groups.Length == 0 ? Array.Empty<int>() : groups[index % groups.Length];
    }
}

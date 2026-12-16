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

    // Game thread first. Havok and the later PB phase take as many following cores as they need.
    internal static int[] Select(IReadOnlyList<Cpu> topology, int index, int workers)
    {
        if (topology.Count == 0 || workers < 1)
            return Array.Empty<int>();
        var best = topology.Max(c => c.Performance);
        if (topology.All(c => c.Performance == best && c.Cache == topology[0].Cache))
            return Array.Empty<int>();
        int count = workers + 1;
        var groups = topology
            .Where(c => c.Performance == best)
            .OrderBy(c => c.Id)
            .GroupBy(c => c.Cache)
            .Select(g => g.GroupBy(c => c.Core).Select(c => c.First().Id).ToArray())
            .Where(cores => cores.Length >= count)
            .ToArray();
        if (groups.Length == 0)
            return Array.Empty<int>();
        var cores = groups[index % groups.Length];
        // Rotate the starting core for nodes that share this cache.
        int offset = (int)((1L + (long)(index / groups.Length) * count) % cores.Length);
        return Enumerable
            .Range(0, cores.Length)
            .Select(i => cores[(offset + i) % cores.Length])
            .ToArray();
    }
}

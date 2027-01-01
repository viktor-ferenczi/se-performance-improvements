using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Cpu = ServerPlugin.Physics.HavokPlacement.Cpu;

namespace ServerPlugin.Physics;

internal static class LinuxCpu
{
    [DllImport("libc")]
    internal static extern int gettid();

    [DllImport("libc", SetLastError = true)]
    private static extern int sched_getaffinity(int thread, UIntPtr size, [Out] byte[] mask);

    [DllImport("libc", SetLastError = true)]
    private static extern int sched_setaffinity(int thread, UIntPtr size, byte[] mask);

    internal static byte[] Allowed(int thread)
    {
        var mask = new byte[128];
        if (sched_getaffinity(thread, (UIntPtr)mask.Length, mask) != 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return mask;
    }

    internal static byte[] Mask(int length, IEnumerable<int> cpus)
    {
        var mask = new byte[length];
        foreach (var cpu in cpus)
            mask[cpu / 8] |= (byte)(1 << (cpu % 8));
        return mask;
    }

    internal static void PlaceScriptWorker(
        int index,
        int[] cpus,
        byte[] allowed,
        ConcurrentStack<Action> restore
    )
    {
        int thread = gettid();
        var original = Allowed(thread);
        var group = Mask(allowed.Length, cpus);
        // Late workers start with the game thread's mask. Respect an unrelated mask already
        // assigned to an existing worker.
        if (original.SequenceEqual(group))
            original = allowed;
        else if (!original.SequenceEqual(allowed))
            return;
        Set(thread, index < cpus.Length ? group : allowed);
        restore.Push(() => Set(thread, original));
    }

    internal static void Set(int thread, byte[] mask)
    {
        if (sched_setaffinity(thread, (UIntPtr)mask.Length, mask) != 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    internal static IEnumerable<int> Workers()
    {
        foreach (var path in Directory.EnumerateDirectories("/proc/self/task"))
        {
            string name;
            try
            {
                name = File.ReadAllText(path + "/comm").Trim();
            }
            catch (FileNotFoundException)
            {
                continue;
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }
            if (name.StartsWith("HkThread_", StringComparison.Ordinal))
                yield return int.Parse(Path.GetFileName(path));
        }
    }

    internal static bool Contains(string list, int id)
    {
        foreach (var range in list.Split(','))
        {
            var ends = range.Split('-');
            if (int.Parse(ends[0]) <= id && id <= int.Parse(ends[ends.Length - 1]))
                return true;
        }
        return false;
    }

    internal static List<Cpu> Read(byte[] mask)
    {
        var result = new List<Cpu>();
        const string performance = "/sys/bus/event_source/devices/cpu_core/cpus";
        var fast = File.Exists(performance) ? File.ReadAllText(performance).Trim() : null;
        for (int id = 0; id < mask.Length * 8; id++)
        {
            if ((mask[id / 8] & (1 << (id % 8))) == 0)
                continue;
            var path = "/sys/devices/system/cpu/cpu" + id;
            var cache = Directory
                .EnumerateDirectories(path + "/cache", "index*")
                .FirstOrDefault(d => File.ReadAllText(d + "/level").Trim() == "3");
            if (cache == null)
                return new List<Cpu>();
            result.Add(
                new Cpu(
                    id,
                    File.ReadAllText(path + "/topology/thread_siblings_list").Trim(),
                    File.ReadAllText(cache + "/shared_cpu_list").Trim(),
                    fast != null && Contains(fast, id) ? 1 : 0
                )
            );
        }
        return result;
    }
}

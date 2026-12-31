using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.InteropServices;
using PluginSdk.Logging;
using ServerPlugin.Config;
using Shared.Config;
using Shared.Patches;

namespace ServerPlugin.Physics;

internal sealed class HavokAffinity(Logger log)
{
    private readonly ConcurrentStack<Action> restore = new();

    internal void Apply(PerformanceConfig config)
    {
        if (
            !config.Enabled
            || !config.PinHavokThreads
            || config.HavokThreadCountMode == HavokThreadCountMode.Game
        )
            return;
        var id = Environment.GetEnvironmentVariable("CLUSTER_NODE_ID");
        var localIndex = Environment.GetEnvironmentVariable("CLUSTER_NODE_LOCAL_INDEX");
        if (
            HavokPlacement.NodeIndex(id, localIndex) is not int index
            || Environment.GetEnvironmentVariable("CLUSTER_NODE_ROLE") == "WA"
        )
            return;
        try
        {
            var linux = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
            if (!linux && !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;
            int main = linux ? LinuxCpu.gettid() : WindowsCpu.GetCurrentThreadId();
            var workers = (linux ? LinuxCpu.Workers() : WindowsCpu.Workers())
                .OrderBy(x => x)
                .ToList();
            if (workers.Count != config.HavokThreadCount)
            {
                log.Info(
                    $"Skipping CPU placement for {id}: found {workers.Count} named Havok workers, expected {config.HavokThreadCount}"
                );
                return;
            }
            var threads = new[] { main }.Concat(workers).ToArray();
            var allowed = linux ? LinuxCpu.Allowed(main) : null;
            var topology = linux ? LinuxCpu.Read(allowed) : WindowsCpu.Read();
            var cpus = HavokPlacement.Select(topology, index, workers.Count);
            if (cpus.Length == 0)
                return;
            var windowsMask = linux ? 0 : cpus.Aggregate(0UL, (mask, cpu) => mask | 1UL << cpu);
            foreach (var thread in threads)
            {
                if (linux)
                {
                    var original = LinuxCpu.Allowed(thread);
                    if (!original.SequenceEqual(allowed))
                        throw new InvalidOperationException(
                            "Existing thread affinity differs from the game thread"
                        );
                    LinuxCpu.Set(thread, LinuxCpu.Mask(allowed.Length, cpus));
                    restore.Push(() => LinuxCpu.Set(thread, original));
                }
                else
                {
                    var old = WindowsCpu.Set(thread, windowsMask);
                    restore.Push(() => WindowsCpu.Set(thread, old));
                    if ((old & windowsMask) != windowsMask)
                        throw new InvalidOperationException("CPUs outside existing affinity");
                }
            }
            var pool = ScriptScheduler.Workers;
            pool.ConfigureWorker = i =>
            {
                try
                {
                    if (linux)
                        LinuxCpu.PlaceScriptWorker(i, cpus, allowed, restore);
                    else if (i < cpus.Length)
                    {
                        var thread = WindowsCpu.GetCurrentThreadId();
                        var old = WindowsCpu.Set(thread, windowsMask);
                        if ((old & windowsMask) != windowsMask)
                            WindowsCpu.Set(thread, old);
                        else
                            restore.Push(() => WindowsCpu.Set(thread, old));
                    }
                }
                catch (Exception ex)
                {
                    log.Error($"Could not place PB worker {i}", ex);
                }
            };
            restore.Push(() => pool.ConfigureWorker = null);
            log.Info(
                $"CPU placement for {id} (index {index}): game thread {main} and Havok workers {string.Join(",", workers)} share CPUs {string.Join(",", cpus)}"
            );
        }
        catch (Exception ex)
        {
            Restore();
            log.Error("Could not place Havok threads", ex);
        }
    }

    internal void Restore()
    {
        while (restore.TryPop(out var reset))
        {
            try
            {
                reset();
            }
            catch (Exception ex)
            {
                log.Error("Could not restore CPU affinity", ex);
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using PluginSdk.Logging;
using ServerPlugin.Config;
using Shared.Config;

namespace ServerPlugin.Physics;

internal sealed class HavokAffinity(Logger log)
{
    private readonly Stack<Action> restore = new();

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
            foreach (var pair in threads.Zip(cpus, (thread, cpu) => (thread, cpu)))
            {
                if (linux)
                {
                    var original = LinuxCpu.Allowed(pair.thread);
                    if (!original.SequenceEqual(allowed))
                        throw new InvalidOperationException(
                            "Existing thread affinity differs from the game thread"
                        );
                    var mask = new byte[allowed.Length];
                    mask[pair.cpu / 8] = (byte)(1 << (pair.cpu % 8));
                    if (pair.thread == main)
                    {
                        LinuxStepAffinity.Current = new LinuxStepAffinity(main, mask, OnFailure);
                        restore.Push(() => LinuxStepAffinity.Current = null);
                        continue;
                    }
                    LinuxCpu.Set(pair.thread, mask);
                    restore.Push(() => LinuxCpu.Set(pair.thread, original));
                }
                else
                {
                    var old = WindowsCpu.Set(pair.thread, 1UL << pair.cpu);
                    restore.Push(() => WindowsCpu.Set(pair.thread, old));
                    if ((old & (1UL << pair.cpu)) == 0)
                        throw new InvalidOperationException("CPU outside existing affinity");
                }
            }
            log.Info(
                $"CPU placement for {id} (index {index}): game thread {main} and Havok workers {string.Join(",", workers)} on CPUs {string.Join(",", cpus)}"
            );
        }
        catch (Exception ex)
        {
            OnFailure(ex);
        }
    }

    private void OnFailure(Exception ex)
    {
        Restore();
        log.Error("Could not place Havok threads", ex);
    }

    internal void Restore()
    {
        while (restore.Count > 0)
        {
            try
            {
                restore.Pop()();
            }
            catch (Exception ex)
            {
                log.Error("Could not restore CPU affinity", ex);
            }
        }
    }
}

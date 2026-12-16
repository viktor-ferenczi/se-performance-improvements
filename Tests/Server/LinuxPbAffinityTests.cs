using System;
using System.Collections.Concurrent;
using System.Linq;
using ServerPlugin.Physics;
using Shared.Tools;
using Xunit;

namespace Tests.Server;

public class LinuxPbAffinityTests
{
    [Fact]
    public void ExistingAndLateWorkersReusePhysicsCoresWithoutMovingTheMainThread()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var allowed = LinuxCpu.Allowed(0);
        var cpus = Enumerable
            .Range(0, allowed.Length * 8)
            .Where(i => (allowed[i / 8] & (1 << (i % 8))) != 0)
            .Take(3)
            .ToArray();
        var pool = new WorkerPool("PB test");
        var restore = new ConcurrentStack<Action>();
        pool.Run(2, _ => Assert.Equal(allowed, LinuxCpu.Allowed(0)));
        var gameMask = LinuxCpu.Single(allowed.Length, cpus[0]);
        try
        {
            LinuxCpu.Set(0, gameMask);
            pool.ConfigureWorker = i => LinuxCpu.PlaceScriptWorker(i, cpus, allowed, restore);
            for (var pass = 0; pass < 2; pass++)
            {
                pool.Run(
                    6,
                    i =>
                    {
                        var expected =
                            i < cpus.Length ? LinuxCpu.Single(allowed.Length, cpus[i]) : allowed;
                        Assert.Equal(expected, LinuxCpu.Allowed(0));
                    }
                );
                Assert.Equal(gameMask, LinuxCpu.Allowed(0));
                Assert.Equal(5, restore.Count);
            }
        }
        finally
        {
            LinuxCpu.Set(0, allowed);
            pool.ConfigureWorker = null;
            while (restore.TryPop(out var reset))
                reset();
        }
        pool.Run(6, _ => Assert.Equal(allowed, LinuxCpu.Allowed(0)));
    }
}

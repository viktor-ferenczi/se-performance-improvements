using System;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Sandbox.Engine.Physics;
using ServerPlugin.Physics;
using Shared.Tools;
using Xunit;

namespace Sandbox.Engine.Physics
{
    internal sealed class MyPhysics
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void StepWorlds(Action step) => step();
    }
}

namespace Tests.Server
{
    public class LinuxStepAffinityTests
    {
        [Fact]
        public void RestoresGameMaskBeforeLateWorkersStartEvenAfterPhysicsThrows()
        {
            if (!OperatingSystem.IsLinux())
                return;
            var original = LinuxCpu.Allowed(0);
            var cpu = Enumerable
                .Range(0, original.Length * 8)
                .First(i => (original[i / 8] & (1 << (i % 8))) != 0);
            var pinned = new byte[original.Length];
            pinned[cpu / 8] = (byte)(1 << (cpu % 8));
            var harmony = new Harmony("test.linux.step.affinity");
            var physics = new MyPhysics();
            Exception failure = null;
            try
            {
                harmony.CreateClassProcessor(typeof(LinuxStepAffinity)).Patch();
                LinuxStepAffinity.Current = new LinuxStepAffinity(
                    LinuxCpu.gettid(),
                    pinned,
                    ex => failure = ex
                );
                physics.StepWorlds(() => Assert.Equal(pinned, LinuxCpu.Allowed(0)));
                Assert.Equal(original, LinuxCpu.Allowed(0));
                var error = new InvalidOperationException("physics failed");
                Assert.Same(
                    error,
                    Assert.Throws<InvalidOperationException>(() =>
                        physics.StepWorlds(() =>
                        {
                            Assert.Equal(pinned, LinuxCpu.Allowed(0));
                            throw error;
                        })
                    )
                );
                Assert.Equal(original, LinuxCpu.Allowed(0));
                var workers = new WorkerPool("PB worker");
                workers.Run(6, _ => Assert.Equal(original, LinuxCpu.Allowed(0)));
                Assert.Null(failure);
            }
            finally
            {
                LinuxStepAffinity.Current = null;
                LinuxCpu.Set(0, original);
                harmony.UnpatchAll(harmony.Id);
            }
        }
    }
}

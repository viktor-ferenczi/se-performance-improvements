using System;
using System.Threading;
using HarmonyLib;
using ParallelTasks;
using Shared.Config;
using VRage.Platform.Windows.Sys;

namespace Shared.Patches
{
    // Sets the worker counts of the game's task scheduler for the SE-3031 benchmarks.
    //
    // MySandboxGame.InitMultithreading passes MyVRage.Platform.System.ExplicitWorkerSetup to the
    // PrioritizedScheduler constructor. MyWindowsSystem answers null there, so the game sizes the
    // groups from the core count. The postfix answers with the configured counts and the game's own
    // priority mapping and thread priorities.
    //
    // Installed from Preloader.Finish, because the dedicated server calls InitMultithreading before
    // MyInitializer.InvokeBeforeRun. The game log does not exist yet at that point, so messages go
    // to stderr. Nothing is patched while the option is unset.
    public static class SchedulerWorkersPatch
    {
        private static PrioritizedScheduler.ExplicitWorkerSetup setup;

        public static void Install()
        {
#if MAGNETAR
            const bool dedicated = true;
#else
            const bool dedicated = false;
#endif
            try
            {
                var counts = SchedulerWorkers.Parse(
                    Environment.GetEnvironmentVariable(SchedulerWorkers.Variable),
                    Environment.ProcessorCount,
                    dedicated
                );
                if (counts == null)
                    return;

                setup = new PrioritizedScheduler.ExplicitWorkerSetup
                {
                    MappingPriorityToWorker = new[] { 0, 1, 1, 1, 2 },
                    WorkerCount = counts,
                    MappingWorkerToThreadPriority = new[]
                    {
                        ThreadPriority.Highest,
                        ThreadPriority.Normal,
                        ThreadPriority.Lowest,
                    },
                };

                new Harmony("Performance.SchedulerWorkers").Patch(
                    AccessTools.PropertyGetter(
                        typeof(MyWindowsSystem),
                        nameof(MyWindowsSystem.ExplicitWorkerSetup)
                    ),
                    postfix: new HarmonyMethod(typeof(SchedulerWorkersPatch), nameof(Postfix))
                );
                Console.Error.WriteLine(
                    $"Performance: scheduler workers set to [{string.Join(", ", counts)}]"
                );
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"Performance: scheduler workers not set: {e}");
            }
        }

        private static void Postfix(ref PrioritizedScheduler.ExplicitWorkerSetup? __result) =>
            __result = setup;
    }
}

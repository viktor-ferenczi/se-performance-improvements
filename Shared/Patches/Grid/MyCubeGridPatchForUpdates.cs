using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Sandbox.Game.Entities;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage.ModAPI;

namespace Shared.Patches
{
    // A grid's update callbacks wait in its own queues, guarded by a lock on the grid's
    // m_updateQueues. A callback scheduled or descheduled on a queue while that queue is being
    // dispatched can't go into the list being walked, so the game parks the change in
    // m_pendingAddedUpdates, a static list shared by every grid, and applies it in EndUpdate once
    // the dispatch is over. Each of those Schedule, DeSchedule and EndUpdate calls locks the static
    // list, and EndUpdate scans all of it for the grid's own entries while it applies them. With
    // parallel grid updates the workers and the main thread could queue up on that one lock.
    //
    // Measured on a dedicated server (SE-2595), the static list is hardly used: about once per
    // frame in a modded base world with 200 grids, never in a 706-grid space world, and nobody
    // waited on its lock. The lock waits seen in CPU profiles there belong to the grid's own lock,
    // which this keeps. So the option is off by default on both sides.
    //
    // The prefixes are the game's three methods with a list of the grid's own in place of the
    // static one. That list is only touched under the grid's own lock, so it needs no lock of its
    // own. EndUpdate applies the changes from the last to the first, as the game does.
    //
    // One difference: in the game, another grid's EndUpdate removes its own entries with
    // RemoveAtFast, which moves the last entry of the shared list into the gap. So the order in
    // which a grid's changes were applied depended on what other grids did at the same time, and a
    // callback scheduled and then descheduled during one dispatch could stay or go. Here it is
    // always last to first, which is what the game does when no other grid interferes.
    //
    // Either way of patching costs: Harmony's copy of the three methods, even unchanged, made a
    // synthetic update load 15% slower, and these prefixes cost about as much.
    //
    // Startup only. On .NET 10 the JIT inlines Dispatch, BeginUpdate and EndUpdate into the grid's
    // update methods, so code compiled before a patch at runtime could keep the game's EndUpdate,
    // and the changes parked by the patched Schedule would never be applied.
    [HarmonyPatch(typeof(MyCubeGrid))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class MyCubeGridPatchForUpdates
    {
        private static IPluginConfig Config => Common.Config;
        private static bool enabled;

        public static void Configure()
        {
            enabled = Config.Enabled && Config.FixGridUpdates;
        }

        private static bool Prepare() => enabled;

        // Lock free reads on .NET; .NET Framework takes a short lock of its own in the lookup
        private static readonly ConditionalWeakTable<
            MyCubeGrid,
            List<MyCubeGrid.QueuedUpdateChange>
        > Parked = new ConditionalWeakTable<MyCubeGrid, List<MyCubeGrid.QueuedUpdateChange>>();

        private static readonly AccessTools.FieldRef<MyCubeGrid, Action> OnDeschedule =
            AccessTools.FieldRefAccess<MyCubeGrid, Action>("OnDeschedule");

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MyCubeGrid.Schedule))]
        [EnsureCode("80df8715")]
        private static bool SchedulePrefix(
            MyCubeGrid __instance,
            MyCubeGrid.UpdateQueue queue,
            Action callback,
            int priority,
            bool parallel
        )
        {
            var grid = __instance;
            lock (grid.m_updateQueues)
            {
                if (grid.m_updateInProgress == queue)
                {
                    Parked
                        .GetOrCreateValue(grid)
                        .Add(
                            MyCubeGrid.QueuedUpdateChange.MakeAdd(
                                callback,
                                priority,
                                queue,
                                grid,
                                parallel
                            )
                        );
                    grid.m_hasDelayedUpdate = true;
                    return false;
                }

                var list = grid.GetQueue(queue);
                for (var i = 0; i < list.Count; i++)
                {
                    if (list[i].Callback == callback)
                        return false;
                }

                list.Insert(
                    MyCubeGrid.FindInsertion(list, priority),
                    new MyCubeGrid.Update(callback, priority, parallel)
                );

                if (parallel)
                {
                    if (
                        Interlocked.Increment(ref grid.m_totalQueuedParallelUpdates) == 1
                        && grid.InScene
                    )
                        MyEntities.Orchestrator.EntityFlagsChanged(grid);
                    return false;
                }

                switch (queue)
                {
                    case MyCubeGrid.UpdateQueue.BeforeSimulation:
                    case MyCubeGrid.UpdateQueue.OnceBeforeSimulation:
                        if (
                            Interlocked.Increment(ref grid.m_totalQueuedSynchronousUpdatesBefore)
                            == 1
                        )
                        {
                            grid.NeedsUpdate &= ~MyEntityUpdateEnum.EACH_FRAME_AFTER;
                            grid.NeedsUpdate |= MyEntityUpdateEnum.EACH_FRAME;
                        }
                        break;

                    case MyCubeGrid.UpdateQueue.AfterSimulation:
                    case MyCubeGrid.UpdateQueue.OnceAfterSimulation:
                        if (
                            Interlocked.Increment(ref grid.m_totalQueuedSynchronousUpdatesAfter)
                            == 1
                        )
                        {
                            if (grid.m_totalQueuedSynchronousUpdatesBefore == 0)
                            {
                                grid.NeedsUpdate &= ~MyEntityUpdateEnum.EACH_FRAME;
                                grid.NeedsUpdate |= MyEntityUpdateEnum.EACH_FRAME_AFTER;
                            }
                            else
                            {
                                grid.NeedsUpdate &= ~MyEntityUpdateEnum.EACH_FRAME_AFTER;
                                grid.NeedsUpdate |= MyEntityUpdateEnum.EACH_FRAME;
                            }
                        }
                        break;
                }
            }

            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MyCubeGrid.DeSchedule))]
        [EnsureCode("5b62b89b")]
        private static bool DeSchedulePrefix(
            MyCubeGrid __instance,
            MyCubeGrid.UpdateQueue queue,
            Action callback
        )
        {
            var grid = __instance;
            lock (grid.m_updateQueues)
            {
                var list = grid.GetQueue(queue);
                if (grid.m_updateInProgress == queue)
                {
                    Parked
                        .GetOrCreateValue(grid)
                        .Add(MyCubeGrid.QueuedUpdateChange.MakeRemove(callback, queue, grid));
                    grid.m_hasDelayedUpdate = true;
                    return false;
                }

                int i;
                for (i = 0; i < list.Count && list[i].Callback != callback; i++) { }

                if (i < list.Count)
                {
                    var update = list[i];
                    update.SetRemoved();
                    list[i] = update;
                }
            }

            OnDeschedule(grid)?.Invoke();
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MyCubeGrid.EndUpdate))]
        [EnsureCode("7eec0b6f")]
        private static bool EndUpdatePrefix(MyCubeGrid __instance)
        {
            var grid = __instance;
            lock (grid.m_updateQueues)
            {
                grid.m_updateInProgress = MyCubeGrid.UpdateQueue.Invalid;
                if (grid.m_hasDelayedUpdate)
                {
                    var parked = Parked.GetOrCreateValue(grid);
                    for (var i = parked.Count - 1; i >= 0; i--)
                    {
                        var change = parked[i];
                        if (change.Add)
                            grid.Schedule(
                                change.Queue,
                                change.Callback,
                                change.Priority,
                                change.Parallel
                            );
                        else
                            grid.DeSchedule(change.Queue, change.Callback);
                        parked.RemoveAt(i);
                    }
                    grid.m_hasDelayedUpdate = false;
                }

                if (grid.m_totalQueuedSynchronousUpdatesBefore == 0)
                {
                    grid.NeedsUpdate &= ~MyEntityUpdateEnum.EACH_FRAME;
                    if (grid.m_totalQueuedSynchronousUpdatesAfter != 0)
                        grid.NeedsUpdate |= MyEntityUpdateEnum.EACH_FRAME_AFTER;
                }

                if (grid.m_totalQueuedSynchronousUpdatesAfter == 0)
                {
                    grid.NeedsUpdate &= ~MyEntityUpdateEnum.EACH_FRAME_AFTER;
                }
                else if (grid.m_totalQueuedParallelUpdates == 0 && grid.InScene)
                {
                    if (grid.m_previousUpdateFlags != grid.UpdateFlags)
                        MyEntities.Orchestrator.EntityFlagsChanged(grid);
                    grid.m_previousUpdateFlags = grid.UpdateFlags;
                }
            }

            return false;
        }
    }
}

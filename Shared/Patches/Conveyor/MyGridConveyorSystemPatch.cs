using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.GameSystems;
using Sandbox.Game.GameSystems.Conveyors;
using Shared.Config;
using Shared.Logging;
using Shared.Plugin;
using Shared.Stats;
using Shared.Tools;
using VRage;
using VRage.Game;
using TLogicalGroup = VRage.Groups.MyGroups<
    Sandbox.Game.Entities.MyCubeGrid,
    Sandbox.Game.Entities.MyGridLogicalGroupData
>.Group;
// Keyed by the entity ids of the two blocks in the order asked: a sorter connects them one way only
using TReachableCache = Shared.Tools.UintCache<System.ValueTuple<long, long>>;

namespace Shared.Patches
{
    // ReSharper disable once UnusedType.Global
    [HarmonyPatch(typeof(MyGridConveyorSystem))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    public static class MyGridConveyorSystemPatch
    {
        private static IPluginLogger Log => Common.Logger;
        private static IPluginConfig Config => Common.Config;

        // Applied only while the option is on, see OptionalPatch. The cache invalidation on
        // grid changes (MyCubeGridPatchForConveyor) stays applied.
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MyGridConveyorSystemPatch),
            () => Config.FixConveyor
        );

        private static bool Prepare() => Optional.Prepare();

        private static readonly RwLockDictionary<TLogicalGroup, TReachableCache> ReachableCaches =
            new RwLockDictionary<TLogicalGroup, TReachableCache>();

        // Bumped whenever a conveyor network may have changed (the same events which invalidate
        // the reachability caches above). Other caches derived from conveyor network walks, like
        // the master assembler candidates in MyAssemblerPatch, compare against it on lookup.
        public static long Generation => Interlocked.Read(ref generation);
        private static long generation;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static TReachableCache CreateCache()
        {
            return new TReachableCache(999999999, 16, collectStats: true);
        }

        // Reads the conveyor counters into the snapshot, resetting them. The per-group
        // reachability caches are aggregated into a single hit-rate entry.
        public static void CaptureStatistics(StatisticsSnapshot snapshot)
        {
            long lookups = 0,
                hits = 0,
                size = 0;

            ReachableCaches.BeginReading();
            foreach (var cache in ReachableCaches.Values)
            {
                var sample = cache.Sample();
                lookups += sample.Lookups;
                hits += sample.Hits;
                size += sample.Size;
            }
            ReachableCaches.FinishReading();

            snapshot.Caches.Add(new CacheStatEntry("Conveyor.Reachable", lookups, hits, size));

            var pull = Stats.Sample();
            snapshot.PullItem = pull.PullItem;
            snapshot.PullItems = pull.PullItems;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Update()
        {
            Optional.Update();
            PullStats.Update();

            if (!Config.FixConveyor && ReachableCaches.Count != 0)
            {
                // Drop all caches on turning OFF this fix
                ReachableCaches.BeginWriting();
                ReachableCaches.Clear();
                ReachableCaches.FinishWriting();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void InvalidateCache(MyCubeGrid grid)
        {
            if (grid == null)
            {
                return;
            }

            Interlocked.Increment(ref generation);

            var group = MyCubeGridGroups.Static.Logical.GetGroup(grid);
            if (group == null)
            {
                return;
            }

            ReachableCaches.BeginReading();
            var cache = ReachableCaches.GetValueOrDefault(group);
            ReachableCaches.FinishReading();

            cache?.Clear();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void DropCache(MyCubeGrid grid)
        {
            if (grid == null)
            {
                return;
            }

            Interlocked.Increment(ref generation);

            var group = MyCubeGridGroups.Static.Logical.GetGroup(grid);
            if (group == null)
            {
                return;
            }

            ReachableCaches.BeginWriting();
            ReachableCaches.Remove(group);
            ReachableCaches.FinishWriting();
        }

        // Returns null if there is no cache for the pair. The game has to search then if
        // mayConnect is true, otherwise the blocks are not connected
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static TReachableCache GetCache(
            IMyConveyorEndpoint from,
            IMyConveyorEndpoint to,
            out bool mayConnect
        )
        {
            mayConnect = false;

            var fromGrid = from?.CubeBlock?.CubeGrid;
            var toGrid = to?.CubeBlock?.CubeGrid;

            if (fromGrid == null || toGrid == null)
            {
                return null;
            }

            var group = MyCubeGridGroups.Static.Logical.GetGroup(fromGrid);
            var toGroup = MyCubeGridGroups.Static.Logical.GetGroup(toGrid);
            if (group != toGroup)
            {
                // Connectors in trading mode join the conveyors, but not the logical groups.
                // Changes on one side clear only that side's cache, so these are not cached.
                var physical = MyCubeGridGroups.Static.Physical;
                mayConnect = physical.GetGroup(fromGrid) == physical.GetGroup(toGrid);
                return null;
            }

            ReachableCaches.BeginReading();
            var cache = ReachableCaches.GetValueOrDefault(group);
            ReachableCaches.FinishReading();

            if (cache == null)
            {
                ReachableCaches.BeginWriting();
                cache = ReachableCaches.GetValueOrDefault(group);
                if (cache == null)
                {
                    cache = CreateCache();
                    ReachableCaches[group] = cache;
                }
                ReachableCaches.FinishWriting();
            }

            return cache;
        }

        // Conveyor lines flag the network for recomputation when their working state changes
        // (power, sorters, connectors, advanced rotors). A line that doesn't work connects nothing,
        // so answers cached while a grid had no power are wrong once it has (SE-3378).
        [HarmonyPostfix]
        [HarmonyPatch("FlagForRecomputation")]
        [EnsureCode("ce91ca1e")]
        private static void FlagForRecomputationPostfix(MyGridConveyorSystem __instance)
        {
            InvalidateCache(__instance.Grid);
        }

        [HarmonyPrefix]
        [HarmonyPatch("Reachable", typeof(IMyConveyorEndpoint), typeof(IMyConveyorEndpoint))]
        [EnsureCode("73bf029a")]
        private static bool ReachablePrefix(
            IMyConveyorEndpoint from,
            IMyConveyorEndpoint to,
            ref bool __result,
            ref (TReachableCache, (long, long)) __state
        )
        {
            if (!Config.FixConveyor)
            {
                __state = (null, default);
                return true;
            }

            try
            {
                var cache = GetCache(from, to, out var mayConnect);
                if (cache == null)
                {
                    __result = false;
                    return mayConnect;
                }

                var key = (from.CubeBlock.EntityId, to.CubeBlock.EntityId);

                if (cache.TryGetValue(key, out var value))
                {
                    __result = value != 0;
                    return false;
                }

                __state = (cache, key);
            }
            catch (ArgumentNullException)
            {
                Log.Warning(
                    "Safely suppressed a crash in MyGridConveyorSystemPatch.ReachablePrefix (from={0}, to={1})",
                    from?.CubeBlock.EntityId ?? 0,
                    to?.CubeBlock.EntityId ?? 0
                );
                __state = (null, default);
            }

            return true;
        }

        [HarmonyPostfix]
        [HarmonyPatch("Reachable", typeof(IMyConveyorEndpoint), typeof(IMyConveyorEndpoint))]
        [EnsureCode("73bf029a")]
        private static void ReachablePostfix(
            bool __result,
            ref (TReachableCache, (long, long)) __state
        )
        {
            __state.Item1?.Store(__state.Item2, __result ? 1u : 0u, 999999999);
        }

        [HarmonyPrefix]
        [HarmonyPatch(
            "Reachable",
            typeof(IMyConveyorEndpointBlock),
            typeof(IMyConveyorEndpointBlock),
            typeof(long),
            typeof(MyDefinitionId),
            typeof(Predicate<IMyConveyorEndpoint>)
        )]
        [EnsureCode("6b927222")]
        private static bool ReachableByPlayerPrefix(
            IMyConveyorEndpointBlock source,
            IMyConveyorEndpointBlock endPoint,
            ref bool __result
        )
        {
            var sourceEndpoint = source.ConveyorEndpoint;
            var endPointEndpoint = endPoint.ConveyorEndpoint;

            if (!Config.FixConveyor)
                return true;

            try
            {
                var cache = GetCache(sourceEndpoint, endPointEndpoint, out var mayConnect);
                if (cache == null)
                {
                    __result = false;
                    return mayConnect;
                }

                var key = (sourceEndpoint.CubeBlock.EntityId, endPointEndpoint.CubeBlock.EntityId);

                if (cache.TryGetValue(key, out var value) && value == 0)
                {
                    // We already know that this pair of endpoints are not reachable,
                    // therefore we can skip the rest of the check regardless
                    // of the value of the rest of the parameters
                    __result = false;
                    return false;
                }
            }
            catch (ArgumentNullException)
            {
                Log.Warning(
                    "Safely suppressed a crash in MyGridConveyorSystemPatch.ReachableByPlayerPrefix (source={0}, endPoint={1})",
                    sourceEndpoint?.CubeBlock.EntityId ?? 0,
                    endPointEndpoint?.CubeBlock.EntityId ?? 0
                );
            }

            return true;
        }

        // PullItem and PullItems have been optimized very well by the calcImmediately flag,
        // therefore they don't need to be optimized further for regular cases. These prefixes
        // only count how often the two methods are called (when statistics collection is
        // enabled); the counts are published so an unusual call frequency is visible remotely.

        private static readonly PullItemStats Stats = new PullItemStats();

        // Only while statistics are collected, which a release client never does
        private static readonly OptionalPatch PullStats = new OptionalPatch(
            typeof(PullStatsPatch),
            () => Statistics.Enabled
        );

        [HarmonyPatch(typeof(MyGridConveyorSystem))]
        private static class PullStatsPatch
        {
            private static bool Prepare() => PullStats.Prepare();

            [HarmonyPatch(
                "PullItem",
                typeof(MyDefinitionId),
                typeof(MyFixedPoint?),
                typeof(IMyConveyorEndpointBlock),
                typeof(MyInventory),
                typeof(bool),
                typeof(bool)
            )]
            [HarmonyPrefix]
            [EnsureCode("178d38e5")]
            private static bool PullItemPrefix()
            {
                if (Statistics.Enabled)
                    Stats.PullItemCount++;

                return true;
            }

            [HarmonyPatch("PullItems")]
            [HarmonyPrefix]
            [EnsureCode("a6bc0cf4")]
            private static bool PullItemsPrefix()
            {
                if (Statistics.Enabled)
                    Stats.PullItemsCount++;

                return true;
            }
        }
    }
}

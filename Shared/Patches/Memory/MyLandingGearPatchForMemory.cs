using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using HarmonyLib;
using Havok;
using Sandbox;
using Sandbox.Engine.Physics;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using SpaceEngineers.Game.Entities.Blocks;
using VRageMath;

namespace Shared.Patches
{
    // Every landing gear looks for something to lock onto every 10th tick
    // (MyLandingGear.FindBodyParallel): one parallel box query per lock position. The game
    // passes each query a new callback with a closure, and the callback makes another
    // delegate and closure to get back to the main thread. That is four allocations per lock
    // position per search, the largest garbage source in worlds with many parked ships.
    //
    // This runs the same queries and hands the results to the game's own FindBodyResult on
    // the main thread the same way, through pooled query objects whose callbacks are made
    // once.
    [HarmonyPatch(typeof(MyLandingGear))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class MyLandingGearPatchForMemory
    {
        private static IPluginConfig Config => Common.Config;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MyLandingGearPatchForMemory),
            () => Config.Enabled && Config.FixMemory
        );

        private static bool Prepare() => Optional.Prepare();

        public static void Update() => Optional.Update();

        private sealed class Query
        {
            public MyLandingGear Gear;
            public Vector3D Pivot;
            public List<HkBodyCollision> Results;
            public readonly Action<List<HkBodyCollision>> Delivered;

            public Query() => Delivered = OnDelivered;

            // On a worker thread, like the game's callback
            private void OnDelivered(List<HkBodyCollision> results)
            {
                Results = results;
                MySandboxGame.Static.Invoke("Landing Gear - FindBodyResult", this, OnMainThread);
            }
        }

        private static readonly Stack<Query> Pool = new Stack<Query>();

        private static readonly Action<object> OnMainThread = context =>
        {
            var query = (Query)context;
            var gear = query.Gear;
            var results = query.Results;
            var pivot = query.Pivot;
            query.Gear = null;
            query.Results = null;
            lock (Pool)
            {
                Pool.Push(query);
            }

            gear.FindBodyResult(results, pivot);
        };

        [HarmonyPrefix]
        [HarmonyPatch("FindBodyParallel")]
        [EnsureCode("6be58891")]
        private static bool FindBodyParallelPrefix(MyLandingGear __instance, bool __runOriginal)
        {
            // FixLandingGear's prefix runs first and may have skipped this search already
            if (!__runOriginal)
            {
                return false;
            }

            if (!Config.Enabled || !Config.FixMemory)
            {
                return true;
            }

            if (__instance.CubeGrid.IsPreview || __instance.m_parallelQueriesCount != 0)
            {
                return false;
            }

            foreach (var m in __instance.LockPositions)
            {
                __instance.GetBoxFromMatrix(
                    m,
                    out var halfExtents,
                    out var position,
                    out var orientation
                );
                halfExtents *= new Vector3(2f, 1f, 2f);
                orientation.Normalize();
                __instance.m_parallelQueriesCount++;

                Query query;
                lock (Pool)
                {
                    query = Pool.Count != 0 ? Pool.Pop() : new Query();
                }

                query.Gear = __instance;
                query.Pivot = position;
                MyPhysics.GetPenetrationsBoxParallel(
                    ref halfExtents,
                    ref position,
                    ref orientation,
                    __instance.m_penetrationsPool.Get(),
                    15,
                    query.Delivered
                );
            }

            return false;
        }
    }
}

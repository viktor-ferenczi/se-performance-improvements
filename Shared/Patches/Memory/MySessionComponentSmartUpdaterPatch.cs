using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.SessionComponents;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage.Game.Entity;
using VRageMath;

namespace Shared.Patches
{
    // The smart updater (server side) tells every grid whether another grid is within 3 km of
    // it, on every tick, with a query into its own tree. The game makes a new list for each
    // grid's query, which grows to the number of grids around: with hundreds of ships close
    // together that is a large array per grid per tick.
    //
    // This runs the same query into one reused list. The lambda patched is the body of the
    // per-grid loop in MySessionComponentSmartUpdater.UpdateBeforeSimulation.
    [HarmonyPatch(typeof(MySessionComponentSmartUpdater))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class MySessionComponentSmartUpdaterPatch
    {
        private static IPluginConfig Config => Common.Config;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MySessionComponentSmartUpdaterPatch),
            () => Config.Enabled && Config.FixMemory
        );

        private static bool Prepare() => Optional.Prepare();

        public static void Update() => Optional.Update();

        [ThreadStatic]
        private static List<MyEntity> nearby;

        [HarmonyPrefix]
        [HarmonyPatch("<UpdateBeforeSimulation>b__22_1")]
        [EnsureCode("16514f07")]
        private static bool GridPresencePrefix(
            MySessionComponentSmartUpdater __instance,
            MyCubeGrid x
        )
        {
            // A null grid goes to the game's own error handling
            if (!Config.Enabled || !Config.FixMemory || x == null)
            {
                return true;
            }

            var sphere = new BoundingSphereD(x.PositionComp.GetPosition(), 3000.0);
            var list = nearby ??= new List<MyEntity>();
            __instance.m_tree.OverlapAllBoundingSphere(ref sphere, list);
            var alone = list.Count == 0 || (list.Count == 1 && list[0] == x);
            list.Clear();
            x.OnGridPresenceUpdate(isAnyGridPresent: !alone);
            return false;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using HarmonyLib;
using Sandbox.Game.Entities;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using SpaceEngineers.Game.EntityComponents.Blocks;
using VRage.Game.Entity;

namespace Shared.Patches
{
    // Broadcast controllers gather the antennas of their grid only when they show them (SE-3389)
    //
    // A broadcast controller keeps a set of the antennas in its grid group, with three event
    // handlers on each. For every block added to its grid or removed from it, it drops the set
    // and its handlers and gathers all of it again. Loading a grid costs blocks * controllers *
    // antennas that way, and each handler comes out of a list with an entry per controller.
    //
    // The set has one use: the line of the block's detailed info that says whether the grid has a
    // working antenna. So a change only empties the set here, and it is gathered when that line is
    // made. An empty set means "not gathered": on a grid without an antenna gathering again finds
    // nothing at little cost.
    [HarmonyPatch(typeof(MyChatBroadcastEntityComponent))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class BroadcastControllerPatch
    {
        private static IPluginConfig Config => Common.Config;

        private static readonly Action<MyChatBroadcastEntityComponent> GetCubeGridAntennas =
            AccessTools.MethodDelegate<Action<MyChatBroadcastEntityComponent>>(
                AccessTools.Method(typeof(MyChatBroadcastEntityComponent), "GetCubeGridAntennas")
            );

        private static readonly Action<MyChatBroadcastEntityComponent> UnsubscribeAntennas =
            AccessTools.MethodDelegate<Action<MyChatBroadcastEntityComponent>>(
                AccessTools.Method(typeof(MyChatBroadcastEntityComponent), "UnsubscribeAntennas")
            );

        // Grids are also built on other threads
        [ThreadStatic]
        private static bool gathering;

        [HarmonyPatch("GetCubeGridAntennas")]
        [HarmonyPrefix]
        [EnsureCode("a4870857")]
        private static bool GetCubeGridAntennasPrefix(
            MyChatBroadcastEntityComponent __instance,
            HashSet<MyDataBroadcaster> ___m_antennas
        )
        {
            if (gathering || !Config.FixBroadcastController)
                return true;

            // Also lets go of an antenna that was removed
            if (___m_antennas.Count != 0)
                UnsubscribeAntennas(__instance);
            return false;
        }

        // Works with the option off, too, for the sets emptied while it was on
        [HarmonyPatch("CheckCubeGridAntennas")]
        [HarmonyPrefix]
        [EnsureCode("cf2fefdf")]
        private static void CheckCubeGridAntennasPrefix(
            MyChatBroadcastEntityComponent __instance,
            HashSet<MyDataBroadcaster> ___m_antennas
        )
        {
            if (___m_antennas.Count != 0 || (__instance.Entity as MyEntity)?.Closed != false)
                return;

            gathering = true;
            try
            {
                GetCubeGridAntennas(__instance);
            }
            finally
            {
                gathering = false;
            }
        }
    }
}

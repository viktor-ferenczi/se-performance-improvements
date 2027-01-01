using System.Diagnostics.CodeAnalysis;
using HarmonyLib;
using Sandbox.Game.GameSystems.Conveyors;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;

namespace Shared.Patches
{
    // Clears the reachability cache when a conveyor line stops working because a tube or an endpoint
    // of it was damaged, ground down or removed. The game doesn't flag the network for recomputation
    // then, only when a line loses or gets power (SE-3430).
    [HarmonyPatch(typeof(MyConveyorLine))]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class MyConveyorLinePatchForConveyor
    {
        private static IPluginConfig Config => Common.Config;

        [HarmonyPatch(nameof(MyConveyorLine.UpdateIsWorking))]
        [HarmonyPrefix]
        [EnsureCode("6a58a31c")]
        private static void UpdateIsWorkingPrefix(MyConveyorLine __instance, out bool __state)
        {
            __state = __instance.IsWorking;
        }

        [HarmonyPatch(nameof(MyConveyorLine.UpdateIsWorking))]
        [HarmonyPostfix]
        [EnsureCode("6a58a31c")]
        private static void UpdateIsWorkingPostfix(MyConveyorLine __instance, bool __state)
        {
            // Still functional: it lost power, and the network has been flagged
            if (!__state || __instance.IsWorking || __instance.IsFunctional || !Config.FixConveyor)
                return;

            // A removed endpoint is already disconnected, the other one is still there
            var endpoint = __instance.GetEndpoint(0) ?? __instance.GetEndpoint(1);
            MyGridConveyorSystemPatch.InvalidateCache(endpoint?.CubeBlock?.CubeGrid);
        }
    }
}

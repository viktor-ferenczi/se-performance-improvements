using System;
using System.Diagnostics.CodeAnalysis;
using HarmonyLib;
using Sandbox.Game.GUI.HudViewers;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage.Game.Entity;

namespace Shared.Patches
{
    // For every marker it draws, the HUD checks whether the marked entity is a scenario
    // objective by cutting the first 13 characters of its name into a new string and comparing
    // that with "MissionStart_". Grids and blocks are usually named after their entity id,
    // which is long enough, so the HUD made a string per marker per frame.
    //
    // This compares the start of the name in place, with the same ordinal comparison.
    [HarmonyPatch(typeof(MyHudMarkerRender))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class MyHudMarkerRenderScenarioPatch
    {
        private static IPluginConfig Config => Common.Config;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MyHudMarkerRenderScenarioPatch),
            () => Config.Enabled && Config.FixMemory
        );

        private static bool Prepare() => Optional.Prepare();

        public static void Update() => Optional.Update();

        [HarmonyPrefix]
        [HarmonyPatch("IsScenarioObjective")]
        [EnsureCode("60700305")]
        private static bool IsScenarioObjectivePrefix(MyEntity entity, ref bool __result)
        {
            __result =
                entity?.Name != null
                && entity.Name.StartsWith("MissionStart_", StringComparison.Ordinal);
            return false;
        }
    }
}

using System;
using System.Diagnostics.CodeAnalysis;
using HarmonyLib;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Multiplayer;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage.Game;
using VRage.ModAPI;

namespace Shared.Patches
{
    // A higher run limit for the first runs of a script instance the server made on its own
    // (ScriptWakeRunLimitMs, SE-2665).
    //
    // A PB loaded with a program, at world load, a cluster handover or wake, or a paste, makes a
    // new script instance, and many scripts set themselves up again over their first runs. The
    // first RunGrace.GraceRuns runs of that instance, the constructor and Save included, may run up to
    // ScriptWakeRunLimitMs instead of ScriptRunLimitMs. The soft limit and the per-player quota do
    // not count them. An instance made by a recompile (the player's Recompile button or edited
    // program, a mod's Recompile) gets no grace, so a script that is too slow cannot get more time
    // by recompiling.
    //
    // Grace runs do not stack up in a frame: once one ran longer than ScriptRunLimitMs, the other
    // grace runs of that frame that can wait are held to a later frame. Those are the creation of
    // a loaded PB's instance and, with FixScriptScheduler, the runs from the update frequency.
    // Runs from timers, buttons, other scripts and mods cannot wait, and keep their grace.
    //
    // Needs the per-thread counter (FixScriptCounter), like the other PB limits; ScriptRunner sets
    // the limit of each run.
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    public static class ScriptGrace
    {
        private static IPluginConfig Config => Common.Config;

        private static readonly RunGrace<MyProgrammableBlock> Grace =
            new RunGrace<MyProgrammableBlock>();

        private static readonly OptionalPatch Patch = new OptionalPatch(
            typeof(GracePatch),
            () => Enabled
        );

        public static bool Enabled =>
            ScriptRunner.Enabled && Config.ScriptWakeRunLimitMs > Config.ScriptRunLimitMs;

        // The run limit of a grace run, in milliseconds
        public static float LimitMs =>
            Math.Min(ScriptRunner.VanillaRunLimitMs, Config.ScriptWakeRunLimitMs);

        // Called on every update
        public static void Update() => Patch.Update();

        // Whether the PB's next run gets grace
        public static bool InGrace(MyProgrammableBlock pb) =>
            Enabled && Grace.InGrace(pb, pb.m_instance);

        // After a grace run that started with this instance; over: it ran longer than
        // ScriptRunLimitMs
        public static void Ran(MyProgrammableBlock pb, object instance, bool over) =>
            Grace.Ran(pb, instance, over, Common.Plugin.Tick);

        // Whether the PB's next run, a grace run that can wait, should wait for a later frame
        public static bool Hold(MyProgrammableBlock pb) =>
            Enabled && Grace.Hold(pb, pb.m_instance, Common.Plugin.Tick);

        // Applied only while the grace is on, see OptionalPatch
        [HarmonyPatch]
        private static class GracePatch
        {
            private static bool Prepare() => Patch.Prepare();

            // The server instantiates a PB loaded with a program once it is compiled. The game's
            // condition, as the plugin's background compilation clears m_needsInstantiation here.
            [HarmonyPostfix]
            [HarmonyPatch(typeof(MyProgrammableBlock), nameof(MyProgrammableBlock.Init))]
            private static void InitPostfix(MyProgrammableBlock __instance)
            {
                if (Sync.IsServer && !string.IsNullOrEmpty(__instance.m_programData))
                    Grace.Loaded(__instance);
            }

            // Only a player or a mod recompiles with a new instance; loading compiles without one
            [HarmonyPrefix]
            [HarmonyPatch(typeof(MyProgrammableBlock), "Recompile")]
            private static void RecompilePrefix(MyProgrammableBlock __instance, bool instantiate)
            {
                if (instantiate)
                    Grace.Recompiled(__instance);
            }

            // Holds the creation of a loaded PB's instance, which runs its constructor
            [HarmonyPrefix]
            [HarmonyPatch(
                typeof(MyProgrammableBlock),
                nameof(MyProgrammableBlock.UpdateBeforeSimulation)
            )]
            private static void UpdateBeforeSimulationPrefix(
                MyProgrammableBlock __instance,
                out bool __state
            )
            {
                __state = __instance.m_needsInstantiation && Hold(__instance);
                if (__state)
                    __instance.m_needsInstantiation = false;
            }

            [HarmonyPostfix]
            [HarmonyPatch(
                typeof(MyProgrammableBlock),
                nameof(MyProgrammableBlock.UpdateBeforeSimulation)
            )]
            private static void UpdateBeforeSimulationPostfix(
                MyProgrammableBlock __instance,
                bool __state
            )
            {
                if (!__state)
                    return;
                __instance.m_needsInstantiation = true;
                __instance.NeedsUpdate |= MyEntityUpdateEnum.EACH_FRAME;
            }
        }
    }
}

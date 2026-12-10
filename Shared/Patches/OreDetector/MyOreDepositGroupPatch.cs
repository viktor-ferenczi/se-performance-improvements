using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using HarmonyLib;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRageMath;

namespace Shared.Patches
{
    // The ore detector reads only the voxel cells within its range (SE-1607)
    //
    // MyOreDepositGroup.UpdateDeposits queries the bounding box of the detection sphere in four
    // overlapping quarters, and MyDepositQuery reads every cell of them, corners included: about
    // twice the voxel storage reads of the sphere. The corners also put ore markers on the HUD up
    // to 1.7 times the range away. This queries the box in quarters without overlap and skips
    // the cells with no voxel within the range (OreQuery).
    //
    // Only a game with a local player runs these queries, for the ore detectors of the grid the
    // player controls, so in practice this is client side. The query runs on worker threads, so
    // it saves background CPU, not frame time: 163 ms to 84 ms per query at 250 m on Earth.
    [HarmonyPatch]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class MyOreDepositGroupPatch
    {
        private static IPluginConfig Config => Common.Config;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MyOreDepositGroupPatch),
            () => Config.Enabled && Config.FixOreDetector
        );

        private static bool Prepare() => Optional.Prepare();

        public static void Update() => Optional.Update();

        // Vanilla UpdateDeposits with the query box split without overlap and the sphere passed
        // to the queries
        [HarmonyPrefix]
        [HarmonyPatch(typeof(MyOreDepositGroup), nameof(MyOreDepositGroup.UpdateDeposits))]
        [EnsureCode("45119250")]
        private static bool UpdateDepositsPrefix(
            MyOreDepositGroup __instance,
            ref BoundingSphereD worldDetectionSphere,
            long detectorId
        )
        {
            if (__instance.m_tasksRunning != 0)
                return false;

            var session = MySession.Static;
            if (session == null || !session.Ready)
                return false;

            var voxelMap = __instance.m_voxelMap;
            OreQuery.Cells(
                voxelMap,
                ref worldDetectionSphere,
                out var sphere,
                out var minCell,
                out var maxCell
            );

            // An unchanged box is queried again only after MAX_SKIPPED_QUERIES updates
            if (
                minCell == __instance.m_lastDetectionMin
                && maxCell == __instance.m_lastDetectionMax
                && __instance.m_skippedQueries < MyOreDepositGroup.MAX_SKIPPED_QUERIES
            )
            {
                __instance.m_skippedQueries++;
                return false;
            }

            __instance.m_lastDetectionMin = minCell;
            __instance.m_lastDetectionMax = maxCell;
            __instance.m_skippedQueries = 0;
            __instance.m_tasksRunning += OreQuery.StartQuarters(
                voxelMap,
                sphere,
                minCell,
                maxCell,
                detectorId,
                __instance.m_onDepositQueryComplete
            );
            return false;
        }

        // DoWork calls OreQuery.ProcessCellInSphere instead of ProcessCell, which skips the cells
        // outside the query's sphere
        [HarmonyTranspiler]
        [HarmonyPatch(typeof(MyDepositQuery), "ParallelTasks.IWork.DoWork")]
        [EnsureCode("096ff731")]
        private static IEnumerable<CodeInstruction> DoWorkTranspiler(
            IEnumerable<CodeInstruction> instructions
        )
        {
            var processCell = AccessTools.Method(
                typeof(MyDepositQuery),
                nameof(MyDepositQuery.ProcessCell)
            );
            var processCellInSphere = AccessTools.Method(
                typeof(OreQuery),
                nameof(OreQuery.ProcessCellInSphere)
            );

            var replaced = 0;
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(processCell))
                {
                    instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                    instruction.operand = processCellInSphere;
                    replaced++;
                }

                yield return instruction;
            }

            if (replaced != 1)
                throw new System.Exception(
                    $"MyDepositQuery.DoWork: expected 1 call of ProcessCell, found {replaced}"
                );
        }
    }
}

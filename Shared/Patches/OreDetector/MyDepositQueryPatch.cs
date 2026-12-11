using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using HarmonyLib;
using Sandbox.Game.Entities.Cube;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;

namespace Shared.Patches
{
    // Ore deposit queries skip the cells outside their detection sphere (SE-1607)
    //
    // MyDepositQuery.DoWork calls OreQuery.ProcessCellInSphere instead of ProcessCell. A query
    // started by OreQuery has a sphere and reads only the cells within it, any other query reads
    // its whole box as before. Needed by FixOreDetector, and by OreDetectorModData once a mod has
    // asked for ore deposits (OreModData).
    [HarmonyPatch]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class MyDepositQueryPatch
    {
        private static IPluginConfig Config => Common.Config;

        // Applied only while wanted, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MyDepositQueryPatch),
            () =>
                Config.Enabled
                && (Config.FixOreDetector || (Config.OreDetectorModData && OreModData.Asked))
        );

        public static bool Active { get; private set; }

        private static bool Prepare() => Active = Optional.Prepare();

        public static void Update()
        {
            Optional.Update();
            Active = Optional.IsActive;
        }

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

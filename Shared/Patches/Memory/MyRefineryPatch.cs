using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Sandbox.Game.Entities.Cube;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage.Game;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;

namespace Shared.Patches
{
    // Each time a refinery finishes a batch, MyRefinery.ChangeRequirementsToResults makes a
    // new object builder for every input ore only to tell the input inventory which item type
    // to remove: the inventory reads its id and flags and nothing else. On a base with many
    // refineries these were most of the server's garbage.
    //
    // This hands out one builder per item type for that, made the same way. The builders of
    // the results stay new each time, because the output inventory may keep them.
    [HarmonyPatch(typeof(MyRefinery))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class MyRefineryPatch
    {
        private static IPluginConfig Config => Common.Config;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MyRefineryPatch),
            () => Config.Enabled && Config.FixMemory
        );

        private static bool Prepare() => Optional.Prepare();

        public static void Update() => Optional.Update();

        // Refineries may update in parallel
        private static readonly ConcurrentDictionary<
            MyDefinitionId,
            MyObjectBuilder_Base
        > Prerequisites = new ConcurrentDictionary<MyDefinitionId, MyObjectBuilder_Base>(
            MyDefinitionId.Comparer
        );

        public static MyObjectBuilder_Base Prerequisite(SerializableDefinitionId id)
        {
            MyDefinitionId key = id;
            if (Prerequisites.TryGetValue(key, out var builder))
                return builder;

            builder = MyObjectBuilderSerializerKeen.CreateNewObject(id);
            Prerequisites[key] = builder;
            return builder;
        }

        [HarmonyTranspiler]
        [HarmonyPatch("ChangeRequirementsToResults")]
        [EnsureCode("e325f73f")]
        private static IEnumerable<CodeInstruction> ChangeRequirementsToResultsTranspiler(
            IEnumerable<CodeInstruction> instructions,
            MethodBase patchedMethod
        )
        {
            var il = instructions.ToList();
            il.RecordOriginalCode(patchedMethod);

            // The first CreateNewObject is the prerequisite loop's, the second the results'
            var createNewObject = AccessTools.Method(
                typeof(MyObjectBuilderSerializerKeen),
                nameof(MyObjectBuilderSerializerKeen.CreateNewObject),
                new[] { typeof(SerializableDefinitionId) }
            );
            var calls = il.FindAllIndex(ci => ci.Calls(createNewObject));
            if (calls.Count != 2)
                throw new CodeInstructionNotFound("the two CreateNewObject calls");

            il[calls[0]].opcode = OpCodes.Call;
            il[calls[0]].operand = AccessTools.Method(
                typeof(MyRefineryPatch),
                nameof(Prerequisite)
            );

            il.RecordPatchedCode(patchedMethod);
            return il;
        }
    }
}

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Sandbox.Game;
using Sandbox.Game.Entities.Inventory;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage.Game.Entity;
using VRage.Game.ModAPI.Ingame;

namespace Shared.Patches
{
    // MyInventory.RefreshVolumeAndMass runs after every change to an inventory and looks up
    // the mass and volume of each item through MyInventoryItemAdapter.Adapt, which takes the
    // item as an interface, so the item struct is boxed once per item per refresh. Conveyors
    // and production change inventories all the time.
    //
    // The transpiler calls a copy of Adapt that takes the item struct as it is. It reads the
    // same item id from the item's content as Adapt does.
    [HarmonyPatch(typeof(MyInventory))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class MyInventoryVolumePatch
    {
        private static IPluginConfig Config => Common.Config;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MyInventoryVolumePatch),
            () => Config.Enabled && Config.FixMemory
        );

        private static bool Prepare() => Optional.Prepare();

        public static void Update() => Optional.Update();

        // MyInventoryItemAdapter.Adapt(IMyInventoryItem) without the boxing
        public static void Adapt(MyInventoryItemAdapter adapter, MyPhysicalInventoryItem item)
        {
            var content = item.Content;
            if (content == null)
            {
                // The game's code fails here, keep its failure
                adapter.Adapt((IMyInventoryItem)item);
                return;
            }

            adapter.m_physItem = null;
            adapter.m_blockDef = null;
            adapter.Adapt(content.GetObjectId());
        }

        [HarmonyTranspiler]
        [HarmonyPatch("RefreshVolumeAndMass")]
        [EnsureCode("c4f86790")]
        private static IEnumerable<CodeInstruction> RefreshVolumeAndMassTranspiler(
            IEnumerable<CodeInstruction> instructions,
            MethodBase patchedMethod
        )
        {
            var il = instructions.ToList();
            il.RecordOriginalCode(patchedMethod);

            // box MyPhysicalInventoryItem; callvirt Adapt(IMyInventoryItem)
            var adapt = AccessTools.Method(
                typeof(MyInventoryItemAdapter),
                nameof(MyInventoryItemAdapter.Adapt),
                new[] { typeof(IMyInventoryItem) }
            );
            var i = il.FindIndex(ci => ci.Calls(adapt));
            if (
                i < 1
                || il[i - 1].opcode != OpCodes.Box
                || (System.Type)il[i - 1].operand != typeof(MyPhysicalInventoryItem)
            )
                throw new CodeInstructionNotFound("boxed MyInventoryItemAdapter.Adapt call");

            il[i - 1].opcode = OpCodes.Nop;
            il[i - 1].operand = null;
            il[i].opcode = OpCodes.Call;
            il[i].operand = AccessTools.Method(typeof(MyInventoryVolumePatch), nameof(Adapt));

            il.RecordPatchedCode(patchedMethod);
            return il;
        }
    }
}

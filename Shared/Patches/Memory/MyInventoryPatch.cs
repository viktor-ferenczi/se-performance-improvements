using System;
using System.Diagnostics.CodeAnalysis;
using HarmonyLib;
using Sandbox.Game;
using Sandbox.Game.Multiplayer;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRageMath;

namespace Shared.Patches
{
    // MyInventory.RemoveItems makes the closure of its "spawn the removed items" callback on
    // every call, before it knows whether anything is spawned. Every item a conveyor, a
    // refinery or an assembler moves goes through it, so production grids allocate one per
    // item move.
    //
    // This does the removal without spawning the same way, without the closure, and leaves
    // the calls that spawn the items to the game.
    [HarmonyPatch(typeof(MyInventory))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class MyInventoryPatch
    {
        private static IPluginConfig Config => Common.Config;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MyInventoryPatch),
            () => Config.Enabled && Config.FixMemory
        );

        private static bool Prepare() => Optional.Prepare();

        public static void Update() => Optional.Update();

        [HarmonyPrefix]
        [HarmonyPatch(
            nameof(MyInventory.RemoveItems),
            typeof(uint),
            typeof(MyFixedPoint?),
            typeof(bool),
            typeof(bool),
            typeof(MatrixD?),
            typeof(Action<MyDefinitionId, MyEntity>),
            typeof(bool)
        )]
        [EnsureCode("21baa675")]
        private static bool RemoveItemsPrefix(
            MyInventory __instance,
            uint itemId,
            MyFixedPoint? amount,
            bool sendEvent,
            bool spawn,
            bool refreshVolumeAndMass
        )
        {
            if (spawn || !Config.Enabled || !Config.FixMemory)
            {
                return true;
            }

            var item = __instance.GetItemByID(itemId);
            if (!Sync.IsServer || !item.HasValue)
            {
                return false;
            }

            __instance.RemoveItemsInternal(
                itemId,
                amount ?? item.Value.Amount,
                sendEvent,
                refreshVolumeAndMass
            );
            return false;
        }
    }
}

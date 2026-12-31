using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.GameSystems.Conveyors;
using Sandbox.Game.Multiplayer;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage.Game.Components;
using ComponentHandler = System.Action<
    System.Type,
    VRage.Game.Components.Interfaces.IMyEntityComponentBase
>;

namespace Shared.Patches
{
    // Deletion of large grids in linear time (SE-3385)
    //
    // Every block of a grid has a handler in events that are shared by many blocks. Deleting a
    // grid removes them one by one, and each removal searches the event's list and makes a new
    // copy of it, so the time and the garbage grow with the square of the block count:
    //
    // - the component events of the grid's container, two entries for each block with an entity
    // - the power event of the grid's conveyor system, one entry for each conveyor endpoint
    // - MyClientCollection.ClientRemoved, on a server only, one entry for each terminal block and
    //   text panel of the WORLD: there each deleted block costs a copy of a list that long
    //
    // The blocks of a grid that goes away leave the first two together, before the game removes
    // them one by one, which then finds a short list. The third event keeps its block handlers in
    // a dictionary behind a single entry.
    [HarmonyPatch]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class GridDeletePatch
    {
        private static IPluginConfig Config => Common.Config;

        private static readonly AccessTools.FieldRef<
            MyEntityComponentContainer,
            ComponentHandler
        > ComponentAdded = AccessTools.FieldRefAccess<MyEntityComponentContainer, ComponentHandler>(
            "ComponentAdded"
        );

        private static readonly AccessTools.FieldRef<
            MyEntityComponentContainer,
            ComponentHandler
        > ComponentRemoved = AccessTools.FieldRefAccess<
            MyEntityComponentContainer,
            ComponentHandler
        >("ComponentRemoved");

        private static readonly AccessTools.FieldRef<
            MyResourceSinkComponent,
            Action
        > IsPoweredChanged = AccessTools.FieldRefAccess<MyResourceSinkComponent, Action>(
            "IsPoweredChanged"
        );

        // Also runs for a grid merged into another one, whose blocks leave it the same way
        [HarmonyPatch(typeof(MyCubeGrid), "UnregisterBlocksBeforeClose")]
        [HarmonyPrefix]
        [EnsureCode("74fc90db")]
        private static void UnregisterBlocksBeforeClosePrefix(MyCubeGrid __instance)
        {
            if (!Config.FixGridDelete)
                return;

            var container = (MyEntityComponentContainer)__instance.Components;
            if (container != null)
            {
                Trim<MyHierarchyComponentBase, ComponentHandler>(ref ComponentAdded(container));
                Trim<MyHierarchyComponentBase, ComponentHandler>(ref ComponentRemoved(container));
            }

            var sink = __instance.GridSystems?.ConveyorSystem?.ResourceSink;
            if (sink != null)
                Trim<MyMultilineConveyorEndpoint, Action>(ref IsPoweredChanged(sink));
        }

        private static void Trim<TTarget, TDelegate>(ref TDelegate handlers)
            where TDelegate : Delegate =>
            handlers = HandlersByTarget.Without<TTarget, TDelegate>(handlers);

        [HarmonyPatch(typeof(MyClientCollection), "add_ClientRemoved")]
        [HarmonyPrefix]
        [EnsureCode("e33c0e13")]
        private static bool AddClientRemovedPrefix(
            MyClientCollection __instance,
            Action<ulong> value
        )
        {
            if (!Config.FixGridDelete || !(value?.Target is MyTerminalBlock))
                return true;

            BlockHandlers.GetValue(__instance, Subscribe).Add(value);
            return false;
        }

        // Works with the option off, too, for the handlers added while it was on
        [HarmonyPatch(typeof(MyClientCollection), "remove_ClientRemoved")]
        [HarmonyPrefix]
        [EnsureCode("e33c0e13")]
        private static bool RemoveClientRemovedPrefix(
            MyClientCollection __instance,
            Action<ulong> value
        ) =>
            !(value?.Target is MyTerminalBlock)
            || !BlockHandlers.TryGetValue(__instance, out var handlers)
            || !handlers.Remove(value);

        // Goes with the session's client collection
        private static readonly ConditionalWeakTable<
            MyClientCollection,
            HandlersByTarget
        > BlockHandlers = new ConditionalWeakTable<MyClientCollection, HandlersByTarget>();

        private static HandlersByTarget Subscribe(MyClientCollection clients)
        {
            var handlers = new HandlersByTarget();
            clients.ClientRemoved += handlers.Raise;
            return handlers;
        }
    }
}

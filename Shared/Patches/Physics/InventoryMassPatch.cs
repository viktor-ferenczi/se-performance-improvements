using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Havok;
using Sandbox.Engine.Physics;
using Sandbox.Engine.Utils;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRageMath;

namespace Shared.Patches
{
    // Inventory mass of grids without the full recompute (SE-2598)
    //
    // Any inventory change on a grid makes the game recompute the mass properties of every
    // inventory block on it, at most once per tick (MyGridShape.UpdateMassFromInventories): for
    // each block it reads all its inventories and asks Havok for the mass properties of a box,
    // then combines all of them. A production station with a few thousand refineries and
    // assemblers spends most of that time on boxes that did not change.
    //
    // This keeps the box of each block and makes a new one only for the blocks whose inventory
    // changed (MyCubeBlock.Inventory_ContentsChanged, which also fires on multiplayer clients
    // when the server syncs a new inventory mass), whose inventory was added or removed, or that
    // moved. Cockpits are always redone for the pilot's mass. The boxes are combined in the same
    // order with the same Havok call, so the result is the game's, bit for bit. The rest (update
    // threshold, applying the mass) is the game's code.
    //
    // Static grids go the same way, although their mass hardly matters: the game still moves a
    // static grid's center of mass to its inventory's, and scripts (IMyShipController.CenterOfMass),
    // seeker missiles and grid gravity read it, as does a ship sharing an inertia tensor with it.
    [HarmonyPatch]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class InventoryMassPatch
    {
        private static IPluginConfig Config => Common.Config;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(InventoryMassPatch),
            () => Config.FixInventoryMass
        );

        private static bool Prepare() => Optional.Prepare();

        public static void Update() => Optional.Update();

        private static readonly AccessTools.FieldRef<MyGridShape, MyCubeGrid> GridRef =
            AccessTools.FieldRefAccess<MyGridShape, MyCubeGrid>("m_grid");

        private static readonly AccessTools.FieldRef<
            MyGridShape,
            HkMassProperties
        > OriginalMassPropertiesRef = AccessTools.FieldRefAccess<MyGridShape, HkMassProperties>(
            "m_originalMassProperties"
        );

        private static readonly AccessTools.FieldRef<
            MyGridShape,
            float
        > MassAdjustedForItemsAndPilotRef = AccessTools.FieldRefAccess<MyGridShape, float>(
            "m_massAdjustedForItemsAndPilot"
        );

        private static readonly AccessTools.FieldRef<
            MyGridShape,
            MyGridMassComputer
        > MassElementsRef = AccessTools.FieldRefAccess<MyGridShape, MyGridMassComputer>(
            "m_massElements"
        );

        private static readonly Action<
            MyGridShape,
            MyPhysicsBody,
            HkMassProperties
        > SetMassProperties = AccessTools.MethodDelegate<
            Action<MyGridShape, MyPhysicsBody, HkMassProperties>
        >(AccessTools.DeclaredMethod(typeof(MyGridShape), "SetMassProperties"));

        private struct Box
        {
            public Vector3I Min;
            public Vector3I Max;

            // False when the block's inventory mass is zero: no box then
            public bool HasMass;
            public HkMassElement Element;
        }

        // Per grid shape, so a rebuilt physics body starts from scratch. Locked while used.
        private sealed class State
        {
            // Blocks whose box is out of date, added from any thread
            public readonly HashSet<MyCubeBlock> Changed = new HashSet<MyCubeBlock>();

            public readonly Dictionary<MyCubeBlock, Box> Boxes = new Dictionary<MyCubeBlock, Box>();
            public float Multiplier = float.NaN;
            public HkMassElement[] Elements = new HkMassElement[16];
        }

        private static readonly ConditionalWeakTable<MyGridShape, State> States =
            new ConditionalWeakTable<MyGridShape, State>();

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MyGridShape), nameof(MyGridShape.UpdateMassFromInventories))]
        [EnsureCode("1167e5b3")]
        private static bool UpdateMassFromInventoriesPrefix(
            MyGridShape __instance,
            HashSet<MyCubeBlock> blocks,
            MyPhysicsBody rb
        )
        {
            // The game's guard: fixed bodies (static grids, and ships on multiplayer clients)
            // and dynamic ones, not keyframed ones
            var rigidBody = rb.RigidBody;
            if (rigidBody == null || !(rigidBody.IsFixed || !rigidBody.IsFixedOrKeyframed))
                return false;

            var state = States.GetValue(__instance, _ => new State());
            lock (state)
                Recompute(__instance, blocks, rb, state);
            return false;
        }

        // The game's UpdateMassFromInventories, with Combine in place of CollectBlockInventories
        // and CombineMassProperties
        private static void Recompute(
            MyGridShape shape,
            HashSet<MyCubeBlock> blocks,
            MyPhysicsBody rb,
            State state
        )
        {
            var massProperties = Combine(shape, blocks, state, out var mass, out var pilotMass);

            var itemMass = massProperties.Mass - mass - pilotMass;
            var adjusted =
                mass + pilotMass + itemMass * MySession.Static.BlocksInventorySizeMultiplier;
            var last = MassAdjustedForItemsAndPilotRef(shape);
            if (Math.Abs(adjusted - last) / last >= MassElementsRef(shape).UpdateThreshold)
            {
                SetMassProperties(shape, rb, massProperties);
                MassAdjustedForItemsAndPilotRef(shape) = adjusted;
            }
        }

        // The mass properties of the grid with its inventories and pilot, from the boxes of
        // unchanged blocks and new ones for the rest. Mass is the grid's without them.
        private static HkMassProperties Combine(
            MyGridShape shape,
            HashSet<MyCubeBlock> blocks,
            State state,
            out float mass,
            out float pilotMass
        )
        {
            var multiplier = 1f / MySession.Static.BlocksInventorySizeMultiplier;
            if (MyFakes.ENABLE_STATIC_INVENTORY_MASS)
                multiplier = 0f;

            if (!multiplier.Equals(state.Multiplier))
            {
                state.Boxes.Clear();
                state.Multiplier = multiplier;
            }

            foreach (var block in state.Changed)
                state.Boxes.Remove(block);
            state.Changed.Clear();

            if (state.Elements.Length < blocks.Count + 1)
                state.Elements = new HkMassElement[
                    Math.Max(blocks.Count + 1, state.Elements.Length * 2)
                ];
            var elements = state.Elements;

            var count = 0;
            pilotMass = 0f;
            foreach (var block in blocks)
            {
                Box box;
                if (block is MyCockpit cockpit)
                {
                    box = ComputeBox(block, multiplier);
                    if (cockpit.Pilot != null)
                        pilotMass = cockpit.Pilot.BaseMass;
                }
                else if (
                    !state.Boxes.TryGetValue(block, out box)
                    || box.Min != block.Min
                    || box.Max != block.Max
                )
                {
                    box = ComputeBox(block, multiplier);
                    state.Boxes[block] = box;
                }

                if (box.HasMass)
                    elements[count++] = box.Element;
            }

            var original = OriginalMassPropertiesRef(shape);
            mass = original.Mass;
            elements[count++] = new HkMassElement
            {
                Properties = original,
                Tranform = Matrix.Identity,
            };
            HkInertiaTensorComputer.CombineMassProperties(
                new Span<HkMassElement>(elements, 0, count),
                out var massProperties
            );
            return massProperties;
        }

        // For the probe of Tools/InventoryMass: what the patch computes for a grid right now,
        // without applying it. Main thread only, between updates.
        internal static HkMassProperties CombineForProbe(MyGridShape shape, out float pilotMass)
        {
            var state = States.GetValue(shape, _ => new State());
            lock (state)
                return Combine(shape, GridRef(shape).Inventories, state, out _, out pilotMass);
        }

        // For the probe: blocks whose kept box differs from a new one although no change of
        // theirs was heard. Main thread only, between updates.
        internal static List<string> StaleBlocksForProbe(MyGridShape shape)
        {
            var stale = new List<string>();
            if (!States.TryGetValue(shape, out var state))
                return stale;
            lock (state)
            {
                foreach (var pair in state.Boxes)
                {
                    if (state.Changed.Contains(pair.Key))
                        continue;
                    var kept = pair.Value;
                    var fresh = ComputeBox(pair.Key, state.Multiplier);
                    if (
                        fresh.HasMass != kept.HasMass
                        || !fresh.Element.Properties.Mass.Equals(kept.Element.Properties.Mass)
                    )
                        stale.Add(
                            $"{pair.Key.BlockDefinition.Id} {pair.Key.EntityId} kept={kept.Element.Properties.Mass} now={fresh.Element.Properties.Mass} grid={pair.Key.CubeGrid?.DisplayName}"
                        );
                }
            }
            return stale;
        }

        // One block of the game's CollectBlockInventories: the same arithmetic in the same order
        private static Box ComputeBox(MyCubeBlock block, float multiplier)
        {
            var box = new Box { Min = block.Min, Max = block.Max };

            var mass = 0f;
            if (block is MyCockpit cockpit && cockpit.Pilot != null)
                mass += cockpit.Pilot.BaseMass;

            if (block.HasInventory)
            {
                for (var i = 0; i < block.InventoryCount; i++)
                {
                    var inventory = block.GetInventory(i);
                    if (inventory != null)
                        mass += (float)inventory.CurrentMass * multiplier;
                }
            }

            if (mass > 0f)
            {
                var size = (block.Max - block.Min + Vector3I.One) * block.CubeGrid.GridSize;
                var position = (block.Min + block.Max) * 0.5f * block.CubeGrid.GridSize;
                box.HasMass = true;
                box.Element = new HkMassElement
                {
                    Properties = HkInertiaTensorComputer.ComputeBoxVolumeMassProperties(
                        size / 2f,
                        mass
                    ),
                    Tranform = Matrix.CreateTranslation(position),
                };
            }

            return box;
        }

        private static void MarkChanged(MyCubeBlock block)
        {
            var shape = block.CubeGrid?.Physics?.Shape;
            if (shape == null || !States.TryGetValue(shape, out var state))
                return;

            lock (state)
                state.Changed.Add(block);
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MyCubeBlock), "Inventory_ContentsChanged")]
        [EnsureCode("af1d6c87")]
        private static void InventoryContentsChangedPrefix(MyCubeBlock __instance) =>
            MarkChanged(__instance);

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MyCubeBlock), "OnInventoryComponentAdded")]
        [EnsureCode("be706d8c")]
        private static void OnInventoryComponentAddedPostfix(MyCubeBlock __instance) =>
            MarkChanged(__instance);

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MyCubeBlock), "OnInventoryComponentRemoved")]
        [EnsureCode("be706d8c")]
        private static void OnInventoryComponentRemovedPostfix(MyCubeBlock __instance) =>
            MarkChanged(__instance);
    }
}

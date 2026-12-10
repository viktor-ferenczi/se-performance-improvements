using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Sandbox.Game.GUI.HudViewers;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage.Generics;
using PointOfInterest = Sandbox.Game.GUI.HudViewers.MyHudMarkerRender.PointOfInterest;

namespace Shared.Patches
{
    // The HUD draws its markers (antennas, beacons, GPS) from pooled point of interest
    // objects. When markers are close together on the screen, MyHudMarkerRender.Draw takes a
    // fresh one from the pool for each group and moves the grouped markers into it, but at the
    // end it returns only the markers still in its list: the groups and the grouped markers
    // never go back. So every frame with grouped markers allocates new ones, each with its own
    // StringBuilder and lists, the largest garbage source on a client near a busy base.
    //
    // This records the groups the draw takes and the markers it moves into them, and returns
    // them to the pool after the draw, the way the game returns the others.
    //
    // The markers of a group are sorted with PointOfInterest.ComparePointOfInterest, which
    // compares their types with Enum.CompareTo(object), boxing both values on every
    // comparison. Near a large fleet that was half of the client's garbage. The transpiler
    // compares the underlying numbers instead, which gives the same result.
    [HarmonyPatch(typeof(MyHudMarkerRender))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class MyHudMarkerRenderPatch
    {
        private static IPluginConfig Config => Common.Config;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MyHudMarkerRenderPatch),
            () => Config.Enabled && Config.FixMemory
        );

        private static bool Prepare() => Optional.Prepare();

        public static void Update() => Optional.Update();

        // Draw runs on the HUD's task, one at a time
        private static readonly List<PointOfInterest> Taken = new List<PointOfInterest>();

        public static PointOfInterest AllocateGroup(MyDynamicObjectPool<PointOfInterest> pool)
        {
            var group = pool.Allocate();
            Taken.Add(group);
            return group;
        }

        public static void RemoveGrouped(List<PointOfInterest> list, int index)
        {
            Taken.Add(list[index]);
            list.RemoveAt(index);
        }

        [HarmonyTranspiler]
        [HarmonyPatch(nameof(MyHudMarkerRender.Draw))]
        [EnsureCode("fccd84d1")]
        private static IEnumerable<CodeInstruction> DrawTranspiler(
            IEnumerable<CodeInstruction> instructions,
            MethodBase patchedMethod
        )
        {
            var il = instructions.ToList();
            il.RecordOriginalCode(patchedMethod);

            var allocate = AccessTools.Method(
                typeof(MyDynamicObjectPool<PointOfInterest>),
                nameof(MyDynamicObjectPool<PointOfInterest>.Allocate)
            );
            var removeAt = AccessTools.Method(
                typeof(List<PointOfInterest>),
                nameof(List<PointOfInterest>.RemoveAt)
            );
            var replaced = 0;
            foreach (var ci in il)
            {
                if (ci.Calls(allocate))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = AccessTools.Method(
                        typeof(MyHudMarkerRenderPatch),
                        nameof(AllocateGroup)
                    );
                    replaced++;
                }
                else if (ci.Calls(removeAt))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = AccessTools.Method(
                        typeof(MyHudMarkerRenderPatch),
                        nameof(RemoveGrouped)
                    );
                    replaced++;
                }
            }

            if (replaced != 2)
                throw new CodeInstructionNotFound(
                    $"Expected one pool Allocate and one RemoveAt in MyHudMarkerRender.Draw, found {replaced}"
                );

            il.RecordPatchedCode(patchedMethod);
            return il;
        }

        public static int CompareTypes(
            ref PointOfInterest.PointOfInterestType a,
            PointOfInterest.PointOfInterestType b
        ) => ((int)a).CompareTo((int)b);

        [HarmonyTranspiler]
        [HarmonyPatch(typeof(PointOfInterest), nameof(PointOfInterest.ComparePointOfInterest))]
        [EnsureCode("453b102c")]
        private static IEnumerable<CodeInstruction> ComparePointOfInterestTranspiler(
            IEnumerable<CodeInstruction> instructions,
            MethodBase patchedMethod
        )
        {
            var il = instructions.ToList();
            il.RecordOriginalCode(patchedMethod);

            // box POIType; constrained. POIType; callvirt Enum.CompareTo(object)
            var compareTo = AccessTools.Method(typeof(System.Enum), nameof(System.Enum.CompareTo));
            var i = il.FindIndex(ci => ci.Calls(compareTo));
            if (i < 2 || il[i - 2].opcode != OpCodes.Box || il[i - 1].opcode != OpCodes.Constrained)
                throw new CodeInstructionNotFound("Enum.CompareTo of the POI types");

            il[i - 2].opcode = OpCodes.Nop;
            il[i - 2].operand = null;
            il[i - 1].opcode = OpCodes.Nop;
            il[i - 1].operand = null;
            il[i].opcode = OpCodes.Call;
            il[i].operand = AccessTools.Method(
                typeof(MyHudMarkerRenderPatch),
                nameof(CompareTypes)
            );

            il.RecordPatchedCode(patchedMethod);
            return il;
        }

        [HarmonyPostfix]
        [HarmonyPatch(nameof(MyHudMarkerRender.Draw))]
        [EnsureCode("fccd84d1")]
        private static void DrawPostfix(MyHudMarkerRender __instance)
        {
            if (Taken.Count == 0)
            {
                return;
            }

            var pool = __instance.m_pointOfInterestPool;
            foreach (var poi in Taken)
            {
                poi.Reset();
                pool.Deallocate(poi);
            }

            Taken.Clear();
        }
    }
}

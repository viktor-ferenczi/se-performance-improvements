using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using HarmonyLib;
using Havok;
using Sandbox.Common.ObjectBuilders.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.RenderDirect.ActorComponents;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage.Game;
using VRageMath;

namespace Shared.Patches
{
    // A thruster whose flame touches a grid damages the blocks in the flame. For each grid hit
    // MyThrust.DamageGrid collects those blocks into a new list, and the set of flame shapes
    // it checks them against uses the default comparer, which boxes the HkShape struct on
    // every lookup. A ship flying over a base, or many ships near each other, allocate a list
    // and a few boxes per thruster per damage check.
    //
    // This collects the blocks into a reused list and gives the shape set the handle comparer
    // the game already has for HkShape, which compares the same handle without boxing.
    [HarmonyPatch(typeof(MyThrust))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class MyThrustPatch
    {
        private static IPluginConfig Config => Common.Config;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MyThrustPatch),
            () => Config.Enabled && Config.FixMemory
        );

        private static bool Prepare() => Optional.Prepare();

        public static void Update() => Optional.Update();

        // Null while in use, so a nested call (damage starting another damage check) makes its own
        [System.ThreadStatic]
        private static List<MySlimBlock> blocks;

        [HarmonyPrefix]
        [HarmonyPatch("ThrustDamageDealDamage")]
        [EnsureCode("dba82a64")]
        private static void ThrustDamageDealDamagePrefix()
        {
            var set = MyThrust.m_blockSet;
            if (set != null && set.Count == 0 && set.Comparer != HkShape.Comparer)
                MyThrust.m_blockSet = new HashSet<HkShape>(HkShape.Comparer);
        }

        [HarmonyPrefix]
        [HarmonyPatch("DamageGrid")]
        [EnsureCode("22e97712")]
        private static bool DamageGridPrefix(
            MyThrust __instance,
            MyThrustFlameAnimator.FlameInfo flameInfo,
            LineD l,
            MyCubeGrid grid,
            HashSet<HkShape> shapes,
            uint dmgTimeMultiplier
        )
        {
            var definition = __instance.BlockDefinition;
            var radius = flameInfo.Radius * definition.FlameDamageLengthScale;
            var halfSize = new Vector3(radius, radius, l.Length * 0.5);
            var boxTransform = __instance.WorldMatrix;
            boxTransform.Translation = (l.To - l.From) * 0.5 + l.From;
            var box = new BoundingBoxD(-halfSize, halfSize);

            var list = blocks ?? new List<MySlimBlock>();
            blocks = null;
            try
            {
                grid.GetBlocksIntersectingOBB(in box, in boxTransform, list);
                foreach (var block in list)
                {
                    if (
                        block == __instance.SlimBlock
                        || block == null
                        || (
                            __instance.CubeGrid.GridSizeEnum != MyCubeSize.Large
                            && !(block.BlockDefinition.DeformationRatio > 0.25)
                        )
                    )
                        continue;

                    var blockShapes = block.CubeGrid.GetShapesFromPosition(block.Min);
                    if (blockShapes == null)
                        continue;

                    foreach (var shape in blockShapes)
                    {
                        if (shapes.Contains(shape))
                            block.DoDamage(
                                dmgTimeMultiplier * definition.FlameDamage,
                                MyDamageType.Thruster,
                                sync: true,
                                null,
                                __instance.EntityId,
                                0L
                            );
                    }
                }
            }
            finally
            {
                list.Clear();
                blocks = list;
            }

            return false;
        }
    }
}

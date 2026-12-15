using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using ServerPlugin.Config;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRageMath.Spatial;

namespace ServerPlugin.Patches;

// Let the game split first. Only the creation bounds of a crowded planet world
// can grow. Its native broadphase, local origin and tree proxy must agree.
[HarmonyPatch(typeof(MyClusterTree), nameof(MyClusterTree.ReorderClusters))]
internal static class PlanetClusterReservePatch
{
    private static bool Prepare() =>
        Common.Config is PerformanceConfig { Enabled: true, ReservePlanetClusterSpace: true };

    [HarmonyTranspiler]
    [EnsureCode("a129d62a")]
    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions,
        MethodBase __originalMethod
    )
    {
        var plans = __originalMethod
            .GetMethodBody()
            .LocalVariables.SingleOrDefault(v =>
                v.LocalType == typeof(List<MyClusterTree.MyClusterDescription>)
            );
        var il = instructions.ToList();
        // Just before the old-world teardown set, after all split retries.
        int i = il.FindIndex(op =>
            op.opcode == OpCodes.Newobj
            && op.operand is ConstructorInfo ctor
            && ctor.DeclaringType == typeof(HashSet<MyClusterTree.MyCluster>)
        );
        if (i < 0 || plans == null)
        {
            Common.Logger.Warning("Skipping terrain reserve. ReorderClusters batch setup changed.");
            return il;
        }
        il.Insert(i, new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(il[i]));
        il.Insert(i + 1, CodeInstruction.LoadLocal(plans.LocalIndex));
        il.Insert(i + 2, new CodeInstruction(OpCodes.Ldarg_2));
        il.Insert(
            i + 3,
            new CodeInstruction(
                OpCodes.Call,
                AccessTools.Method(typeof(PlanetClusterReservePatch), nameof(Reserve))
            )
        );
        return il;
    }

    private static void Reserve(
        MyClusterTree tree,
        List<MyClusterTree.MyClusterDescription> plans,
        ulong objectId
    )
    {
        if (
            tree.SingleCluster.HasValue
            || tree.ForcedClusters
            || tree.SuppressClusterReorder
            || MySession.Static?.Ready != true
            || plans.Count != 1
            || MyClusterTree.IdealClusterSize.X != 2 * ClusterPadding.Minimum
            || !tree.m_objectsData.TryGetValue(objectId, out var tile)
            || tile.Cluster != null
            || tile.ActivationHandler
                is not MyPhysicsBody { Entity: MyVoxelPhysics { ParentPlanet: { } planet } }
        )
            return;

        // An ordinary admission into one existing world. Never override a split
        // or a merge, even if one of its participants has only a single body.
        var plan = plans[0];
        const int minGrids = 32;
        if (plan.DynamicObjects.Count <= minGrids || !plan.DynamicObjects.Contains(tile))
            return;
        MyClusterTree.MyCluster donor = null;
        int grids = 0;
        foreach (var obj in plan.DynamicObjects)
        {
            if (obj == tile)
                continue;
            donor ??= obj.Cluster;
            if (obj.Cluster == null || obj.Cluster != donor)
                return;
            if (obj.ActivationHandler is MyGridPhysics)
                grids++;
        }
        if (grids < minGrids || donor == null)
            return;

        if (
            !PlanetClusterBounds.TryExtend(
                donor.AABB,
                plan.AABB,
                tile.AABB,
                MyClusterTree.MaximumClusterSize,
                out var bounds
            )
        )
            return;
        // GetClusterForPosition expects a 1 m query sphere to hit at most one world.
        var clearance = bounds.GetInflated(2);
        foreach (var world in tree.GetClusters())
            if (world != donor && world.AABB.Intersects(clearance))
                return;

        // Assignment of static objects has already finished. Leave the stock
        // plan intact if the extra strip would pick up any other static body.
        var statics = new List<ulong>();
        tree.m_staticTree.OverlapAllBoundingBox(ref bounds, statics);
        foreach (var id in statics)
            if (!plan.StaticObjects.Contains(tree.m_objectsData[id]))
                return;

        plan.AABB = bounds;
        plans[0] = plan;
        PlanetTerrainWake.Watch(tree, tile, planet);
    }
}

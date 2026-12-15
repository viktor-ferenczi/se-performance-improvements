using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRageMath.Spatial;

namespace Shared.Patches;

// Let the game split first. Only the creation bounds of a crowded planet world
// can grow. Its native broadphase, local origin and tree proxy must agree.
[HarmonyPatch(typeof(MyClusterTree), nameof(MyClusterTree.ReorderClusters))]
internal static class PlanetClusterReservePatch
{
    private static bool Prepare() =>
        Common.Config is { Enabled: true, ReservePlanetClusterSpace: true };

    [HarmonyTranspiler]
    [EnsureCode("a129d62a")]
    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions,
        MethodBase __originalMethod,
        ILGenerator generator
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
        var reordered = AccessTools.Field(
            typeof(MyClusterTree),
            nameof(MyClusterTree.OnClustersReordered)
        );
        int finish = il.FindIndex(op => op.LoadsField(reordered));
        if (i < 0 || plans == null || finish <= i)
        {
            Common.Logger.Warning("Skipping terrain reserve. ReorderClusters batch setup changed.");
            return il;
        }
        // Keep the reservation local to this invocation. If the game throws
        // during the rebuild, there is no callback left to run on a later one.
        var planet = generator.DeclareLocal(typeof(MyPlanet));
        il.InsertRange(
            finish,
            new[]
            {
                CodeInstruction.LoadArgument(0).MoveLabelsFrom(il[finish]),
                CodeInstruction.LoadArgument(2),
                CodeInstruction.LoadLocal(planet.LocalIndex),
                CodeInstruction.Call(typeof(PlanetTerrainWake), nameof(PlanetTerrainWake.Watch)),
            }
        );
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
        il.Insert(i + 4, CodeInstruction.StoreLocal(planet.LocalIndex));
        return il;
    }

    private static MyPlanet Reserve(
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
            || !Sync.IsServer
            || plans.Count != 1
            || MyClusterTree.IdealClusterSize.X != 2 * ClusterPadding.Minimum
            || !tree.m_objectsData.TryGetValue(objectId, out var tile)
            || tile.Cluster != null
            || tile.ActivationHandler
                is not MyPhysicsBody { Entity: MyVoxelPhysics { ParentPlanet: { } planet } }
        )
            return null;

        // An ordinary admission into one existing world. Never override a split
        // or a merge, even if one of its participants has only a single body.
        var plan = plans[0];
        var donor = PlanetClusterBounds.SingleDonor(
            plan.DynamicObjects,
            tile,
            static obj => obj.Cluster,
            static obj => obj.ActivationHandler is MyGridPhysics
        );
        if (donor == null)
            return null;

        if (
            !PlanetClusterBounds.TryExtend(
                donor.AABB,
                plan.AABB,
                tile.AABB,
                MyClusterTree.MaximumClusterSize,
                out var bounds
            )
        )
            return null;
        if (!PlanetClusterBounds.HasClearance(bounds, donor, tree.GetClusters()))
            return null;

        // Assignment of static objects has already finished. Leave the stock
        // plan intact if the extra strip would pick up any other static body.
        var statics = new List<ulong>();
        tree.m_staticTree.OverlapAllBoundingBox(ref bounds, statics);
        if (!PlanetClusterBounds.OwnsStatics(statics, tree.m_objectsData, plan.StaticObjects))
            return null;

        plan.AABB = bounds;
        plans[0] = plan;
        return planet;
    }
}

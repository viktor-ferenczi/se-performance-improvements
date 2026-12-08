using System.Collections.Generic;
using HarmonyLib;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using VRage.Collections;
using VRage.Groups;
using VRage.ModAPI;
using VRageMath;

namespace Shared.Patches
{
    // FixFastClusterMoves for teleported grids (SE-2521). MyCubeGrid.Teleport turns the physics of the
    // grid group off and back on, so every teleport removes the bodies from the cluster tree and
    // adds them again, and the re-add runs the reorder FastClusterMove avoids for moves. Trade
    // Lanes teleports a ship every frame of a 10 km/s ride, which rebuilt and woke the crowd around
    // Moon Station on every departure. Once the grid reads fast, its group is moved here the way the
    // game moves an active body (SetWorldMatrix, physics on), which reports a MoveObject to
    // FastClusterMove. A single teleport (jump drive, respawn, admin move) never reads fast, and a
    // group bound to something outside it (a constraint to a grid or voxel it would leave behind)
    // is left to the game.
    [HarmonyPatch(typeof(MyCubeGrid), nameof(MyCubeGrid.Teleport))]
    public static class MyCubeGridTeleportFastPatch
    {
        private static readonly HashSet<IMyEntity> Entities = new HashSet<IMyEntity>();

        private static readonly HashSet<ulong> Bodies = new HashSet<ulong>();

        [HarmonyPrefix]
        private static bool Prefix(MyCubeGrid __instance, MatrixD worldMatrix, object source)
        {
            var tree = MyPhysics.Clusters;
            if (
                !MyClusterTreeFastPatch.Enabled
                || tree == null
                || tree.SingleCluster.HasValue
                || tree.ForcedClusters
            )
                return true;
            var group = MyCubeGridGroups.Static.Physical.GetGroup(__instance);
            if (group == null)
                return true;

            var delta = worldMatrix.Translation - __instance.PositionComp.GetPosition();
            var frame = MySession.Static?.GameplayFrameCounter ?? 0;
            var fast = false;
            foreach (var node in group.Nodes)
            {
                var grid = node.NodeData;
                var gridFast = FastClusterMove.StepTeleport(
                    tree,
                    grid.EntityId,
                    grid.PositionComp.WorldAABB.Center + delta,
                    frame,
                    MyClusterTreeFastPatch.Speed
                );
                if (grid == __instance)
                    fast = gridFast;
            }
            if (
                !fast
                || !Movable(group.Nodes)
                || !FastClusterMove.IsTeleportPathClear(tree, Bodies, delta)
            )
                return true;

            foreach (var entity in Entities)
                if (entity is MyCubeBlock block)
                    block.OnTeleport();
            foreach (var node in group.Nodes)
            {
                var grid = node.NodeData;
                var matrix = grid.PositionComp.WorldMatrixRef;
                matrix.Translation += delta;
                grid.PositionComp.SetWorldMatrix(
                    ref matrix,
                    source,
                    forceUpdate: false,
                    updateChildren: true,
                    updateLocal: true,
                    skipTeleportCheck: true
                );
            }
            return false;
        }

        // Every grid has its physics on, and no body of the group is bound to one outside it. Fills
        // Entities with the grids and everything under them.
        private static bool Movable(
            HashSetReader<MyGroups<MyCubeGrid, MyGridPhysicalGroupData>.Node> nodes
        )
        {
            Entities.Clear();
            Bodies.Clear();
            foreach (var node in nodes)
            {
                var grid = node.NodeData;
                if (grid.Physics == null || !grid.Physics.Enabled || grid.IsStatic)
                    return false;
                Entities.Add(grid);
                grid.Hierarchy?.GetChildrenRecursive(Entities);
            }
            foreach (var entity in Entities)
            {
                if (!(entity.Physics is MyPhysicsBody body))
                    continue;
                if (body.ClusterObjectID != ulong.MaxValue)
                    Bodies.Add(body.ClusterObjectID);
                foreach (var constraint in body.Constraints)
                {
                    var a = constraint.RigidBodyA?.GetEntity(0u);
                    var b = constraint.RigidBodyB?.GetEntity(0u);
                    var other = a == entity ? b : a;
                    if (other != null && !Entities.Contains(other))
                        return false;
                }
            }
            return true;
        }
    }
}

using System;
using System.Collections.Generic;
using Sandbox;
using Sandbox.Game.Entities;
using VRage.Game.Entity;
using VRage.Voxels;
using VRageMath;
using VRageMath.Spatial;

namespace ServerPlugin.Patches;

// A sleeping grid can lose its support and stay suspended until a world rebuild.
// When we avoid that rebuild, give the affected bodies a chance to fall.
internal static class PlanetTerrainWake
{
    internal static void Watch(MyClusterTree tree, MyClusterTree.MyObjectData tile, MyPlanet planet)
    {
        // The replacement world does not exist until the plan is committed.
        tree.OnClustersReordered += Created;
        void Created()
        {
            tree.OnClustersReordered -= Created;
            if (tile.Cluster is { UserData: not null } cluster)
                WatchWorld(tree, cluster, planet);
        }
    }

    private static void WatchWorld(
        MyClusterTree tree,
        MyClusterTree.MyCluster cluster,
        MyPlanet planet
    )
    {
        bool removed = false;
        var changed = new MyVoxelBase.StorageChanged(Changed);
        var range = typeof(MyVoxelBase).GetEvent("RangeChanged");
        range.AddEventHandler(planet, changed);
        tree.OnClusterRemoved += Removed;

        void Removed(object world, int id)
        {
            if (!ReferenceEquals(world, cluster.UserData))
                return;
            removed = true;
            range.RemoveEventHandler(planet, changed);
            tree.OnClusterRemoved -= Removed;
        }

        void Changed(MyVoxelBase source, Vector3I min, Vector3I max, MyStorageDataTypeFlags data)
        {
            if ((data & MyStorageDataTypeFlags.Content) == 0)
                return;
            var box = PlanetClusterBounds.EditedCells(planet.PositionLeftBottomCorner, min, max);
            if (!cluster.AABB.Intersects(box))
                return;
            // Storage callbacks can run on workers. Query the pruning tree and touch
            // Havok on the update thread after the collision cells were invalidated.
            MySandboxGame.Static.Invoke(
                () =>
                {
                    if (!removed && !planet.MarkedForClose)
                        Wake(cluster, box);
                },
                "Performance.TerrainWake"
            );
        }
    }

    private static void Wake(MyClusterTree.MyCluster cluster, BoundingBoxD box)
    {
        var nearby = new List<MyEntity>();
        MyGamePruningStructure.GetTopMostEntitiesInBox(ref box, nearby, MyEntityQueryType.Dynamic);
        var frozen =
            AppDomain.CurrentDomain.GetData("CometWorks.Cluster.IsFrozen") as Func<long, bool>;
        foreach (var entity in nearby)
        {
            if (
                entity is not MyCubeGrid grid
                || grid.MarkedForClose
                || grid.IsStatic
                || grid.Physics
                    is not { IsInWorld: true, IsActive: false, RigidBody: not null } physics
                || !ReferenceEquals(physics.HavokWorld, cluster.UserData)
                || !box.Intersects(grid.PositionComp.WorldAABB)
                || frozen?.Invoke(grid.EntityId) == true
            )
                continue;
            if (ForcedSleepService.IsSlept(grid))
                ForcedSleepService.Wake(grid, "terrain");
            else
                grid.ActivatePhysics();
        }
    }
}

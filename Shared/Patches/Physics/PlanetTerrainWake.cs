using System;
using System.Collections.Generic;
using Sandbox;
using Sandbox.Game.Entities;
using VRage.Game.Entity;
using VRage.Voxels;
using VRageMath;
using VRageMath.Spatial;
#if MAGNETAR
using ServerPlugin.Patches;
#endif

namespace Shared.Patches;

// A sleeping grid can lose its support and stay suspended until a world rebuild.
// When we avoid that rebuild, give the affected bodies a chance to fall.
internal static class PlanetTerrainWake
{
    internal static void Watch(MyClusterTree tree, ulong tileId, MyPlanet planet)
    {
        if (
            planet == null
            || !tree.m_objectsData.TryGetValue(tileId, out var tile)
            || tile.Cluster is not { UserData: not null } cluster
        )
            return;

        var edits = new PlanetTerrainEdits();
        var nearby = new List<MyEntity>();
        var corner = planet.PositionLeftBottomCorner;
        Action drain = Drain;
        planet.RangeChanged += Changed;
        tree.OnClusterRemoved += Removed;

        void Removed(object world, int id)
        {
            if (!ReferenceEquals(world, cluster.UserData))
                return;
            edits.Remove();
            planet.RangeChanged -= Changed;
            tree.OnClusterRemoved -= Removed;
        }

        void Changed(MyVoxelBase source, Vector3I min, Vector3I max, MyStorageDataTypeFlags data)
        {
            if (
                (data & MyStorageDataTypeFlags.Content) != 0
                && edits.Add(cluster.AABB, corner, min, max)
            )
                MySandboxGame.Static.Invoke(drain, "Performance.TerrainWake");
        }

        void Drain()
        {
            if (!edits.Take(out var box) || planet.MarkedForClose)
                return;
            try
            {
                MyGamePruningStructure.GetTopMostEntitiesInBox(
                    ref box,
                    nearby,
                    MyEntityQueryType.Dynamic
                );
                var frozen =
                    AppDomain.CurrentDomain.GetData("CometWorks.Cluster.IsFrozen")
                    as Func<long, bool>;
                foreach (var entity in nearby)
                {
                    if (
                        entity is not MyCubeGrid grid
                        || grid.MarkedForClose
                        || grid.IsStatic
                        || grid.Physics
                            is not { IsInWorld: true, IsActive: false, RigidBody: not null } physics
                        || !ReferenceEquals(physics.HavokWorld, cluster.UserData)
                        || frozen?.Invoke(grid.EntityId) == true
                    )
                        continue;
#if MAGNETAR
                    if (ForcedSleepService.IsSlept(grid))
                    {
                        if (edits.Affects(grid.PositionComp.WorldAABB, held: true))
                            ForcedSleepService.Wake(grid, "terrain");
                        continue;
                    }
#endif
                    if (edits.Affects(grid.PositionComp.WorldAABB, held: false))
                        grid.ActivatePhysics();
                }
            }
            finally
            {
                nearby.Clear();
            }
        }
    }
}

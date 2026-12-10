using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Havok;
using Sandbox;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using Sandbox.RenderDirect.ActorComponents;
using Shared.Config;
using Shared.Plugin;
using Shared.Stats;
using Shared.Tools;
using VRage.Game;
using VRage.Game.Entity;
using VRageMath;

namespace Shared.Patches
{
    // Skips the Havok query of a thruster flame's damage check while nothing it could damage is
    // in the flame.
    //
    // Where the game runs the server side, every flame of every working thruster creates a Havok
    // capsule every 100 frames and runs a penetration query with it (ThrustDamageShapeCast), idle
    // thrusters included. Almost always nothing but the thruster's own grid is there. The game
    // then deals damage (ThrustDamageDealDamage) to
    // - every destroyable entity it hit (characters, floating objects, ...), and
    // - the blocks of every grid it hit, but only those that intersect the flame's box
    //   (DamageGrid), other than the thruster itself.
    //
    // So with no grid block in that box and nothing else in the flame's AABB the query cannot
    // lead to any damage: the plugin skips it and leaves the hit list empty, as the game does
    // when the query finds nothing. Voxels and safe zones are never damaged. Anything else near
    // the flame makes the game run its query as before.
    //
    // What is near the flames comes from the pruning structure, once per grid and frame (see
    // Neighbors). Something that teleports next to a flame in the middle of a frame, after that
    // grid's list was made, is seen at the flame's next check, 100 frames later.
    [HarmonyPatch(typeof(MyThrust))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    public static class MyThrustDamagePatch
    {
        private static IPluginConfig Config => Common.Config;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MyThrustDamagePatch),
            () => Config.Enabled && Config.FixThrusterDamage
        );

        private static bool Prepare() => Optional.Prepare();

        // Room for collision shapes beyond the entities' AABBs, in meters
        private const double Padding = 0.5;

        // Main thread only
        private static readonly List<MySlimBlock> BlocksInBox = new List<MySlimBlock>();

        private static long casts;
        private static long skipped;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Update()
        {
            Optional.Update();

            // The game drops every OnEntityAdd handler when a session unloads
            var session = MySession.Static;
            if (session != null && session != subscribed)
            {
                MyEntities.OnEntityAdd -= OnEntityAdd;
                MyEntities.OnEntityAdd += OnEntityAdd;
                subscribed = session;
            }
        }

        // Casts seen and skipped since the last snapshot, in the shape of a cache hit rate
        public static void CaptureStatistics(StatisticsSnapshot snapshot)
        {
            snapshot.Caches.Add(
                new CacheStatEntry(
                    "Thrust.SkippedFlameDamageCast",
                    Interlocked.Exchange(ref casts, 0),
                    Interlocked.Exchange(ref skipped, 0),
                    0
                )
            );
        }

        [HarmonyPrefix]
        [HarmonyPatch("ThrustDamageShapeCast")]
        [EnsureCode("14186fbb")]
        private static bool ThrustDamageShapeCastPrefix(
            MyThrust __instance,
            LineD damageLine,
            MyThrustFlameAnimator.FlameInfo flameInfo
        )
        {
            if (Thread.CurrentThread != MySandboxGame.Static.UpdateThread)
                return true;

            casts++;
            if (!NothingToDamage(__instance, flameInfo, damageLine))
                return true;

            skipped++;
            return false;
        }

        // True if the flame's damage check could not damage anything: no grid block in the flame's
        // box (as DamageGrid sees it) and nothing else destroyable in the flame. Public for the
        // regression probe in Tools/ThrusterDamage.
        public static bool NothingToDamage(
            MyThrust thrust,
            MyThrustFlameAnimator.FlameInfo flame,
            LineD line
        )
        {
            var radius = flame.Radius * thrust.BlockDefinition.FlameDamageLengthScale;
            var box = new BoundingBoxD(
                Vector3D.Min(line.From, line.To),
                Vector3D.Max(line.From, line.To)
            ).Inflate(radius + Padding);

            foreach (var entity in GetNeighbors(thrust.CubeGrid, ref box))
            {
                if (entity.MarkedForClose || !entity.PositionComp.WorldAABB.Intersects(box))
                    continue;

                if (!(entity is MyCubeGrid grid))
                    return false;

                if (
                    grid.BlocksDestructionEnabled
                    && !grid.IsPreview
                    && HasBlockInFlame(thrust, radius, line, grid)
                )
                    return false;
            }

            return true;
        }

        // What may be near a grid's flames: the top-most entities whose AABB reaches into the
        // grid's AABB grown by Reach, other than voxels and safe zones, which flames never damage.
        //
        // The pruning structure pads the boxes of moving and recently moved entities, so a query
        // for one flame's box returns over a hundred entities around a crowded parking area. A
        // grid's thrusters run their damage checks on the same frame, so the list is made once per
        // grid and frame and shared by its flames. A new entity anywhere starts the lists over.
        private sealed class Neighbors
        {
            public double Reach;
            public readonly List<MyEntity> Entities = new List<MyEntity>();
        }

        // How far beyond a grid's AABB a neighbor list looks at least, in meters. Longer flames
        // make a longer list.
        private const double MinReach = 10;

        private static readonly Dictionary<MyCubeGrid, Neighbors> NeighborsByGrid =
            new Dictionary<MyCubeGrid, Neighbors>();
        private static readonly Stack<Neighbors> Pool = new Stack<Neighbors>();
        private static int neighborsFrame = -1;
        private static int neighborsAdded = -1;
        private static int added;

        private static MySession subscribed;

        private static void OnEntityAdd(MyEntity _) => Interlocked.Increment(ref added);

        private static List<MyEntity> GetNeighbors(MyCubeGrid grid, ref BoundingBoxD flameBox)
        {
            var frame = MySession.Static.GameplayFrameCounter;
            if (frame != neighborsFrame || added != neighborsAdded)
            {
                foreach (var old in NeighborsByGrid.Values)
                    Pool.Push(old);
                NeighborsByGrid.Clear();
                neighborsFrame = frame;
                neighborsAdded = added;
            }

            var gridBox = grid.PositionComp.WorldAABB;
            var reach = Reach(ref gridBox, ref flameBox);
            if (NeighborsByGrid.TryGetValue(grid, out var neighbors) && neighbors.Reach >= reach)
                return neighbors.Entities;

            if (neighbors == null)
            {
                neighbors = Pool.Count != 0 ? Pool.Pop() : new Neighbors();
                NeighborsByGrid[grid] = neighbors;
            }

            neighbors.Reach = Math.Max(reach, MinReach);
            var box = gridBox.Inflate(neighbors.Reach);
            var entities = neighbors.Entities;
            entities.Clear();
            MyGamePruningStructure.GetTopMostEntitiesInBox(ref box, entities);
            entities.RemoveAll(entity =>
                entity is MyVoxelBase
                || entity is MySafeZone
                || !entity.PositionComp.WorldAABB.Intersects(box)
            );
            return entities;
        }

        // How far the grid's AABB has to grow to contain the flame's box
        private static double Reach(ref BoundingBoxD gridBox, ref BoundingBoxD flameBox)
        {
            var below = gridBox.Min - flameBox.Min;
            var above = flameBox.Max - gridBox.Max;
            return Math.Max(0, Math.Max(below.Max(), above.Max()));
        }

        // The blocks MyThrust.DamageGrid would damage if the query hit them
        private static bool HasBlockInFlame(
            MyThrust thrust,
            float radius,
            LineD line,
            MyCubeGrid grid
        )
        {
            var half = new Vector3(radius, radius, line.Length * 0.5);
            var box = new BoundingBoxD(-half, half);
            var transform = thrust.WorldMatrix;
            transform.Translation = (line.To - line.From) * 0.5 + line.From;

            BlocksInBox.Clear();
            grid.GetBlocksIntersectingOBB(in box, in transform, BlocksInBox);
            try
            {
                var small = thrust.CubeGrid.GridSizeEnum != MyCubeSize.Large;
                foreach (var block in BlocksInBox)
                {
                    if (block == null || block == thrust.SlimBlock)
                        continue;
                    if (small && !(block.BlockDefinition.DeformationRatio > 0.25))
                        continue;
                    return true;
                }
            }
            finally
            {
                BlocksInBox.Clear();
            }

            return false;
        }
    }
}

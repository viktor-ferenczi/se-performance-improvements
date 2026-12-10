using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Shared.Config;
using Shared.Plugin;
using Shared.Stats;
using Shared.Tools;
using SpaceEngineers.Game.Entities.Blocks;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRageMath;

namespace Shared.Patches
{
    // Skips the landing gear lock search while nothing the gear could lock to is near it.
    //
    // On the server every working landing gear and magnetic plate that is not locked queues a
    // Havok box penetration query per lock dummy every 10 ticks (FindBodyParallel). Most of them
    // find nothing, and nothing around them moves for minutes. The plugin remembers, per gear,
    // whether anything it could lock to was in reach, and reuses that answer until something
    // moves, appears or gets a block near the gear.
    //
    // Changes are tracked in cubic cells of CellSize meters. Every entity move reported to the
    // game's pruning structure, every entity added to it and every block added to a grid marks
    // the cells its box covers. A gear's answer holds while none of the cells around its lock
    // boxes (grown by the largest reach) was marked since the answer was made.
    //
    // The answer itself (FindCandidate) looks at what is near each lock box:
    // - the gear's own grid, characters and safe zones are never lock targets (CanAttachTo),
    // - another grid counts only if one of its blocks reaches into the box (grown by
    //   BlockPadding), or if it has blocks whose subparts have collision of their own and may
    //   reach out of their cells: doors by up to DoorReach, pistons by up to their extension,
    // - anything else (voxels, floating objects, ...) counts if its AABB reaches into the box.
    //
    // A gear near something that moved in the last QuietFrames frames, its own grid included,
    // runs the game's query as before. With nothing to lock to in reach, the skipped
    // query could not have found a body, so the gear sees no candidate at its next update, as with
    // an empty result, and LockMode, ReadyToLock and auto-lock behave the same.
    [HarmonyPatch(typeof(MyLandingGear))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    public static class MyLandingGearPatch
    {
        private static IPluginConfig Config => Common.Config;

        private static bool Wanted => Config.Enabled && Config.FixLandingGear;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MyLandingGearPatch),
            () => Wanted
        );

        private static bool Prepare() => Optional.Prepare();

        private const double CellSize = 32;

        // Room for collision shapes and Havok's convex radius beyond the blocks' cell bounds, in
        // meters
        private const float BlockPadding = 0.5f;

        // How far a door's or a target dummy's moving subparts may reach out of its cells
        private const float DoorReach = 2.5f;

        // Something that moved this recently near a gear makes it use the game's query
        private const ulong QuietFrames = 60;

        private static readonly MyObjectBuilderType[] DoorTypes =
        {
            typeof(MyObjectBuilder_Door),
            typeof(MyObjectBuilder_AdvancedDoor),
            typeof(MyObjectBuilder_AirtightHangarDoor),
            typeof(MyObjectBuilder_AirtightSlideDoor),
            typeof(SpaceEngineers.ObjectBuilders.ObjectBuilders.MyObjectBuilder_TargetDummyBlock),
        };

        private static readonly MyObjectBuilderType[] PistonTypes =
        {
            typeof(MyObjectBuilder_PistonBase),
            typeof(MyObjectBuilder_ExtendedPistonBase),
        };

        private static readonly Vector3 LockBoxScale = new Vector3(2f, 1f, 2f);

        private static readonly AccessTools.FieldRef<MyLandingGear, int> ParallelQueriesCount =
            AccessTools.FieldRefAccess<MyLandingGear, int>("m_parallelQueriesCount");

        private sealed class Cell
        {
            public long Version;
            public ulong ChangedFrame;
            public ulong UsedFrame;
        }

        private sealed class Answer
        {
            public long Version;
            public bool Empty;
            public Vector3I CellMin;
            public Vector3I CellMax;
        }

        // Main thread only, the changes from other threads go through the queues
        private static readonly Dictionary<Vector3I, Cell> Cells = new Dictionary<Vector3I, Cell>();
        private static ConditionalWeakTable<MyLandingGear, Answer> answers =
            new ConditionalWeakTable<MyLandingGear, Answer>();
        private static long version;
        private static float reach;

        private static readonly ConcurrentQueue<MyEntity> MovedEntities =
            new ConcurrentQueue<MyEntity>();
        private static readonly ConcurrentQueue<BoundingBoxD> ChangedBoxes =
            new ConcurrentQueue<BoundingBoxD>();

        private static readonly List<MyEntity> EntitiesInBox = new List<MyEntity>();
        private static readonly List<MySlimBlock> BlocksInBox = new List<MySlimBlock>();
        private static readonly List<Vector3I> UnusedCells = new List<Vector3I>();

        private static long searches;
        private static long skipped;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Update()
        {
            Optional.Update();

            if (!Wanted)
            {
                if (Cells.Count != 0)
                    Reset();
                return;
            }

            Drain();

            var frame = MySandboxGame.Static.SimulationFrameCounter;
            if (frame % 600 == 0)
                DropUnusedCells(frame);
        }

        // Reads the search counters into the snapshot, resetting them. A hit is a skipped search.
        public static void CaptureStatistics(StatisticsSnapshot snapshot)
        {
            snapshot.Caches.Add(
                new CacheStatEntry(
                    "LandingGear.SkippedLockSearch",
                    Interlocked.Exchange(ref searches, 0),
                    Interlocked.Exchange(ref skipped, 0),
                    Cells.Count
                )
            );
        }

        // Runs before FixMemory's prefix on the same method, which then skips its search too
        [HarmonyPrefix]
        [HarmonyPriority(Priority.High)]
        [HarmonyPatch("FindBodyParallel")]
        [EnsureCode("6be58891")]
        private static bool FindBodyParallelPrefix(MyLandingGear __instance)
        {
            // The original returns right away in these cases, let it
            var grid = __instance.CubeGrid;
            if (grid.IsPreview || ParallelQueriesCount(__instance) != 0)
                return true;

            if (grid.Physics == null)
                return true;

            if (Thread.CurrentThread != MySandboxGame.Static.UpdateThread)
                return true;

            Interlocked.Increment(ref searches);
            if (!NothingInRange(__instance))
                return true;

            Interlocked.Increment(ref skipped);
            return false;
        }

        // True if no entity the gear could lock to reaches into any of its lock boxes, so the
        // Havok query would find nothing. Main thread only. Public for the regression rig's
        // shadow check.
        public static bool NothingInRange(MyLandingGear gear)
        {
            Drain();

            var frame = MySandboxGame.Static.SimulationFrameCounter;
            if (answers.TryGetValue(gear, out var answer) && IsCurrent(answer, frame))
                return answer.Empty;

            if (
                !GetCells(gear, out var cellMin, out var cellMax) || IsBusy(cellMin, cellMax, frame)
            )
                return false;

            if (answer == null)
            {
                answer = new Answer();
                answers.Add(gear, answer);
            }

            answer.Version = version;
            answer.Empty = !FindCandidate(gear);
            answer.CellMin = cellMin;
            answer.CellMax = cellMax;
            return answer.Empty;
        }

        // The answer holds if no cell around the gear changed since, and all are still tracked
        private static bool IsCurrent(Answer answer, ulong frame)
        {
            for (var x = answer.CellMin.X; x <= answer.CellMax.X; x++)
            for (var y = answer.CellMin.Y; y <= answer.CellMax.Y; y++)
            for (var z = answer.CellMin.Z; z <= answer.CellMax.Z; z++)
            {
                if (
                    !Cells.TryGetValue(new Vector3I(x, y, z), out var cell)
                    || cell.Version > answer.Version
                )
                    return false;
                cell.UsedFrame = frame;
            }

            return true;
        }

        // Starts tracking the cells around the gear; true if something changed there recently
        private static bool IsBusy(Vector3I cellMin, Vector3I cellMax, ulong frame)
        {
            var busy = false;
            for (var x = cellMin.X; x <= cellMax.X; x++)
            for (var y = cellMin.Y; y <= cellMax.Y; y++)
            for (var z = cellMin.Z; z <= cellMax.Z; z++)
            {
                var position = new Vector3I(x, y, z);
                if (!Cells.TryGetValue(position, out var cell))
                {
                    // Nothing is known about the recent past of a new cell: the pruning
                    // structure may not have caught up with a move into it yet
                    cell = new Cell { Version = version, ChangedFrame = frame };
                    Cells.Add(position, cell);
                }

                cell.UsedFrame = frame;
                busy |= frame - cell.ChangedFrame < QuietFrames;
            }

            return busy;
        }

        // The cells around the gear's lock boxes, grown by the largest reach
        private static bool GetCells(MyLandingGear gear, out Vector3I cellMin, out Vector3I cellMax)
        {
            var box = gear.PositionComp.WorldAABB;
            if (!box.Min.IsValid() || !box.Max.IsValid())
            {
                cellMin = cellMax = Vector3I.Zero;
                return false;
            }

            // The lock dummies sit in the gear block; the boxes reach out of it by their size
            box.Inflate(box.HalfExtents.Max() + BlockPadding + Reach);
            ToCells(ref box, out cellMin, out cellMax);
            return true;
        }

        private static void ToCells(
            ref BoundingBoxD box,
            out Vector3I cellMin,
            out Vector3I cellMax
        )
        {
            cellMin = Vector3I.Floor(box.Min / CellSize);
            cellMax = Vector3I.Floor(box.Max / CellSize);
        }

        // Largest reach out of a grid's cells: door subparts and piston segments
        private static float Reach
        {
            get
            {
                if (reach > 0)
                    return reach;

                var longest = DoorReach;
                foreach (
                    var definition in MyDefinitionManager.Static.GetDefinitionsOfType<MyPistonBaseDefinition>()
                )
                {
                    var size = MyDefinitionManager.Static.GetCubeSize(definition.CubeSize);
                    longest = Math.Max(longest, definition.Maximum + size);
                }

                reach = longest;
                return reach;
            }
        }

        // True if anything the gear could lock to reaches into one of its lock boxes
        private static bool FindCandidate(MyLandingGear gear)
        {
            var lockPositions = gear.LockPositions;
            if (lockPositions == null)
                return false;

            var grid = gear.CubeGrid;
            try
            {
                foreach (var lockPosition in lockPositions)
                {
                    // The same box as in FindBodyParallel
                    gear.GetBoxFromMatrix(
                        lockPosition,
                        out var halfExtents,
                        out var position,
                        out var orientation
                    );
                    halfExtents *= LockBoxScale;
                    orientation.Normalize();

                    var boxMatrix = MatrixD.CreateFromQuaternion(orientation);
                    boxMatrix.Translation = position;
                    var localBox = new BoundingBoxD(-halfExtents, halfExtents);
                    localBox.Inflate(BlockPadding);
                    var lockAabb = localBox.TransformFast(ref boxMatrix);

                    var nearBox = lockAabb;
                    nearBox.Inflate(Reach);
                    MyGamePruningStructure.GetTopMostEntitiesInBox(ref nearBox, EntitiesInBox);
                    foreach (var entity in EntitiesInBox)
                    {
                        if (IsCandidate(entity, grid, ref lockAabb, ref localBox, ref boxMatrix))
                            return true;
                    }

                    EntitiesInBox.Clear();
                }
            }
            finally
            {
                EntitiesInBox.Clear();
            }

            return false;
        }

        private static bool IsCandidate(
            MyEntity entity,
            MyCubeGrid grid,
            ref BoundingBoxD lockAabb,
            ref BoundingBoxD localBox,
            ref MatrixD boxMatrix
        )
        {
            if (entity == grid || entity is MyCharacter || entity is MySafeZone)
                return false;

            // The pruning structure holds a few children too
            if (entity.Parent != null)
                return entity.GetTopMostParent() != grid;

            if (!(entity is MyCubeGrid other))
                return entity.PositionComp.WorldAABB.Intersects(ref lockAabb);

            if (other.IsPreview)
                return false;

            var gridAabb = other.PositionComp.WorldAABB;
            if (HasAny(other, PistonTypes))
                return gridAabb.Inflate(Reach).Intersects(ref lockAabb);

            if (HasAny(other, DoorTypes))
                return gridAabb.Inflate(DoorReach).Intersects(ref lockAabb);

            if (!gridAabb.Intersects(ref lockAabb))
                return false;

            // The grid's blocks lie inside its local AABB
            var gridBox = new MyOrientedBoundingBoxD(
                other.PositionComp.LocalAABB,
                other.WorldMatrix
            );
            var lockBox = new MyOrientedBoundingBoxD(localBox, boxMatrix);
            if (!gridBox.Intersects(ref lockBox))
                return false;

            try
            {
                other.GetBlocksIntersectingOBB(in localBox, in boxMatrix, BlocksInBox);
                return BlocksInBox.Count != 0;
            }
            finally
            {
                BlocksInBox.Clear();
            }
        }

        private static bool HasAny(MyCubeGrid grid, MyObjectBuilderType[] types)
        {
            var counters = grid.BlocksCounters;
            foreach (var type in types)
            {
                if (counters.TryGetValue(type, out var count) && count > 0)
                    return true;
            }

            return false;
        }

        // Marks the cells of the changes reported since the last call
        private static void Drain()
        {
            if (MovedEntities.IsEmpty && ChangedBoxes.IsEmpty)
                return;

            var frame = MySandboxGame.Static.SimulationFrameCounter;
            while (MovedEntities.TryDequeue(out var entity))
            {
                var box = entity.PositionComp.WorldAABB;
                Mark(ref box, frame);
            }

            while (ChangedBoxes.TryDequeue(out var box))
                Mark(ref box, frame);
        }

        private static void Mark(ref BoundingBoxD box, ulong frame)
        {
            if (Cells.Count == 0 || !box.Min.IsValid() || !box.Max.IsValid())
                return;

            box.Inflate(BlockPadding);
            ToCells(ref box, out var cellMin, out var cellMax);
            var count =
                (long)(cellMax.X - cellMin.X + 1)
                * (cellMax.Y - cellMin.Y + 1)
                * (cellMax.Z - cellMin.Z + 1);
            version++;

            if (count > Cells.Count)
            {
                // A large box: fewer cells are tracked than it covers
                foreach (var pair in Cells)
                {
                    if (pair.Key.IsInsideInclusiveEnd(ref cellMin, ref cellMax))
                        Touch(pair.Value, frame);
                }

                return;
            }

            for (var x = cellMin.X; x <= cellMax.X; x++)
            for (var y = cellMin.Y; y <= cellMax.Y; y++)
            for (var z = cellMin.Z; z <= cellMax.Z; z++)
            {
                if (Cells.TryGetValue(new Vector3I(x, y, z), out var cell))
                    Touch(cell, frame);
            }
        }

        private static void Touch(Cell cell, ulong frame)
        {
            cell.Version = version;
            cell.ChangedFrame = frame;
        }

        private static void DropUnusedCells(ulong frame)
        {
            foreach (var pair in Cells)
            {
                if (frame - pair.Value.UsedFrame > 6000)
                    UnusedCells.Add(pair.Key);
            }

            foreach (var position in UnusedCells)
                Cells.Remove(position);
            UnusedCells.Clear();
        }

        private static void Reset()
        {
            Cells.Clear();
            answers = new ConditionalWeakTable<MyLandingGear, Answer>();
            while (MovedEntities.TryDequeue(out _)) { }
            while (ChangedBoxes.TryDequeue(out _)) { }
        }

        // Every entity position change goes through here, from any thread
        [HarmonyPrefix]
        [HarmonyPatch(typeof(MyGamePruningStructure), nameof(MyGamePruningStructure.MoveEntity))]
        [EnsureCode("1c000d65")]
        private static void MoveEntityPrefix(MyEntity entity)
        {
            if (!(entity is MyCharacter))
                MovedEntities.Enqueue(entity);
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MyGamePruningStructure), nameof(MyGamePruningStructure.AddEntity))]
        [EnsureCode("b93198f8")]
        private static void AddEntityPrefix(MyEntity entity)
        {
            if (!(entity is MyCharacter))
                MovedEntities.Enqueue(entity);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MyCubeGrid), "NotifyBlockAdded")]
        [EnsureCode("2c18b95e")]
        private static void NotifyBlockAddedPostfix(MySlimBlock block)
        {
            block.GetWorldBoundingBox(out var box);
            ChangedBoxes.Enqueue(box);
        }
    }
}

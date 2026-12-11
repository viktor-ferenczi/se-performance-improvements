using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using ParallelTasks;
using Sandbox.Engine.Voxels;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using VRage.Game.Voxels;
using VRage.Voxels;
using VRageMath;

namespace Shared.Patches
{
    // Ore deposit queries that read only the cells within the detection sphere (SE-1607)
    //
    // Vanilla MyOreDepositGroup.UpdateDeposits reads the whole bounding box of the sphere in four
    // overlapping quarters, about twice the cells of the sphere, and each cell costs one or two
    // voxel storage reads. Start here instead records the sphere for the query, and
    // ProcessCellInSphere, called from MyDepositQuery.DoWork in place of ProcessCell by
    // MyOreDepositGroupPatch, skips the cells outside it.
    public static class OreQuery
    {
        // Detection sphere in storage voxels
        public readonly struct Sphere
        {
            public readonly double X;
            public readonly double Y;
            public readonly double Z;
            public readonly double Radius;

            public Sphere(Vector3D center, double radius)
            {
                X = center.X;
                Y = center.Y;
                Z = center.Z;
                Radius = radius;
            }
        }

        // The sphere of every query started here, with the completion callback it was started
        // with. Queries come from a pool and vanilla code may reuse one of them, so an entry
        // counts only while the query still has that callback, and it is removed when the query
        // completes.
        private static readonly ConcurrentDictionary<
            MyDepositQuery,
            (Sphere sphere, Action<List<MyEntityOreDeposit>, List<Vector3I>> callback)
        > Spheres =
            new ConcurrentDictionary<
                MyDepositQuery,
                (Sphere, Action<List<MyEntityOreDeposit>, List<Vector3I>>)
            >();

        // The detection sphere in the voxel map's storage voxels and the cells of its bounding box,
        // clamped to the storage. Vanilla places the box with PositionLeftBottomCorner along the
        // world axes, which misses the rock around the detector on a rotated asteroid, and every
        // procedural asteroid has a random rotation. This applies the voxel map's rotation, the
        // same one MyDepositQuery uses for the positions of the ores it finds. Without rotation
        // (planets) the box is the same as vanilla's.
        public static void Cells(
            MyVoxelBase voxelMap,
            ref BoundingSphereD worldSphere,
            out Sphere sphere,
            out Vector3I minCell,
            out Vector3I maxCell
        )
        {
            var center =
                Vector3D.Transform(
                    worldSphere.Center,
                    voxelMap.PositionComp.WorldMatrixNormalizedInv
                )
                + voxelMap.SizeInMetresHalf
                + voxelMap.StorageMin;
            sphere = new Sphere(center, worldSphere.Radius);

            var min = Vector3I.Floor(center - worldSphere.Radius);
            var max = Vector3I.Floor(center + worldSphere.Radius);
            voxelMap.Storage.ClampVoxelCoord(ref min);
            voxelMap.Storage.ClampVoxelCoord(ref max);
            minCell = min >> 5;
            maxCell = max >> 5;
        }

        // Starts the query of the cells of the sphere in up to four jobs, the X and Y halves of
        // the box. Returns the number of jobs started, each calls the callback once on the main
        // thread.
        public static int StartQuarters(
            MyVoxelBase voxelMap,
            Sphere sphere,
            Vector3I minCell,
            Vector3I maxCell,
            long detectorId,
            Action<List<MyEntityOreDeposit>, List<Vector3I>> callback
        )
        {
            var middleX = OreQueryCells.Middle(minCell.X, maxCell.X);
            var middleY = OreQueryCells.Middle(minCell.Y, maxCell.Y);
            var started = 0;
            for (var i = 0; i < 2; i++)
            {
                var x0 = i == 0 ? minCell.X : middleX;
                var x1 = i == 0 ? middleX - 1 : maxCell.X;
                if (x0 > x1)
                    continue;

                for (var j = 0; j < 2; j++)
                {
                    var y0 = j == 0 ? minCell.Y : middleY;
                    var y1 = j == 0 ? middleY - 1 : maxCell.Y;
                    if (y0 > y1)
                        continue;

                    Start(
                        new Vector3I(x0, y0, minCell.Z),
                        new Vector3I(x1, y1, maxCell.Z),
                        detectorId,
                        voxelMap,
                        callback,
                        sphere
                    );
                    started++;
                }
            }

            return started;
        }

        // MyDepositQuery.Start with the sphere recorded before the job can run
        private static void Start(
            Vector3I min,
            Vector3I max,
            long detectorId,
            MyVoxelBase voxelMap,
            Action<List<MyEntityOreDeposit>, List<Vector3I>> callback,
            Sphere sphere
        )
        {
            MyDepositQuery.m_instancePool.AllocateOrCreate(out var query);
            if (query == null)
                return;

            Action<List<MyEntityOreDeposit>, List<Vector3I>> completion = null;
            completion = (deposits, emptyCells) =>
            {
                // On the main thread, as every Start
                if (Spheres.TryGetValue(query, out var entry) && entry.callback == completion)
                    Spheres.TryRemove(query, out _);
                callback(deposits, emptyCells);
            };

            query.Min = min;
            query.Max = max;
            query.DetectorId = detectorId;
            query.VoxelMap = voxelMap;
            query.CompletionCallback = completion;
            query.m_canceled = false;
            Spheres[query] = (sphere, completion);
            MyOreDetectorSessionComponent.Static.Track(query);
            Parallel.Start(query, query.m_onComplete);
        }

        // Called from MyDepositQuery.DoWork for each cell of the box instead of ProcessCell
        public static void ProcessCellInSphere(
            MyDepositQuery query,
            MyStorageData cache,
            IMyStorage storage,
            Vector3I cell,
            long detectorId
        )
        {
            // A query started by vanilla code has no sphere: read the whole box then
            if (
                Spheres.TryGetValue(query, out var entry)
                && entry.callback == query.CompletionCallback
                && !OreQueryCells.Touches(
                    cell.X,
                    cell.Y,
                    cell.Z,
                    entry.sphere.X,
                    entry.sphere.Y,
                    entry.sphere.Z,
                    entry.sphere.Radius
                )
            )
                return;

            query.ProcessCell(cache, storage, cell, detectorId);
        }
    }
}

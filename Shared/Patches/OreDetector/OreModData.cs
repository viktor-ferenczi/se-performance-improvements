using System;
using System.Collections.Generic;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.ModAPI;
using Shared.Config;
using Shared.Plugin;
using VRageMath;

namespace Shared.Patches
{
    // Ore deposits for mods (SE-2666)
    //
    // The "Ore Detector GPS to Script" mod lists the ores an ore detector found as GPS lines.
    // It reads the voxels of the detector's range itself, on a worker thread. While the game's
    // own ore detector scan (the HUD deposit query of MyOreDetectorComponent) runs for the same
    // detector, this gives the mod that scan's deposits, so the voxels are read only once.
    //
    // The game runs that scan only where a local player controls the detector's grid, or
    // reaches it through antennas: in an offline or hosted game while the host sits in that grid,
    // never on a dedicated server. Used only with FixOreDetector on, because the vanilla scan
    // reads a misplaced box on rotated asteroids, and only its range fix matches the mod's cells.
    //
    // The mod and the plugin meet through the mod API's message handlers, which are
    // process-wide, with delegates of whitelisted types only. The mod sends a setter on RequestId,
    // the plugin answers with its query function, and also sends that function on ApiId when it
    // registers, in case the mod asked before. A query that returns false is not served, and the
    // mod scans by itself then.
    public static class OreModData
    {
        public const long RequestId = 266616070001L;
        public const long ApiId = 266616070002L;

        // The query function: (detector entity id, ore callback, done callback) -> whether it
        // was served. The ore callback gets the voxel map's entity id, the 32 m cell (storage
        // cell coordinates), the voxel material's index, its mined ore and the ore's world
        // position, once per ore and cell. The done callback follows the last ore. Both run on
        // the main thread.
        private static IPluginConfig Config => Common.Config;

        private static bool registered;

        private static readonly Func<
            long,
            Action<long, int, int, int, int, string, Vector3D>,
            Action,
            bool
        > Api = Query;

        // Counters for the tests: queries answered from the game's own scan, queries refused
        public static long FromScan { get; private set; }
        public static long Refused { get; private set; }

        // Called on every update
        public static void Update()
        {
            if (!registered)
            {
                registered = true;
                MyAPIUtilities.Static.RegisterMessageHandler(RequestId, OnRequest);
                MyAPIUtilities.Static.SendModMessage(ApiId, Api);
            }
        }

        private static void OnRequest(object payload)
        {
            if (
                payload
                is Action<
                    Func<long, Action<long, int, int, int, int, string, Vector3D>, Action, bool>
                > setter
            )
                setter(Api);
        }

        private static bool Query(
            long detectorId,
            Action<long, int, int, int, int, string, Vector3D> ore,
            Action done
        )
        {
            if (
                ore == null
                || done == null
                || !(Config.Enabled && Config.FixOreDetector)
                || !(MyEntities.GetEntityById(detectorId) is MyOreDetector block)
                || block.Closed
                || !block.IsWorking
            )
            {
                Refused++;
                return false;
            }

            var component = block.m_oreDetectorComponent;
            var worldSphere = new BoundingSphereD(
                block.PositionComp.GetPosition(),
                component.DetectionRadius
            );
            if (!FromGameScan(component, ref worldSphere, ore))
            {
                Refused++;
                return false;
            }

            FromScan++;
            done();
            return true;
        }

        // Reports the deposits of the game's own scan, if it runs for this detector
        private static bool FromGameScan(
            MyOreDetectorComponent component,
            ref BoundingSphereD worldSphere,
            Action<long, int, int, int, int, string, Vector3D> ore
        )
        {
            // The game clears the groups every 100 frames while it doesn't scan for this detector
            var groups = component.m_depositGroupsByEntity;
            if (groups.Count == 0)
                return false;

            foreach (var group in groups.Values)
            {
                // Not queried yet, or the first query still running
                if (
                    group.m_lastDetectionMax == new Vector3I(int.MinValue)
                    || (group.m_tasksRunning != 0 && group.Deposits.Count == 0)
                )
                    return false;
            }

            foreach (var group in groups.Values)
            {
                var voxelMap = group.m_voxelMap;
                if (voxelMap == null || voxelMap.Closed || voxelMap.Storage == null)
                    continue;

                OreQuery.Cells(voxelMap, ref worldSphere, out var sphere, out _, out _);
                Report(voxelMap, sphere, group.Deposits, ore);
            }

            return true;
        }

        // Each ore of the deposits whose cell is within the sphere, the cells the mod's own scan
        // reads
        private static void Report(
            MyVoxelBase voxelMap,
            OreQuery.Sphere sphere,
            ICollection<MyEntityOreDeposit> deposits,
            Action<long, int, int, int, int, string, Vector3D> ore
        )
        {
            foreach (var deposit in deposits)
            {
                var cell = deposit.CellCoord;
                if (
                    !OreQueryCells.Touches(
                        cell.X,
                        cell.Y,
                        cell.Z,
                        sphere.X,
                        sphere.Y,
                        sphere.Z,
                        sphere.Radius
                    )
                )
                    continue;

                foreach (var data in deposit.Materials)
                {
                    data.ComputeWorldPosition(voxelMap, out var position);
                    ore(
                        voxelMap.EntityId,
                        cell.X,
                        cell.Y,
                        cell.Z,
                        data.Material.Index,
                        data.Material.MinedOre,
                        position
                    );
                }
            }
        }
    }
}

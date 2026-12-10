using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using SpaceEngineers.Game.Entities.Blocks;
using SpaceEngineers.Game.ModAPI.Ingame;
using VRage;
using VRage.Game;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using VRageMath;

namespace GearProbe;

// Lock events with a known outcome, part of the scenario. Each of Pairs ships with a landing
// gear is copied to an empty place, left there until it sleeps, then a static armor cube appears
// across its gear's lock box: the gear has to become ReadyToLock (auto-lock off) or Locked
// (auto-lock on, every second ship) within the same update as without the fix. Later the gears
// are unlocked and the cubes removed. Entity ids are fixed, so the traces of two runs compare.
public static class LockScenario
{
    private const int Pairs = 10;
    private const long FirstId = 0x7E57_0000_0000;

    private static readonly List<MyCubeGrid> Cubes = new();

    public static void Spawn(List<MyLandingGear> gears, System.Action<string, long> action)
    {
        var sources = gears
            .Where(g =>
                g.CubeGrid.Physics != null && !g.CubeGrid.IsStatic && g.CubeGrid.BlocksCount < 300
            )
            .GroupBy(g => g.CubeGrid)
            .Select(group => group.First())
            .Take(Pairs)
            .ToList();

        var id = FirstId;
        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            var grid = source.CubeGrid;
            var ob = (MyObjectBuilder_CubeGrid)grid.GetObjectBuilder(true);
            ob.EntityId = id++;
            ob.DisplayName = $"GearProbe ship {i}";
            ob.LinearVelocity = Vector3.Zero;
            ob.AngularVelocity = Vector3.Zero;
            long gearId = 0;
            foreach (var block in ob.CubeBlocks)
            {
                var old = block.EntityId;
                block.EntityId = id++;
                if (old == source.EntityId)
                    gearId = block.EntityId;
                if (block is MyObjectBuilder_LandingGear gear)
                {
                    gear.IsLocked = false;
                    gear.AttachedEntityId = null;
                    gear.LockMode = LandingGearMode.Unlocked;
                    gear.AutoLock = i % 2 == 0;
                }
            }

            var matrix = grid.WorldMatrix;
            // Inside the smallest world size the game offers (20 km), away from the usual center
            var origin = new Vector3D(-6000 + i * 400, -6000, -6000);
            ob.PositionAndOrientation = new MyPositionAndOrientation(
                origin,
                matrix.Forward,
                matrix.Up
            );
            MyEntities.CreateFromObjectBuilderAndAdd(ob, false);
            action("spawn", gearId);
        }
    }

    // Finds the copied gears, by their fixed ids
    private static IEnumerable<MyLandingGear> Copies()
    {
        for (var id = FirstId; id < FirstId + Pairs * 1000; id++)
        {
            if (
                MyEntities.TryGetEntityById(id, out var entity)
                && entity is MyLandingGear gear
                && gear.CubeGrid.DisplayName?.StartsWith("GearProbe ship") == true
            )
                yield return gear;
        }
    }

    public static void Paste(System.Action<string, long> action)
    {
        var id = FirstId + 900_000;
        foreach (var gear in Copies().GroupBy(g => g.CubeGrid).Select(group => group.First()))
        {
            gear.GetBoxFromMatrix(
                gear.LockPositions[0],
                out var halfExtents,
                out var position,
                out var orientation
            );
            halfExtents *= new Vector3(2f, 1f, 2f);
            orientation.Normalize();
            var axes = MatrixD.CreateFromQuaternion(orientation);
            Vector3D normal = axes.Up;
            if (Vector3D.Dot(normal, position - gear.CubeGrid.PositionComp.WorldAABB.Center) < 0)
                normal = -normal;

            // A 2.5 m cube with a face at the middle of the lock box, clear of the ship's hull
            var center = position + normal * 1.24;
            var ob = MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_CubeGrid>();
            ob.EntityId = id++;
            ob.DisplayName = "GearProbe cube";
            ob.GridSizeEnum = MyCubeSize.Large;
            ob.IsStatic = true;
            ob.PersistentFlags =
                MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.Enabled;
            ob.PositionAndOrientation = new MyPositionAndOrientation(center, axes.Forward, normal);
            var block = MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_CubeBlock>(
                "LargeBlockArmorBlock"
            );
            block.EntityId = id++;
            block.Min = new SerializableVector3I(0, 0, 0);
            ob.CubeBlocks.Add(block);
            if (MyEntities.CreateFromObjectBuilderAndAdd(ob, false) is MyCubeGrid cube)
                Cubes.Add(cube);
            action("paste", gear.EntityId);
            var found = Probe.FindLockTarget(gear, out _);
            Probe.Log(
                $"paste at gear {gear.EntityId}, auto-lock {gear.AutoLock}, in its lock box: {found}"
            );
        }
    }

    public static void Release(System.Action<string, long> action)
    {
        foreach (var gear in Copies())
        {
            if (gear.LockMode == LandingGearMode.Locked)
                gear.RequestLock(false);
            action("release", gear.EntityId);
        }

        foreach (var cube in Cubes)
            cube.Close();
        Cubes.Clear();
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.ModAPI;
using VRage;
using VRage.Game;
using VRage.Game.ObjectBuilders.Components;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using VRageMath;

namespace StuckProbe;

// Heads mode (SE-3459): STUCK_HEADS=<count> builds that many small grid ships with a rotor, or a
// rotor on the end of an arm that is on a rotor itself, and puts the head of the last one inside
// a station of armor layers, turned at random, in a no-damage safe zone. With
// STUCK_VOXEL=asteroid the ship is put with its center below the surface of an asteroid instead.
// STUCK_HEADS_SEED picks other layouts. The world needs no ship or station. After
// STUCK_SECONDS probe.log gets a line per ship with the longest its rotors were stretched and the
// update in which a head came off, then HEADS PASS or HEADS FAIL: no head may come off once the
// plugin can have begun to move the ships. With SeparateStuckGrids and PushGridsOutOfVoxels off
// the game drops some on its own.
public static class Heads
{
    private sealed class Rotor
    {
        public MyMotorStator Stator;
        public double Longest;
        public int LostAt = -1;
    }

    private sealed class Ship
    {
        public string Layout;
        public MyCubeGrid Grid;
        public MyCubeGrid Head;
        public Vector3D Target;
        public Vector3D From;
        public readonly List<Rotor> Rotors = new List<Rotor>();
    }

    private static readonly Random Random = new Random(
        int.Parse(Environment.GetEnvironmentVariable("STUCK_HEADS_SEED") ?? "1")
    );
    private static readonly List<Ship> Ships = new List<Ship>();

    private static int update;

    private const int SettleUpdates = 180;

    // The soonest update in which StuckGridsPatch (StuckTicks) and StuckInVoxelPatch (StuckChecks
    // times CheckTicks, less the wait for the first check) move a grid
    private const int MovesFromGrid = 60;
    private const int MovesFromVoxel = 20;

    // Called after each simulated update. Returns true once the report is written.
    public static bool Update(int count, bool asteroid, double warmup, double seconds)
    {
        update++;
        var start = (int)(warmup * 60);
        if (update == start)
        {
            for (var i = 0; i < count; i++)
                Ships.Add(Build(new Vector3D(i % 10 * 1500, 100000, i / 10 * 1500), asteroid));
        }

        if (update == start + SettleUpdates)
        {
            foreach (var ship in Ships)
                Place(ship, asteroid);
        }

        if (update <= start + SettleUpdates)
            return false;

        foreach (var ship in Ships)
        foreach (var rotor in ship.Rotors)
        {
            if (rotor.LostAt >= 0)
                continue;

            if (rotor.Stator.TopBlock == null)
                rotor.LostAt = update - start - SettleUpdates;
            else if (rotor.Stator.Constraint != null)
            {
                rotor.Stator.Constraint.GetPivotsInWorld(out var a, out var b);
                rotor.Longest = Math.Max(rotor.Longest, (a - b).Length());
            }
        }

        if (update < start + SettleUpdates + seconds * 60)
            return false;

        Report(asteroid ? MovesFromVoxel : MovesFromGrid);
        return true;
    }

    private static void Report(int moves)
    {
        foreach (var ship in Ships)
        {
            var rotors = string.Join(
                ", ",
                ship.Rotors.Select(r =>
                    r.LostAt >= 0
                        ? $"LOST in update {r.LostAt}"
                        : $"kept, stretched {r.Longest:F2} m at most"
                )
            );
            var moved = Vector3D.Distance(ship.Grid.PositionComp.GetPosition(), ship.From);
            Probe.Log($"HEAD {ship.Layout}: {rotors}; the ship moved {moved:F1} m");
        }

        // The game itself drops heads of stuck ships. What it drops before the plugin starts to
        // move the ships doesn't count against the plugin.
        var early = Ships.Count(ship => ship.Rotors.Any(r => r.LostAt >= 0 && r.LostAt < moves));
        var lost = Ships.Count(ship => ship.Rotors.Any(r => r.LostAt >= moves));
        Probe.Log(
            $"HEADS {(lost == 0 ? "PASS" : "FAIL")}: {lost} of {Ships.Count} ships lost a head, {early} lost one before the plugin moves them"
        );
    }

    private static Ship Build(Vector3D at, bool asteroid)
    {
        int layers = Pick(3, 10, 16),
            every = Pick(1, 2, 3, 4),
            size = Pick(7, 11, 15),
            arm = Pick(0, 6, 12),
            tip = Pick(2, 4, 8);
        var ship = new Ship();
        if (asteroid)
        {
            var name = $"SE3459Asteroid{Ships.Count}";
            var voxel = (MyVoxelBase)
                MyAPIGateway.Session.VoxelMaps.CreateVoxelMapFromStorageName(
                    name,
                    "Asteroid256-001",
                    at
                );
            var center = voxel.PositionComp.WorldAABB.Center;
            var line = new LineD(center + Vector3D.Up * 1000, center);
            voxel.GetIntersectionWithLine(ref line, out Vector3D? hit);
            ship.Target = hit ?? center;
            ship.Target.Y -= Random.NextDouble() * size * 0.25;
            ship.Layout = $"{size} blocks wide, arm {arm}, tip {tip}";
        }
        else
        {
            var station = Grid(at, MyCubeSize.Large, MatrixD.Identity);
            station.IsStatic = true;
            for (var y = 0; y < layers; y++)
            for (var x = -7; x <= 7; x++)
            for (var z = -7; z <= 7; z++)
            {
                if (y % every == 0 || Math.Abs(x) == 7)
                    Add<MyObjectBuilder_CubeBlock>(station, "LargeHeavyBlockArmorBlock", x, -y, z);
            }

            Spawn(station);
            ship.Target =
                at + new Vector3D(Between(-12, 12), 1.25 - Between(0.5, 20), Between(-12, 12));
            ship.Layout =
                $"{size} blocks wide, arm {arm}, tip {tip}, {layers} layers, 1 of {every} filled, {at.Y + 1.25 - ship.Target.Y:F1} m deep";
        }

        SpawnSafeZone(ship.Target);

        var turn = MatrixD.CreateFromQuaternion(
            Quaternion.Normalize(
                new Quaternion(
                    (float)Between(-0.5, 0.5),
                    (float)Between(-0.5, 0.5),
                    (float)Between(-0.5, 0.5),
                    (float)Between(-0.5, 0.5)
                )
            )
        );
        var builder = Grid(ship.Target + Vector3D.Up * 300, MyCubeSize.Small, turn);
        var half = size / 2;
        for (var x = -half; x <= half; x++)
        for (var y = 0; y < half; y++)
        for (var z = -half; z <= half; z++)
            Add<MyObjectBuilder_CubeBlock>(builder, "SmallHeavyBlockArmorBlock", x, y, z);
        Add<MyObjectBuilder_MotorStator>(builder, "SmallStator", 0, -2, 0).BlockOrientation =
            new SerializableBlockOrientation(
                Base6Directions.Direction.Forward,
                Base6Directions.Direction.Down
            );
        ship.Grid = Spawn(builder);

        var stator = ship.Grid.GetFatBlocks().OfType<MyMotorStator>().First();
        ship.Rotors.Add(new Rotor { Stator = stator });
        if (arm > 0)
        {
            stator = AddTop(stator, arm, true).GetFatBlocks().OfType<MyMotorStator>().First();
            ship.Rotors.Add(new Rotor { Stator = stator });
        }

        ship.Head = AddTop(stator, tip, false);
        return ship;
    }

    // The station holds the head, the asteroid the ship
    private static void Place(Ship ship, bool asteroid)
    {
        var inside = asteroid ? ship.Grid : ship.Head;
        var world = ship.Grid.WorldMatrix;
        world.Translation += ship.Target - inside.PositionComp.WorldAABB.Center;
        ship.Grid.Teleport(world);
        Probe.Stop(ship.Grid);
        ship.From = ship.Grid.PositionComp.GetPosition();
    }

    private static MyCubeGrid AddTop(MyMotorStator stator, int length, bool withStator)
    {
        stator.CreateTopPartAndAttach(
            0,
            MyMechanicalConnectionBlockBase.MyTopBlockSize.Normal,
            true
        );
        var top = stator.TopGrid;
        var away = Vector3I.Round(
            Vector3D.TransformNormal(stator.WorldMatrix.Up, MatrixD.Transpose(top.WorldMatrix))
        );
        var from = stator.TopBlock.Position;
        for (var i = 1; i <= length; i++)
            top.AddBlock(
                Block<MyObjectBuilder_CubeBlock>("SmallBlockArmorBlock", from + away * i),
                false
            );

        if (withStator)
        {
            Vector3I near = from + away * (length + 1),
                far = near + away;
            var next = Block<MyObjectBuilder_MotorStator>("SmallStator", Vector3I.Min(near, far));
            var up = Base6Directions.GetDirection(away);
            next.BlockOrientation = new SerializableBlockOrientation(
                Base6Directions.GetPerpendicular(up),
                up
            );
            top.AddBlock(next, false);
        }

        return top;
    }

    private static void SpawnSafeZone(Vector3D at) =>
        MyEntities.CreateFromObjectBuilderAndAdd(
            new MyObjectBuilder_SafeZone
            {
                PositionAndOrientation = new MyPositionAndOrientation(
                    MatrixD.CreateTranslation(at)
                ),
                Radius = 400,
                PersistentFlags = MyPersistentEntityFlags2.InScene,
                Shape = MySafeZoneShape.Sphere,
                AccessTypePlayers = MySafeZoneAccess.Blacklist,
                AccessTypeFactions = MySafeZoneAccess.Blacklist,
                AccessTypeGrids = MySafeZoneAccess.Blacklist,
                AccessTypeFloatingObjects = MySafeZoneAccess.Blacklist,
                AllowedActions = MySafeZoneAction.All & ~MySafeZoneAction.Damage,
                Enabled = true,
            },
            false
        );

    private static MyObjectBuilder_CubeGrid Grid(Vector3D at, MyCubeSize size, MatrixD turn)
    {
        turn.Translation = at;
        return new MyObjectBuilder_CubeGrid
        {
            GridSizeEnum = size,
            CreatePhysics = true,
            PersistentFlags =
                MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows,
            PositionAndOrientation = new MyPositionAndOrientation(turn),
        };
    }

    private static T Block<T>(string subtype, Vector3I at)
        where T : MyObjectBuilder_CubeBlock, new() => new T { SubtypeName = subtype, Min = at };

    private static T Add<T>(MyObjectBuilder_CubeGrid grid, string subtype, int x, int y, int z)
        where T : MyObjectBuilder_CubeBlock, new()
    {
        var block = Block<T>(subtype, new Vector3I(x, y, z));
        grid.CubeBlocks.Add(block);
        return block;
    }

    private static MyCubeGrid Spawn(MyObjectBuilder_CubeGrid grid) =>
        (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(grid, false);

    private static int Pick(params int[] values) => values[Random.Next(values.Length)];

    private static double Between(double low, double high) =>
        low + Random.NextDouble() * (high - low);
}

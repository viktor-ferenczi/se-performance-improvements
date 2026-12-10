using System.Collections.Generic;
using System.IO;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRageMath;

namespace FlameProbe;

// Thruster flames with targets at known places, part of the regression rig. Every case is a
// static grid with a battery and a small ion thruster, far from the world's ships and from each
// other, with one target in or near its flame:
//   own        an armor block of the thruster's own grid, n cells in front of the nozzle
//   armor      an armor cube of another static grid, d meters in front of the flame's start;
//              armor-tip is where the flame's random length ends, so its hits vary between runs
//   container  a small cargo container of another static grid
//   character  an NPC character (no jetpack, floats in place)
//   none       nothing, the control
// Floating objects are left out: they drift off the flame's axis and the game removes them
// within a few seconds. To the fix they are like characters, entities other than grids.
// The thruster fires (override 100%) or idles (its flame still damages what touches the
// nozzle). Entity ids are fixed, so two runs' traces compare: damage.tsv lists every hit,
// targets.tsv the health of every target every 600 frames.
public static class FlameScenario
{
    private const long FirstId = 0x7E57_2603_0000;
    private const int SpawnFrame = 30;

    private static readonly (string kind, double distance, bool firing)[] Cases =
    {
        ("none", 0, true),
        ("none", 0, false),
        ("own", 1, true),
        ("own", 2, true),
        ("own", 4, true),
        ("own", 1, false),
        ("armor", 0.5, true),
        ("armor", 3, true),
        ("armor-tip", 6, true),
        ("armor", 12, true),
        ("armor", 0.5, false),
        ("armor", 3, false),
        ("container", 2, true),
        ("container", 8, true),
        ("character", 1, true),
        ("character", 4, true),
        ("character", 10, true),
        ("character", 1, false),
    };

    private static Vector3I flameCell;
    private static Vector3I flameStep;
    private static readonly List<(int index, MyEntity entity)> Targets = new();
    private static readonly List<MyThrust> Thrusters = new();

    public static void Update(int frame)
    {
        if (frame == SpawnFrame)
            Calibrate();
        else if (frame == SpawnFrame + 2)
            Spawn();
        else if (frame == SpawnFrame + 600)
            Report("thrusters");
        if (frame > SpawnFrame && frame % 600 == 0)
            WriteTargets(frame);
    }

    // A thruster alone, to learn which way its flame points in grid cells
    private static MyCubeGrid calibration;

    private static void Calibrate()
    {
        calibration = Rig(FirstId - 1000, new Vector3D(-6000, 6000, -7000), null, 0);
    }

    private static void Spawn()
    {
        var thrust = calibration.GetFatBlocks<MyThrust>().First();
        var flame = thrust.Flames.First(f => f.HasDamage);
        var matrix = thrust.WorldMatrix;
        var start = Vector3D.Transform(flame.Position, matrix);
        var direction = Vector3D.TransformNormal(flame.Direction, matrix);
        var local = Vector3D.TransformNormal(direction, MatrixD.Invert(calibration.WorldMatrix));
        flameStep = Vector3I.Round(local);
        // The cell of the nozzle: the thruster is longer than one cell
        flameCell = calibration.WorldToGridInteger(start);
        Probe.Log(
            $"calibration: flame at {start - calibration.WorldMatrix.Translation} going {local} (cells {flameStep}), radius {flame.Radius}, thruster size {thrust.BlockDefinition.Size}"
        );
        calibration.Close();

        for (var i = 0; i < Cases.Length; i++)
        {
            var (kind, distance, firing) = Cases[i];
            var id = FirstId + i * 1000;
            var origin = new Vector3D(-6000 + i * 200, 6000, -6000);
            var grid = Rig(id, origin, kind == "own" ? (int)distance : null, firing ? 1f : 0f);
            var t = grid.GetFatBlocks<MyThrust>().First();
            Thrusters.Add(t);
            var f = t.Flames.First(x => x.HasDamage);
            var tm = t.WorldMatrix;
            var at = Vector3D.Transform(f.Position, tm);
            var dir = Vector3D.TransformNormal(f.Direction, tm);
            var target = at + dir * distance;
            MyEntity entity = kind switch
            {
                "own" => grid,
                "armor" or "armor-tip" => Cube(id + 500, target, dir, "LargeBlockArmorBlock"),
                "container" => Cube(id + 500, target, dir, "LargeBlockSmallContainer"),
                "character" => Character(target),
                _ => null,
            };
            if (entity != null)
                Targets.Add((i, entity));
            File.AppendAllText(
                Path.Combine(Probe.OutDir, "cases.tsv"),
                $"{i}\t{kind}\t{distance}\t{(firing ? "firing" : "idle")}\t{t.EntityId}\n"
            );
        }
        Probe.Log($"scenario: {Cases.Length} cases spawned");
    }

    // A static grid: a battery and a small ion thruster, with an own armor block ownCells
    // cells in front of the nozzle if asked
    private static MyCubeGrid Rig(long id, Vector3D origin, int? ownCells, float overridePercent)
    {
        var ob = MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_CubeGrid>();
        ob.EntityId = id;
        ob.DisplayName = $"FlameProbe rig {id:X}";
        ob.GridSizeEnum = MyCubeSize.Large;
        ob.IsStatic = true;
        ob.PersistentFlags = MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.Enabled;
        ob.PositionAndOrientation = new MyPositionAndOrientation(
            origin,
            Vector3.Forward,
            Vector3.Up
        );

        var battery = MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_BatteryBlock>(
            "LargeBlockBatteryBlock"
        );
        battery.EntityId = id + 1;
        battery.Min = new SerializableVector3I(0, 3, 0);
        battery.CurrentStoredPower = 3f;
        battery.MaxStoredPower = 3f;
        battery.Enabled = true;
        ob.CubeBlocks.Add(battery);

        // Armor from the battery to the thruster, so the two are connected
        for (var y = 1; y < 3; y++)
            ob.CubeBlocks.Add(Armor(id + 10 + y, new Vector3I(0, y, 0)));

        var thrust = MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_Thrust>(
            "LargeBlockSmallThrust"
        );
        thrust.EntityId = id + 2;
        thrust.Min = new SerializableVector3I(0, 0, 0);
        thrust.Enabled = true;
        thrust.ThrustOverride = overridePercent;
        ob.CubeBlocks.Add(thrust);

        if (ownCells is int n)
        {
            var cell = flameCell + flameStep * n;
            ob.CubeBlocks.Add(Armor(id + 20, cell));
            // Its connection to the rig, kept out of the flame
            var side = flameStep.X != 0 ? new Vector3I(0, 0, 1) : new Vector3I(1, 0, 0);
            for (var k = 0; k <= n; k++)
            {
                if (k > 0 && k < n)
                    ob.CubeBlocks.Add(Armor(id + 30 + k, flameCell + flameStep * k + side));
            }
            ob.CubeBlocks.Add(Armor(id + 29, flameCell + side));
            ob.CubeBlocks.Add(Armor(id + 28, cell + side));
        }

        var grid = (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(ob, false);
        var t = grid.GetFatBlocks<MyThrust>().First();
        // The override has to go through the terminal property to take effect
        ((Sandbox.ModAPI.Ingame.IMyThrust)t).ThrustOverridePercentage = overridePercent;
        return grid;
    }

    private static MyObjectBuilder_CubeBlock Armor(long id, Vector3I cell)
    {
        var block = MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_CubeBlock>(
            "LargeBlockArmorBlock"
        );
        block.EntityId = id;
        block.Min = cell;
        return block;
    }

    // A one-block static grid whose near face is at the given point
    private static MyCubeGrid Cube(long id, Vector3D face, Vector3D direction, string subtype)
    {
        var ob = MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_CubeGrid>();
        ob.EntityId = id;
        ob.DisplayName = $"FlameProbe target {id:X}";
        ob.GridSizeEnum = MyCubeSize.Large;
        ob.IsStatic = true;
        ob.PersistentFlags = MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.Enabled;
        var up = Vector3D.CalculatePerpendicularVector(direction);
        ob.PositionAndOrientation = new MyPositionAndOrientation(
            face + direction * 1.25,
            direction,
            up
        );
        var block = MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_CubeBlock>(subtype);
        block.EntityId = id + 1;
        block.Min = new SerializableVector3I(0, 0, 0);
        ob.CubeBlocks.Add(block);
        return (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(ob, false);
    }

    private static MyEntity Character(Vector3D position)
    {
        var identity = MySession.Static.Players.CreateNewIdentity("FlameProbe target");
        var matrix = MatrixD.CreateWorld(position - Vector3D.Up * 0.9, Vector3.Forward, Vector3.Up);
        return MyCharacter.CreateCharacter(
            matrix,
            Vector3.Zero,
            "FlameProbe target",
            "Default_Astronaut",
            null,
            null,
            findNearPos: false,
            useInventory: false,
            identityId: identity.IdentityId,
            addDefaultItems: false
        );
    }

    private static void Report(string what)
    {
        foreach (var (thrust, i) in Thrusters.Select((t, i) => (t, i)))
            Probe.Log(
                $"case {i} {Cases[i].kind} {Cases[i].distance} {(Cases[i].firing ? "firing" : "idle")}: working {thrust.IsWorking}, strength {thrust.CurrentStrength:F2}"
            );
    }

    private static void WriteTargets(int frame)
    {
        var lines = new List<string>();
        for (var k = 0; k < Targets.Count; k++)
        {
            var (i, entity) = Targets[k];
            lines.Add($"{frame}\t{i}\t{Cases[i].kind}\t{Cases[i].distance}\t{Health(i, entity)}");
        }
        File.AppendAllLines(Path.Combine(Probe.OutDir, "targets.tsv"), lines);
    }

    private static string Health(int index, MyEntity entity)
    {
        switch (entity)
        {
            case MyCharacter character:
                return $"{(character.IsDead ? 0 : character.StatComp?.Health?.Value ?? -1):F2}";
            case MyCubeGrid grid:
                var blocks = grid.GetBlocks()
                    .Where(b =>
                        b.FatBlock is not MyThrust
                        && b.FatBlock is not Sandbox.Game.Entities.MyBatteryBlock
                    )
                    .OrderBy(b => b.Position.X)
                    .ThenBy(b => b.Position.Y)
                    .ThenBy(b => b.Position.Z);
                return string.Join(
                        " ",
                        blocks.Select(b =>
                            $"{b.Position.X},{b.Position.Y},{b.Position.Z}={b.Integrity:F1}"
                        )
                    ) + (grid.MarkedForClose ? " closed" : "");
            default:
                return "?";
        }
    }
}

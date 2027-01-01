using System.Collections;
using System.Linq;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Physics;
using Sandbox.Engine.Voxels;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRageMath;

namespace SplitProbe;

public partial class Plugin
{
    static MyCubeGrid Spawn(int i, Vector3D position)
    {
        var grid = MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_CubeGrid>();
        grid.DisplayName = "Split " + i;
        grid.GridSizeEnum = MyCubeSize.Large;
        grid.IsStatic = false;
        grid.PersistentFlags = MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.Enabled;
        grid.PositionAndOrientation = new MyPositionAndOrientation(
            position,
            Vector3.Forward,
            Vector3.Up
        );
        var battery = MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_BatteryBlock>(
            "LargeBlockBatteryBlock"
        );
        battery.CurrentStoredPower = 3;
        battery.MaxStoredPower = 3;
        battery.Enabled = true;
        grid.CubeBlocks.Add(battery);
        if (i == 0)
        {
            var motor =
                MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_MotorAdvancedStator>(
                    "LargeAdvancedStator"
                );
            motor.Min = new SerializableVector3I(0, 1, 0);
            motor.Enabled = true;
            grid.CubeBlocks.Add(motor);
        }
        return (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(grid, false);
    }

    static IEnumerable World()
    {
        var grids = Enumerable
            .Range(0, 5)
            .Select(i => Spawn(i, new Vector3D(475 * i, i % 2 == 0 ? 0 : 1600, 0)))
            .ToArray();
        for (int i = 0; i < 30; i++)
            yield return null;
        var motor = grids[0].GetFatBlocks().OfType<MyMotorStator>().Single();
        if (motor.TopGrid == null)
            AccessTools
                .Method(typeof(MyMechanicalConnectionBlockBase), "RecreateTop")
                .Invoke(
                    motor,
                    new object[]
                    {
                        null,
                        MyMechanicalConnectionBlockBase.MyTopBlockSize.Normal,
                        true,
                    }
                );
        for (int i = 0; i < 30; i++)
            yield return null;
        ((Sandbox.ModAPI.IMyMotorStator)motor).TargetVelocityRPM = 10;
        ((Sandbox.ModAPI.IMyMotorStator)motor).Enabled = true;
        var head = motor.TopGrid;
        Check(head != null, "missing head");
        bool Together(MyCubeGrid a, MyCubeGrid b) => a.Physics.HavokWorld == b.Physics.HavokWorld;
        void VerifyRotor()
        {
            Check(
                motor.TopGrid == head
                    && motor.Constraint is { InWorld: true }
                    && head.Physics.IsInWorld
                    && Together(grids[0], head),
                "rotor"
            );
            Check(
                grids.All(g => g.Physics.IsInWorld && g.Physics.HavokWorld != null),
                "inactive grid"
            );
        }
        VerifyRotor();
        var groups = MyCubeGridGroups.Static.Physical;
        const long link = -42;
        groups.CreateLink(link, grids[0], grids[1]);
        try
        {
            MyPhysics.Clusters.ReorderClusters(All);
            VerifyRotor();
            Check(Together(grids[0], grids[1]), "split physical link");
        }
        finally
        {
            groups.BreakLink(link, grids[0], grids[1]);
        }
        MyPhysics.Clusters.ReorderClusters(All);
        VerifyRotor();
        Check(Together(grids[0], grids[1]) != Enabled, "unexpected world count");
        Log($"linked grids together, rotor attached, split after unlink={Enabled}");
        foreach (var grid in grids)
        {
            var position = grid.PositionComp.GetPosition();
            var hit = MyPhysics.CastRay(position + Vector3D.Up * 10, position - Vector3D.Up * 10);
            Check(
                hit.HasValue && Vector3D.Distance(position, hit.Value.Position) < 8,
                "ray missed grid"
            );
        }
        var moving = grids[1];
        moving.Physics.LinearVelocity = new Vector3(0, -95, 0);
        for (int i = 0; i < 850 && moving.PositionComp.GetPosition().Y > 400; i++)
        {
            yield return null;
            VerifyRotor();
        }
        var y = moving.PositionComp.GetPosition().Y;
        Check(y <= 400 && Together(grids[0], moving), $"crossing y={y}");
        Log($"crossing rejoined, y={y:F1} m, rotor attached");
    }

    static IEnumerable Terrain()
    {
        var maps = Sandbox.ModAPI.MyAPIGateway.Session.VoxelMaps;
        var moon = (MyPlanet)maps.SpawnPlanet("Moon", 19000, 770, new Vector3D(90000, 0, 0));
        for (int i = 0; i < 30; i++)
            yield return null;
        var surface = moon.GetClosestSurfacePointGlobal(
            moon.PositionComp.WorldAABB.Center + Vector3D.Up * 15000
        );
        var ground = Spawn(10, surface + Vector3D.Up * 3);
        for (int i = 0; i < 300; i++)
            yield return null;
        var start = ground.PositionComp.GetPosition();
        Check(Vector3D.Distance(start, surface) < 8, "landing");
        // A row of ships above the collision tile blocks X. Y has room between them.
        var ships = Enumerable
            .Range(-4, 9)
            .Select(i => Spawn(20 + i, start + new Vector3D(i * 800, 3000, 0)))
            .ToArray();
        for (int i = 0; i < 15; i++)
            yield return null;
        var region = new BoundingBoxD(start - 5000, start + 5000);
        MyPhysics.Clusters.ReorderClusters(region);
        var separated = ships.All(g => g.Physics.HavokWorld != ground.Physics.HavokWorld);
        Check(separated == Enabled, "terrain split=" + separated);
        for (int i = 0; i < 180; i++)
            yield return null;
        var before = ground.PositionComp.GetPosition();
        var drift = Vector3D.Distance(start, before);
        Check(drift < 0.25, "lost terrain support " + drift);
        var sphere = maps.GetSphereVoxelHand();
        sphere.Center = before;
        sphere.Radius = 6;
        MyVoxelGenerator.CutOutShape(moon, (MyShape)sphere);
        for (int i = 0; i < 30; i++)
            yield return null;
        MyPhysics.Clusters.ReorderClusters(region);
        for (int i = 0; i < 240; i++)
            yield return null;
        var drop = Vector3D.Dot(before - ground.PositionComp.GetPosition(), Vector3D.Up);
        Check(moon.ContentChanged && drop > 2, "drop " + drop);
        Log($"terrain split={separated}, drift={drift:F3} m, drop after edit={drop:F2} m");
    }
}

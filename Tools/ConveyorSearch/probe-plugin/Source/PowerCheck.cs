using System.Collections.Generic;
using System.IO;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using Sandbox.Game.GameSystems.Conveyors;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRageMath;

namespace ConveyorProbe;

// Regression check of the reachability cache of FixConveyor (SE-3378), with CONVEYOR_PROBE_POWER=1.
// Two large cargo containers touch each other, so they are connected while the grid has power. The
// check switches the grid's battery and compares MyGridConveyorSystem.Reachable, which the cache
// answers, with a search over the network, which it doesn't. Writes power.log.
internal static class PowerCheck
{
    // Yields the ticks to wait
    public static IEnumerator<int> Run(string dir)
    {
        var battery = (MyObjectBuilder_BatteryBlock)Block(
            "BatteryBlock",
            "LargeBlockBatteryBlock",
            new Vector3I(0, 3, 0)
        );
        battery.CurrentStoredPower = 3;
        battery.Enabled = false;
        battery.ProducerEnabled = true;
        var builder = new MyObjectBuilder_CubeGrid
        {
            GridSizeEnum = MyCubeSize.Large,
            IsStatic = true,
            PersistentFlags = MyPersistentEntityFlags2.Enabled | MyPersistentEntityFlags2.InScene,
            PositionAndOrientation = new MyPositionAndOrientation(
                new Vector3D(0, 5000, 0),
                Vector3.Forward,
                Vector3.Up
            ),
        };
        const string container = "LargeBlockLargeContainer";
        builder.CubeBlocks.Add(Block("CargoContainer", container, Vector3I.Zero));
        builder.CubeBlocks.Add(Block("CargoContainer", container, new Vector3I(3, 0, 0)));
        builder.CubeBlocks.Add(battery);
        var grid = (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(builder, false);
        yield return 300;

        foreach (var on in new[] { false, true, false, true })
        {
            grid.GetFatBlocks().OfType<MyBatteryBlock>().First().Enabled = on;
            yield return 900;
            var ends = grid.GetFatBlocks()
                .OfType<MyCargoContainer>()
                .Select(c => ((IMyConveyorEndpointBlock)c).ConveyorEndpoint)
                .ToArray();
            var found = new List<IMyConveyorEndpoint>();
            MyGridConveyorSystem.FindReachable(ends[0], found);
            var connected = found.Contains(ends[1]);
            var reachable = MyGridConveyorSystem.Reachable(ends[0], ends[1]);
            File.AppendAllText(
                Path.Combine(dir, "power.log"),
                $"{(connected == on && reachable == on ? "PASS" : "FAIL")} battery {(on ? "on" : "off")}: connected {connected}, Reachable {reachable}\n"
            );
        }
        grid.Close();
        File.AppendAllText(Path.Combine(dir, "power.log"), "done\n");
    }

    private static MyObjectBuilder_CubeBlock Block(string type, string subtype, Vector3I min)
    {
        var block = (MyObjectBuilder_CubeBlock)
            MyObjectBuilderSerializer.CreateNewObject(
                MyObjectBuilderType.Parse("MyObjectBuilder_" + type),
                subtype
            );
        block.Min = min;
        return block;
    }
}

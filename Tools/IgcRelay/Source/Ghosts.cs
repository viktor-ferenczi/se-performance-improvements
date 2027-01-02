using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.ModAPI.Ingame;
using VRage.Game.Entity;
using VRageMath;

namespace IgcRelay;

/// <summary>
/// The check on a node of a cluster: this node's drones broadcast while grids of other nodes relay for them.
/// Cluster/ghosts.py drives it with one file per node and reads the counts back. IGC_RELAY=ghostcost leaves
/// the drones alone and turns the fix on while the file "fix" is there.
/// </summary>
public static class Ghosts
{
    static readonly string Folder = Environment.GetEnvironmentVariable("IGC_RELAY_DIR");
    static readonly string Node = Regex
        .Match(Environment.CommandLine, @"(node-\d+)-magnetar")
        .Groups[1]
        .Value;
    static readonly Random random = new();
    static readonly Dictionary<long, Vector3D> homes = new();
    static readonly bool Costing = !Plugin.Checking;
    static Func<MyEntity, bool> isGhost;
    static int commands,
        changes,
        taken,
        left;

    public static bool Step(int frame)
    {
        isGhost ??=
            AccessTools
                .TypeByName("ClusterPlugin.GhostGrids")
                ?.GetMethod("IsGhost", AccessTools.all, null, new[] { typeof(MyEntity) }, null)
                ?.CreateDelegate<Func<MyEntity, bool>>()
            ?? throw new Exception("No cluster plugin");
        if (Costing && frame % 20 == 0)
            Fix.On = File.Exists(Path.Combine(Folder, "fix"));

        left += Check.drones.RemoveAll(d =>
            d.Block.Closed || d.Block.MarkedForClose || isGhost(d.Grid)
        );
        if (frame % 20 == 0)
        {
            Commands();
            Find();
        }
        if (!Costing && frame % 3 == 0 && Check.drones.Count > 0)
            Change(Check.drones[random.Next(Check.drones.Count)]);
        foreach (var drone in Check.drones)
        {
            drone.Drain();
            drone.Igc.SendBroadcastMessage("relay", frame, TransmissionDistance.AntennaRelay);
        }
        if (frame % 60 == 0)
            Report(frame);
        return false;
    }

    // Lines of "x y owner antennas radius", read once each
    static void Commands()
    {
        string path = Path.Combine(Folder, Node + ".spawn");
        if (!File.Exists(path))
            return;
        string[] lines = File.ReadAllLines(path);
        for (; commands < lines.Length; commands++)
        {
            string[] words = lines[commands].Split(' ');
            _ = new Drone(
                "relay " + Node + " " + commands,
                new Vector3D(double.Parse(words[0]), double.Parse(words[1]), 0),
                long.Parse(words[2]),
                antennas: int.Parse(words[3]),
                radius: float.Parse(words[4])
            );
        }
    }

    static void Find()
    {
        foreach (var grid in MyEntities.GetEntities().OfType<MyCubeGrid>())
        {
            if (
                grid.DisplayName?.StartsWith("relay ") != true
                || grid.MarkedForClose
                || isGhost(grid)
                || Check.drones.Any(d => d.Grid == grid)
                || grid.GetFatBlocks<MyProgrammableBlock>().FirstOrDefault() is not { } block
            )
                continue;
            var drone = new Drone(block);
            if (grid.EntityId % 3 == 0)
                drone.Listener.SetMessageCallback("x");
            homes.TryAdd(grid.EntityId, grid.PositionComp.GetPosition());
            Check.drones.Add(drone);
            taken++;
        }
    }

    // Radii stay below the distance between two drones of one node, so those connect through the other node's only
    static void Change(Drone drone)
    {
        changes++;
        IMyRadioAntenna antenna = drone.Antennas[random.Next(drone.Antennas.Length)];
        switch (random.Next(6))
        {
            case 0:
                antenna.Enabled = !antenna.Enabled;
                break;
            case 1:
                antenna.EnableBroadcasting = !antenna.EnableBroadcasting;
                break;
            case 2:
                antenna.Radius = random.Next(1500, 3000);
                break;
            case 3:
                drone.Grid.PositionComp.SetPosition(
                    homes[drone.Grid.EntityId]
                        + new Vector3D(random.Next(-250, 250), random.Next(-250, 250), 0)
                );
                break;
            default:
                // Most of the time everything is on, else the line is hardly ever connected
                foreach (IMyRadioAntenna each in drone.Antennas)
                {
                    each.Enabled = each.EnableBroadcasting = true;
                    each.Radius = 2800;
                }
                break;
        }
    }

    static void Report(int frame)
    {
        var entities = MyEntities.GetEntities();
        int ghosts = entities.Count(e =>
            e is MyCubeGrid { DisplayName: { } name } grid
            && name.StartsWith("relay ")
            && isGhost(grid)
        );
        int proxies = entities.Count(e => e is MyProxyAntenna { Active: true });
        string path = Path.Combine(Folder, Node + ".json");
        File.WriteAllText(
            path + ".new",
            $"{{\"frame\":{frame},\"applied\":{(Fix.Applied ? 1 : 0)},\"walks\":{Fix.Walks},\"passes\":{Cost.passes},\"nanoseconds\":{Cost.nanoseconds},\"received\":{Check.drones.Sum(d => d.Received)},\"drones\":{Check.drones.Count},\"ghosts\":{ghosts},\"proxies\":{proxies},\"asked\":{Check.asked},\"heard\":{Check.heard},\"heardElsewhere\":{Check.heardElsewhere},\"changed\":{Check.changed},\"inCallback\":{Check.inCallback},\"wrong\":{Check.wrong},\"changes\":{changes},\"taken\":{taken},\"left\":{left}}}"
        );
        File.Move(path + ".new", path, true);
    }
}

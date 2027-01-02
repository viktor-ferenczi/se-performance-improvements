using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using Sandbox.ModAPI.Ingame;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRage.Plugins;
using VRage.Utils;
using VRageMath;

namespace IgcRelay;

public sealed class Drone
{
    public readonly MyCubeGrid Grid;
    public readonly MyProgrammableBlock Block;
    public readonly MyRadioAntenna[] Antennas;
    public readonly MyLaserAntenna Laser;
    public readonly IMyIntergridCommunicationSystem Igc;
    public readonly IMyBroadcastListener Listener;

    public Drone(
        string name,
        Vector3D position,
        long owner,
        int antennas,
        float radius,
        bool laser = false
    )
    {
        var grid = MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_CubeGrid>();
        grid.DisplayName = name;
        grid.GridSizeEnum = MyCubeSize.Large;
        grid.IsStatic = true;
        grid.PersistentFlags = MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.Enabled;
        grid.PositionAndOrientation = new MyPositionAndOrientation(
            position,
            Vector3.Forward,
            Vector3.Up
        );

        var battery = Block<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock", new(0, 0, 0));
        battery.CurrentStoredPower = battery.MaxStoredPower = 3;
        for (int i = 0; i < antennas; i++)
        {
            var antenna = Block<MyObjectBuilder_RadioAntenna>(
                "LargeBlockRadioAntenna",
                new(5 * i, 1, 0)
            );
            antenna.BroadcastRadius = radius;
            antenna.EnableBroadcasting = true;
        }
        Block<MyObjectBuilder_MyProgrammableBlock>("LargeProgrammableBlock", new(1, 0, 0));
        if (laser)
            Block<MyObjectBuilder_LaserAntenna>("LargeBlockLaserAntenna", new(-8, 0, 0));

        Grid = (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(grid, false);
        this.Block = Grid.GetFatBlocks<MyProgrammableBlock>().Single();
        Antennas = Grid.GetFatBlocks<MyRadioAntenna>().ToArray();
        Laser = Grid.GetFatBlocks<MyLaserAntenna>().SingleOrDefault();
        Igc = MyIGCSystemSessionComponent.Static.GetOrMakeContextFor(this.Block);
        Listener = Igc.RegisterBroadcastListener("relay");

        T Block<T>(string subtype, Vector3I min)
            where T : MyObjectBuilder_FunctionalBlock, new()
        {
            var block = MyObjectBuilderSerializer.CreateNewObject<T>(subtype);
            block.Min = min;
            block.Enabled = true;
            block.Owner = block.BuiltBy = owner;
            block.ShareMode = MyOwnershipShareModeEnum.Faction;
            grid.CubeBlocks.Add(block);
            return block;
        }
    }

    /// <summary>The drone on a grid that is already in the world.</summary>
    public Drone(MyProgrammableBlock block)
    {
        Grid = block.CubeGrid;
        this.Block = block;
        Antennas = Grid.GetFatBlocks<MyRadioAntenna>().ToArray();
        Igc = MyIGCSystemSessionComponent.Static.GetOrMakeContextFor(block);
        Listener = Igc.RegisterBroadcastListener("relay");
    }

    public long Received,
        Hash;

    public void Drain()
    {
        while (Listener.HasPendingMessage)
        {
            Received++;
            Hash = Hash * 31 + Listener.AcceptMessage().Source;
        }
    }
}

public class Plugin : IPlugin
{
    static readonly string Mode = Environment.GetEnvironmentVariable("IGC_RELAY");
    static readonly string FixMode = Environment.GetEnvironmentVariable("IGC_RELAY_FIX");
    public static bool Unguarded => FixMode == "unguarded";
    public static bool Checking => Mode is "check" or "ghosts";

    public static void Log(string text) => MyLog.Default.WriteLineAndConsole("IgcRelay: " + text);

    int frame;

    public void Init(object gameInstance)
    {
        if (Mode != null)
        {
            var harmony = new Harmony("IgcRelay");
            harmony.PatchAll(typeof(Plugin).Assembly);
            // Once more, now that the callback method is patched: the compiled method may have inlined it
            harmony.Patch(
                Fix.Update,
                postfix: new HarmonyMethod(typeof(Plugin), nameof(Recompile))
            );
        }
    }

    static void Recompile() { }

    public void Dispose() { }

    public static MyFaction[] Factions(int count)
    {
        var all = MySession.Static.Factions;
        var made = new List<MyFaction>();
        for (int i = 0; i < count; i++)
        {
            var id = MySession.Static.Players.CreateNewIdentity("QZ" + i).IdentityId;
            var faction = new MyFaction(9000 + i, "QZ" + i, "QZ" + i, "", "", id, "PlayerMade");
            all.AddPlayerToFaction(id, faction.FactionId);
            all.Add(faction);
            foreach (var prior in made)
                all.ChangeFactionRelation(
                    faction.FactionId,
                    prior.FactionId,
                    MyRelationsBetweenFactions.Friends
                );
            made.Add(faction);
        }
        return made.ToArray();
    }

    public void Update()
    {
        if (Mode == null || frame < 0 || MySession.Static?.Ready != true)
            return;
        try
        {
            if (++frame == 1 && FixMode == "off")
                Fix.On = false;
            if (frame == 1 && FixMode == "late")
                Fix.On = true;
            if (frame == 1 && Unguarded)
                Fix.RemoveCallbackGuard();
            if (frame <= 20)
                return;
            bool done = Mode switch
            {
                "check" => Check.Step(frame - 20),
                "ghosts" or "ghostcost" => Ghosts.Step(frame - 20),
                _ => Cost.Step(Mode == "profile"),
            };
            if (done)
            {
                Log("DONE");
                frame = -1;
            }
        }
        catch (Exception ex)
        {
            frame = -1;
            Log("ERROR " + ex);
        }
    }
}

/// <summary>CPU time of the delivery per frame, with the fix off and on, in turns.</summary>
[HarmonyPatch(
    typeof(MyIGCSystemSessionComponent),
    nameof(MyIGCSystemSessionComponent.UpdateBeforeSimulation)
)]
public static class Cost
{
    [DllImport("libc")]
    static extern int clock_gettime(int clock, out Timespec value);

    struct Timespec
    {
        public long Seconds,
            Nanoseconds;
    }

    static long CpuTime()
    {
        if (clock_gettime(3, out var time) != 0) // CLOCK_THREAD_CPUTIME_ID
            throw new InvalidOperationException("No thread CPU clock");
        return time.Seconds * 1_000_000_000 + time.Nanoseconds;
    }

    internal static long nanoseconds;
    internal static int passes;

    [HarmonyPriority(Priority.First)]
    static void Prefix(out long __state) => __state = CpuTime();

    [HarmonyPriority(Priority.Last)]
    static void Postfix(long __state)
    {
        nanoseconds += CpuTime() - __state;
        passes++;
    }

    sealed record Case(int Drones, string Layout, int Antennas);

    static readonly Queue<Case> cases = new();
    static readonly List<Drone> drones = new();
    static readonly bool[] Turns = { false, true, true, false, false, true };
    static Case current;
    static MyFaction faction;
    static int wait,
        settle,
        turn;
    static long walks;
    static DateTime started;

    // together: all in one relay network. apart: two halves out of range of each other.
    public static bool Step(bool profile)
    {
        if (faction == null)
        {
            faction = Plugin.Factions(1)[0];
            if (profile)
                cases.Enqueue(new Case(20, "together", 1));
            else
                foreach (int antennas in new[] { 1, 3 })
                foreach (string layout in new[] { "together", "apart" })
                foreach (int count in new[] { 10, 20, 40 })
                    cases.Enqueue(new Case(count, layout, antennas));
        }
        if (current == null)
        {
            if (cases.Count == 0)
                return true;
            current = cases.Dequeue();
            for (int i = 0; i < current.Drones; i++)
                drones.Add(
                    new Drone(
                        "relay " + i,
                        new Vector3D(
                            100 * (i % 7) + (current.Layout == "apart" && i % 2 == 1 ? 100_000 : 0),
                            100 * (i / 7),
                            0
                        ),
                        faction.FounderId,
                        current.Antennas,
                        radius: 5000
                    )
                );
            wait = 150;
            turn = -1;
        }
        foreach (var drone in drones)
        {
            drone.Drain();
            if (wait <= 20)
                drone.Igc.SendBroadcastMessage("relay", 1, TransmissionDistance.AntennaRelay);
        }
        if (wait > 0 && --wait > 0)
            return false;
        // Performance applies or removes the patch in its next update
        if (settle > 0)
        {
            if (--settle == 0)
                Measure(profile);
            return false;
        }
        int length = profile ? 100_000 : 200;
        double most = profile ? 45 : 6;
        if (turn >= 0 && passes < length && (DateTime.UtcNow - started).TotalSeconds < most)
            return false;
        if (turn >= 0)
            Plugin.Log(
                $"cost drones={current.Drones} layout={current.Layout} antennas={current.Antennas} fix={Turns[turn]} applied={Fix.Applied} frames={passes} msPerFrame={nanoseconds / 1e6 / passes:F4} receivedPerFrame={drones.Sum(d => d.Received) / (double)passes:F1} walksPerFrame={(Fix.Walks - walks) / (double)passes:F1}"
            );
        if (++turn == (profile ? 2 : Turns.Length))
        {
            foreach (var drone in drones)
                drone.Grid.Close();
            drones.Clear();
            current = null;
            return false;
        }
        Fix.On = Turns[turn];
        settle = 10;
        return false;
    }

    static void Measure(bool profile)
    {
        foreach (var drone in drones)
            drone.Received = 0;
        walks = Fix.Walks;
        nanoseconds = passes = 0;
        started = DateTime.UtcNow;
        if (profile)
            Plugin.Log($"profile fix={Turns[turn]}");
    }
}

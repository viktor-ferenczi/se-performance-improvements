using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.GameSystems.IntergridCommunication;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using Sandbox.ModAPI.Ingame;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRage.Plugins;
using VRage.Utils;
using VRageMath;

namespace IgcProbe;

[HarmonyPatch(
    typeof(MyIGCSystemSessionComponent),
    nameof(MyIGCSystemSessionComponent.UpdateBeforeSimulation)
)]
public class Plugin : IPlugin
{
    // Linux x64. Charge only CPU spent by the thread doing the IGC update.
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

    [ThreadStatic]
    static bool timing;
    static long ticks;
    static int passes;
    static long definitions,
        tags;
    static readonly string Mode = Environment.GetEnvironmentVariable("IGC_PROBE");
    readonly List<IMyIntergridCommunicationSystem> endpoints = new();
    readonly List<IMyBroadcastListener> receivers = new();
    readonly List<MyProgrammableBlock> blocks = new();
    readonly Dictionary<long, int> addresses = new();
    readonly int[] masks = new int[Count];
    int frame,
        deliveries;
    const int Count = 16;

    static void Log(string text) => MyLog.Default.WriteLineAndConsole("IgcProbe: " + text);

    public void Init(object gameInstance)
    {
        if (Mode != null)
            new Harmony("IgcProbe").PatchAll(typeof(Plugin).Assembly);
    }

    public void Dispose() { }

    static void Prefix(out long __state)
    {
        timing = true;
        __state = CpuTime();
    }

    static void Postfix(long __state)
    {
        ticks += CpuTime() - __state;
        timing = false;
        passes++;
    }

    class Counter(bool definition) : IEqualityComparer<string>
    {
        public bool Equals(string a, string b) =>
            StringComparer.InvariantCultureIgnoreCase.Equals(a, b);

        public int GetHashCode(string tag)
        {
            if (timing)
            {
                if (definition)
                    definitions++;
                else
                    tags++;
            }
            return StringComparer.InvariantCultureIgnoreCase.GetHashCode(tag);
        }
    }

    void Spawn(int index, long owner)
    {
        var grid = MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_CubeGrid>();
        grid.DisplayName = "IGC " + index;
        grid.GridSizeEnum = MyCubeSize.Large;
        grid.IsStatic = true;
        grid.PersistentFlags = MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.Enabled;
        grid.PositionAndOrientation = new MyPositionAndOrientation(
            new Vector3D(100 * index, 0, 0),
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
        var antenna = MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_RadioAntenna>(
            "LargeBlockRadioAntenna"
        );
        antenna.BroadcastRadius = 350;
        antenna.Min = new SerializableVector3I(0, 1, 0);
        antenna.EnableBroadcasting = true;
        antenna.Enabled = true;
        grid.CubeBlocks.Add(antenna);
        var block = MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_MyProgrammableBlock>(
            "LargeProgrammableBlock"
        );
        block.Min = new SerializableVector3I(1, 0, 0);
        block.Enabled = true;
        grid.CubeBlocks.Add(block);
        foreach (var b in grid.CubeBlocks)
        {
            b.Owner = b.BuiltBy = owner;
            b.ShareMode = MyOwnershipShareModeEnum.Faction;
        }
        var entity = (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(grid, false);
        var pb = entity.GetFatBlocks<MyProgrammableBlock>().Single();
        IMyIntergridCommunicationSystem igc =
            MyIGCSystemSessionComponent.Static.GetOrMakeContextFor(pb);
        blocks.Add(pb);
        addresses.Add(igc.Me, index);
        endpoints.Add(igc);
        receivers.Add(igc.RegisterBroadcastListener("probe"));
    }

    readonly List<MyFaction> groups = new();

    void Setup()
    {
        var f = MySession.Static.Factions;
        if (
            Preloader.TouchEarly
            && !ReferenceEquals(Preloader.EarlyManager, MyDefinitionManager.Static)
        )
            throw new Exception("Did not exercise the early definition manager");
        var d = MyDefinitionManager.Static.m_definitions;
        Log(
            $"comparers={d.m_factionDefinitionsByTag.Comparer.GetType().Name},{f.m_factionsByTag.Comparer.GetType().Name}"
        );
        foreach (
            var comparer in new[]
            {
                d.m_factionDefinitionsByTag.Comparer,
                f.m_factionsByTag.Comparer,
            }
        )
            if ((comparer.GetType().Name == "FactionTagComparer") != (Mode == "on"))
                throw new Exception("Unexpected comparer");
        if (Mode == "count")
        {
            d.m_factionDefinitionsByTag = new(d.m_factionDefinitionsByTag, new Counter(true));
            f.m_factionsByTag = new(f.m_factionsByTag, new Counter(false));
        }
        for (int i = 0; i < 4; i++)
        {
            var tag = "QZ" + i;
            var id = MySession.Static.Players.CreateNewIdentity(tag).IdentityId;
            var faction = new MyFaction(9000 + i, tag, tag, "", "", id, "PlayerMade");
            f.AddPlayerToFaction(id, faction.FactionId);
            f.Add(faction);
            foreach (var prior in groups)
                f.ChangeFactionRelation(
                    faction.FactionId,
                    prior.FactionId,
                    MyRelationsBetweenFactions.Friends
                );
            groups.Add(faction);
        }
        for (int i = 0; i < Count; i++)
            Spawn(i, groups[i % 4].FounderId);
        if (
            MyDefinitionManager.Static.TryGetFactionDefinition("sprt") == null
            || !f.IsNpcFaction("sprt")
            || f.IsNpcFaction("qz0")
        )
            throw new Exception("Wrong faction classification");

        // A definition wins even when the session faction is player-made.
        var index = d.m_factionDefinitionsByTag;
        index.Add(groups[0].Tag, index["SPRT"]);
        if (!f.IsNpcFaction("qz0") || f.IsNpcFaction(groups[0].FactionId))
            throw new Exception("Definition did not take precedence");
        index.Remove("qz0");
        if (f.IsNpcFaction(groups[0].Tag))
            throw new Exception("Stale definition after removal");
    }

    void CheckReaders()
    {
        var f = MySession.Static.Factions;
        var a = groups[0];
        var b = groups[1];
        var expected = MyIDModule.GetRelationPlayerPlayer(a.FounderId, b.FounderId);
        Parallel.For(
            0,
            4,
            i =>
            {
                for (int j = 0; j < 1000; j++)
                    if (
                        f.IsNpcFaction(a.Tag)
                        || !f.IsNpcFaction("sprt")
                        || MyIDModule.GetRelationPlayerPlayer(a.FounderId, b.FounderId) != expected
                    )
                        throw new Exception("Worker lookup differs");
            }
        );
        Log($"parallel={expected}");
    }

    void Change(int tick)
    {
        var f = MySession.Static.Factions;
        var a = groups[0];
        switch (tick)
        {
            case 500:
                f.UnregisterFactionTag(a);
                a.Tag = "AXY";
                f.RegisterFactionTag(a);
                if (f.TryGetFactionByTag("QZ0") != null || f.TryGetFactionByTag("axy") != a)
                    throw new Exception("Rename");
                CheckReaders();
                break;
            case 520:
                blocks[0].ChangeOwner(groups[1].FounderId, MyOwnershipShareModeEnum.Faction);
                break;
            case 540:
                foreach (var other in groups.Skip(1))
                    f.ChangeFactionRelation(
                        a.FactionId,
                        other.FactionId,
                        MyRelationsBetweenFactions.Enemies
                    );
                CheckReaders();
                break;
        }
    }

    void Collect()
    {
        for (int i = 0; i < Count; i++)
        {
            var listener = receivers[i];
            int mask = 0;
            while (listener.HasPendingMessage)
            {
                var message = listener.AcceptMessage();
                int bit = 1 << addresses[message.Source];
                if ((bit & mask) != 0 || (int)message.Data != frame - 1)
                    throw new Exception("Duplicate or delayed delivery");
                mask |= bit;
                deliveries++;
            }
            // Four interleaved factions with one bit per sender. After the transfer
            // PB 0 belongs to faction 1. When faction 0 goes hostile its antennas
            // can't relay through the other factions (400 m gaps, 350 m radius).
            int faction = i % 4;
            int members = 0x1111 << faction;
            if (frame > 540 && faction == 0)
                members = 0;
            else if (frame > 520 && frame <= 540)
            {
                if (i == 0 || faction == 1)
                    members = 0x2223;
                else if (faction == 0)
                    members = 0x1110;
            }
            if (frame >= 200 && mask != (members & ~(1 << i)))
                throw new Exception(
                    $"Unexpected delivery at frame {frame}, receiver {i}, senders {mask:X}"
                );
            masks[i] = mask;
        }
    }

    static int gameThread,
        workerChecks;

    static void CheckWorker()
    {
        if (Environment.CurrentManagedThreadId != gameThread)
            Interlocked.Increment(ref workerChecks);
    }

    void StartWorkers()
    {
        gameThread = Environment.CurrentManagedThreadId;
        new Harmony("IgcProbe.Workers").Patch(
            AccessTools.Method(typeof(MyIntergridCommunicationContext), "EvaluateConnectionTo"),
            prefix: new HarmonyMethod(typeof(Plugin), nameof(CheckWorker))
        );
        for (int i = 0; i < Count; i++)
        {
            long target = endpoints[(i + 4) % Count].Me;
            ((Sandbox.ModAPI.IMyProgrammableBlock)blocks[i]).ProgramData =
                "public Program(){ Runtime.UpdateFrequency = UpdateFrequency.Update1; }"
                + "public void Main(string argument) { Me.CustomData = IGC.IsEndpointReachable("
                + target
                + "L) ? \"yes\" : \"no\"; }";
        }
    }

    void CheckWorkers()
    {
        Log($"workerChecks={workerChecks}");
        for (int i = 0; i < Count; i++)
            if (blocks[i].CustomData != (i % 4 == 0 ? "no" : "yes"))
                throw new Exception(
                    $"PB {i} result '{blocks[i].CustomData}' errors {string.Join(",", blocks[i].m_compilerErrors)}"
                );
        if (workerChecks == 0)
            throw new Exception("No PB worker reached IGC");
    }

    public void Update()
    {
        if (Mode == null || frame < 0 || MySession.Static?.Ready != true)
            return;
        try
        {
            frame++;
            if (frame == 20)
                Setup();
            if (frame < 160)
                return;
            if (frame > 560)
            {
                if (frame == 680)
                {
                    CheckWorkers();
                    Log("DONE");
                    frame = -1;
                }
                return;
            }
            if (frame > 160)
                Collect();
            if (frame == 200 || frame >= 500 && frame % 20 == 0)
            {
                if (
                    frame == 500
                    && (
                        passes != 300
                        || deliveries != 14400
                        || (Mode == "count" && (definitions == 0 || tags == 0))
                    )
                )
                    throw new Exception("Invalid measurement window");
                Log(
                    $"frame={frame} passes={passes} deliveries={deliveries} defs={definitions} tags={tags} cpuNs={ticks} recipients={string.Join(",", masks)}"
                );
                passes = deliveries = 0;
                ticks = definitions = tags = 0;
                Change(frame);
            }
            if (frame == 560)
            {
                if (Environment.GetEnvironmentVariable("IGC_WORKERS") == "1")
                {
                    StartWorkers();
                    return;
                }
                Log("DONE");
                frame = -1;
                return;
            }
            foreach (var endpoint in endpoints)
                endpoint.SendBroadcastMessage("probe", frame, TransmissionDistance.AntennaRelay);
        }
        catch (Exception ex)
        {
            frame = -1;
            Log("ERROR " + ex);
        }
    }
}

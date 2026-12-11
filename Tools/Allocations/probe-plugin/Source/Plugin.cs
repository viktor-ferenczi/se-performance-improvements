using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Gui;
using Sandbox.Game.Localization;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using SpaceEngineers.Game.ModAPI.Ingame;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.Plugins;
using VRage.Utils;

namespace AllocProbe;

// Measurement probe for SE-2589, dedicated server (Magnetar) and client (Pulsar), .NET 10 only.
// Once the world is ready it skips ALLOC_PROBE_WARMUP ticks, then measures ALLOC_PROBE_TICKS
// ticks and writes into ALLOC_PROBE_DIR:
//   periods.tsv  one line per 600 ticks of the window
//   result.tsv   the whole window
//   probe.log    "world ready", "window open", "DONE", and the game thread's OS thread id
//   state.tsv    at the end, to compare runs for behavior: the landing gears per lock mode
//                and how many lock searches came back (MyLandingGear.FindBodyResult) and
//                found something; the total mass, volume and items of all block inventories
//                and of the refineries' outputs; the thruster flame damage dealt; the HUD's
//                location markers; and a hash of every localized text MyTexts.Get returns
// Each line has the bytes allocated by the whole process and by the game thread alone, the
// garbage collections per generation and the GC pause time, so they can be divided by the ticks.
public class Plugin : IPlugin
{
    public void Init(object gameInstance)
    {
        new Harmony("AllocProbe").PatchAll(typeof(Plugin).Assembly);
        Probe.Log("loaded");
    }

    public void Update() => Probe.Tick();

    public void Dispose() { }
}

public static class Probe
{
    private const int Period = 600;

    private static readonly string Dir =
        Environment.GetEnvironmentVariable("ALLOC_PROBE_DIR") ?? ".";
    private static readonly int Warmup = Number("ALLOC_PROBE_WARMUP", 1800);
    private static readonly int Ticks = Number("ALLOC_PROBE_TICKS", 3600);

    private static int tick = -1;
    private static Sample windowStart;
    private static Sample periodStart;

    private static int Number(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var n) ? n : fallback;

    private struct Sample
    {
        public long Timestamp;
        public long Process;
        public long GameThread;
        public int Gen0;
        public int Gen1;
        public int Gen2;
        public TimeSpan Pause;

        public static Sample Take() =>
            new()
            {
                Timestamp = Stopwatch.GetTimestamp(),
                Process = GC.GetTotalAllocatedBytes(false),
                GameThread = GC.GetAllocatedBytesForCurrentThread(),
                Gen0 = GC.CollectionCount(0),
                Gen1 = GC.CollectionCount(1),
                Gen2 = GC.CollectionCount(2),
                Pause = GC.GetTotalPauseDuration(),
            };
    }

    public const string Header =
        "ticks\tseconds\tprocess_bytes\tgame_thread_bytes\tgen0\tgen1\tgen2\tpause_ms";

    private static string Line(int ticks, Sample a, Sample b) =>
        string.Join(
            "\t",
            ticks,
            ((b.Timestamp - a.Timestamp) / (double)Stopwatch.Frequency).ToString(
                "0.000",
                CultureInfo.InvariantCulture
            ),
            b.Process - a.Process,
            b.GameThread - a.GameThread,
            b.Gen0 - a.Gen0,
            b.Gen1 - a.Gen1,
            b.Gen2 - a.Gen2,
            (b.Pause - a.Pause).TotalMilliseconds.ToString("0.000", CultureInfo.InvariantCulture)
        );

    public static void Tick()
    {
        if (tick < 0)
        {
            if (MySession.Static == null || !MySession.Static.Ready)
                return;
            tick = 0;
            Directory.CreateDirectory(Dir);
            File.WriteAllText(Path.Combine(Dir, "periods.tsv"), Header + "\n");
            Write($"world ready, game thread tid={ThreadId()}");
        }

        tick++;
        if (tick == Warmup)
        {
            GearResults = GearFound = 0;
            windowStart = periodStart = Sample.Take();
            Write("window open");
            return;
        }

        if (tick <= Warmup || tick > Warmup + Ticks)
            return;

        var done = tick == Warmup + Ticks;
        if ((tick - Warmup) % Period != 0 && !done)
            return;

        var now = Sample.Take();
        var periodTicks = (tick - Warmup) % Period == 0 ? Period : (tick - Warmup) % Period;
        File.AppendAllText(
            Path.Combine(Dir, "periods.tsv"),
            Line(periodTicks, periodStart, now) + "\n"
        );
        periodStart = now;
        if (!done)
            return;

        File.WriteAllText(
            Path.Combine(Dir, "result.tsv"),
            Header + "\n" + Line(Ticks, windowStart, now) + "\n"
        );
        WriteState();
        Write("DONE");
    }

    public static int GearResults;
    public static int GearFound;

    private static void WriteState()
    {
        var modes = new SortedDictionary<string, int>();
        foreach (var entity in MyEntities.GetEntities())
        {
            if (entity is not MyCubeGrid grid)
                continue;
            foreach (var block in grid.GetFatBlocks())
            {
                if (block is IMyLandingGear gear)
                {
                    var mode = gear.LockMode.ToString();
                    modes[mode] = modes.TryGetValue(mode, out var n) ? n + 1 : 1;
                }
            }
        }

        long inventories = 0,
            mass = 0,
            volume = 0,
            items = 0,
            refined = 0;
        foreach (var entity in MyEntities.GetEntities())
        {
            if (entity is not MyCubeGrid grid)
                continue;
            foreach (var block in grid.GetFatBlocks())
            {
                for (var i = 0; i < block.InventoryCount; i++)
                {
                    if (block.GetInventory(i) is not MyInventory inventory)
                        continue;
                    inventories++;
                    mass += inventory.CurrentMass.RawValue;
                    volume += inventory.CurrentVolume.RawValue;
                    items += inventory.GetItemsCount();
                }

                if (block is MyRefinery refinery && refinery.OutputInventory is MyInventory output)
                    refined += output.CurrentMass.RawValue;
            }
        }

        var lines = "kind\tvalue\tcount\n";
        foreach (var pair in modes)
            lines += $"landing_gear\t{pair.Key}\t{pair.Value}\n";
        lines += $"inventory\tcount\t{inventories}\ninventory\tmass_raw\t{mass}\n";
        lines += $"inventory\tvolume_raw\t{volume}\ninventory\titems\t{items}\n";
        lines += $"refinery\toutput_mass_raw\t{refined}\n";
        lines += $"thrust_damage\tcalls\t{ThrustDamageCalls}\n";
        lines += $"thrust_damage\tsum_milli\t{Interlocked.Read(ref ThrustDamageMilli)}\n";
        lines += $"hud\tlocation_markers\t{MyHud.LocationMarkers?.MarkerEntities.Count ?? -1}\n";
        lines += TextsHash();
        lines += $"gear_search\tresults\t{GearResults}\ngear_search\tfound\t{GearFound}\n";
        File.WriteAllText(Path.Combine(Dir, "state.tsv"), lines);
    }

    public static int ThrustDamageCalls;
    public static long ThrustDamageMilli;

    // Every text id of MySpaceTexts and MyCommonTexts through MyTexts.Get, twice: the second
    // round returns what a cache returns. Both rounds must give the same texts.
    private static string TextsHash()
    {
        var ids = new List<MyStringId>();
        foreach (var type in new[] { typeof(MySpaceTexts), typeof(MyCommonTexts) })
        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static))
            if (field.FieldType == typeof(MyStringId))
                ids.Add((MyStringId)field.GetValue(null));

        ulong first = 14695981039346656037,
            second = first;
        foreach (var id in ids)
            first = Fnv(first, MyTexts.Get(id).ToString());
        foreach (var id in ids)
            second = Fnv(second, MyTexts.Get(id).ToString());
        return $"texts\tcount\t{ids.Count}\ntexts\thash\t{first:x16}\n"
            + $"texts\tsecond_round_same\t{(first == second ? 1 : 0)}\n";
    }

    private static ulong Fnv(ulong hash, string text)
    {
        foreach (var c in text)
            hash = (hash ^ c) * 1099511628211;
        return (hash ^ 0xffff) * 1099511628211;
    }

    // The OS thread id, to tell the game thread's allocations in a trace from the workers'
    private static string ThreadId()
    {
        try
        {
            return Path.GetFileName(new DirectoryInfo("/proc/thread-self").LinkTarget) ?? "?";
        }
        catch (Exception)
        {
            return "?";
        }
    }

    private static void Write(string message)
    {
        Log(message);
        File.AppendAllText(Path.Combine(Dir, "probe.log"), message + "\n");
    }

    public static void Log(string message) =>
        MyLog.Default.WriteLineAndConsole($"AllocProbe: {message}");
}

// Counts the lock searches whose results reach the game (both the game's own callbacks and
// Performance's pooled ones end here) and how many found something to lock onto
[HarmonyPatch(typeof(MyLandingGear), "FindBodyResult")]
public static class FindBodyResultPatch
{
    // Reads the private field without allocating, so the counter adds no garbage of its own
    private static readonly AccessTools.FieldRef<MyLandingGear, MyEntity> PossibleAttachedEntity =
        AccessTools.FieldRefAccess<MyLandingGear, MyEntity>("m_possibleAttachedEntity");

    public static void Postfix(MyLandingGear __instance)
    {
        Interlocked.Increment(ref Probe.GearResults);
        if (PossibleAttachedEntity(__instance) != null)
            Interlocked.Increment(ref Probe.GearFound);
    }
}

// Counts the thruster flame damage dealt to blocks and its sum
[HarmonyPatch(
    typeof(MySlimBlock),
    nameof(MySlimBlock.DoDamage),
    new[]
    {
        typeof(float),
        typeof(MyStringHash),
        typeof(bool),
        typeof(MyHitInfo?),
        typeof(long),
        typeof(long),
        typeof(bool),
        typeof(MyStringHash?),
    }
)]
public static class ThrustDamagePatch
{
    public static void Postfix(float damage, MyStringHash damageType)
    {
        if (damageType != MyDamageType.Thruster)
            return;
        Interlocked.Increment(ref Probe.ThrustDamageCalls);
        Interlocked.Add(ref Probe.ThrustDamageMilli, (long)Math.Round(damage * 1000.0));
    }
}

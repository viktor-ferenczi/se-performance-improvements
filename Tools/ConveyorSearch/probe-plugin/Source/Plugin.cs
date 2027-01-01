using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.GameSystems;
using Sandbox.Game.GameSystems.Conveyors;
using Sandbox.Game.World;
using VRage;
using VRage.Algorithms;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Plugins;

namespace ConveyorProbe;

// Test plugin for FixConveyorSearch (SE-2594). Writes into CONVEYOR_PROBE_DIR:
//
// ticks.log   every 10 s: tick count, rate, tick time percentiles, the main thread's busy time
//             per tick (MySession.Update, so not the wait for the next tick) and the option's state
// totals.tsv  every CONVEYOR_PROBE_TOTALS_TICKS ticks (default 3600): the amount of every item
//             type over all inventories, for comparing item flow between runs
// compare.log with CONVEYOR_PROBE_PASSES=N: N passes, CONVEYOR_PROBE_EVERY ticks apart, after
//             CONVEYOR_PROBE_WARMUP ticks. Each pass runs the same sample of conveyor queries
//             twice in one tick, with the option off and on (the probe flips it in
//             Performance's config and applies it at once), and compares every result. The
//             world does not change in between, so any difference is the patch's.
// power.log   with CONVEYOR_PROBE_POWER=1: the check in PowerCheck.cs
// breaks.log  with CONVEYOR_PROBE_BREAKS=1: the checks in BreakCheck.cs
public class Plugin : IPlugin
{
    private static readonly string Dir = Environment.GetEnvironmentVariable("CONVEYOR_PROBE_DIR");
    private static readonly int Warmup = Env("CONVEYOR_PROBE_WARMUP", 1200);
    private static readonly int Passes = Env("CONVEYOR_PROBE_PASSES", 0);
    private static readonly int Every = Env("CONVEYOR_PROBE_EVERY", 1800);
    private static readonly int Sources = Env("CONVEYOR_PROBE_SOURCES", 300);
    private static readonly int Targets = Env("CONVEYOR_PROBE_TARGETS", 12);
    private static readonly int TotalsTicks = Env("CONVEYOR_PROBE_TOTALS_TICKS", 3600);

    private readonly IEnumerator<int> power =
        Env("CONVEYOR_PROBE_POWER", 0) > 0 ? PowerCheck.Run(Dir) : null;
    private int powerTick;

    private readonly IEnumerator<int> breaks =
        Env("CONVEYOR_PROBE_BREAKS", 0) > 0 ? BreakCheck.Run(Dir) : null;
    private int breaksTick;

    private static readonly string[] ItemNames =
    {
        "MyObjectBuilder_Ore/Iron",
        "MyObjectBuilder_Ingot/Iron",
        "MyObjectBuilder_Component/SteelPlate",
        "MyObjectBuilder_Component/Construction",
        "MyObjectBuilder_Component/SmallTube",
        "MyObjectBuilder_AmmoMagazine/NATO_25x184mm",
        "MyObjectBuilder_PhysicalGunObject/AngleGrinderItem",
        "MyObjectBuilder_GasContainerObject/HydrogenBottle",
    };

    private readonly Stopwatch window = new();
    private readonly List<double> ticks = new(1024);
    private long last;
    private int tick;
    private int passesDone;

    private PropertyInfo optionProperty;
    private object config;
    private MethodInfo applyOption;
    private MethodInfo pullElements;
    private MethodInfo pushElements;

    private static int Env(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : fallback;

    // Main thread time in MySession.Update per tick, in Stopwatch ticks
    internal static readonly List<long> Busy = new(1024);

    public void Init(object gameInstance)
    {
        if (Dir == null)
            return;
        Directory.CreateDirectory(Dir);
        new Harmony("ConveyorProbe").PatchAll(typeof(Plugin).Assembly);
    }

    public void Dispose() { }

    public void Update()
    {
        if (Dir == null || MySession.Static?.Ready != true)
            return;

        tick++;
        Ticks();

        if (TotalsTicks > 0 && tick % TotalsTicks == 0)
            Totals();

        if (power != null && tick >= powerTick)
            powerTick = power.MoveNext() ? tick + power.Current : int.MaxValue;

        if (breaks != null && tick >= breaksTick)
            breaksTick = breaks.MoveNext() ? tick + breaks.Current : int.MaxValue;

        if (passesDone < Passes && tick >= Warmup && (tick - Warmup) % Every == 0)
        {
            passesDone++;
            try
            {
                Compare();
            }
            catch (Exception e)
            {
                Write("compare.log", $"pass {passesDone} failed: {e}\n");
            }
            if (passesDone == Passes)
                Write("compare.log", "done\n");
        }
    }

    private static void Write(string file, string text) =>
        File.AppendAllText(Path.Combine(Dir, file), text);

    private void Ticks()
    {
        var now = Stopwatch.GetTimestamp();
        if (last != 0)
            ticks.Add((now - last) * 1000.0 / Stopwatch.Frequency);
        last = now;
        if (!window.IsRunning)
        {
            window.Start();
            return;
        }
        if (window.Elapsed.TotalSeconds < 10)
            return;

        var secs = window.Elapsed.TotalSeconds;
        ticks.Sort();
        var busy = Busy.Select(b => b * 1000.0 / Stopwatch.Frequency).OrderBy(b => b).ToList();
        Busy.Clear();
        var m = busy.Count;
        double B(double q) => m == 0 ? 0 : busy[Math.Min(m - 1, (int)(q * m))];
        var n = ticks.Count;
        var sum = ticks.Sum();
        double P(double q) => n == 0 ? 0 : ticks[Math.Min(n - 1, (int)(q * n))];
        Write(
            "ticks.log",
            string.Format(
                CultureInfo.InvariantCulture,
                "{0:O} tick={1} ticks={2} ups={3:F2} mean_ms={4:F3} p50_ms={5:F2} p99_ms={6:F2} max_ms={7:F2} busy_mean_ms={9:F3} busy_p50_ms={10:F3} busy_p99_ms={11:F2} busy_max_ms={12:F2} option={8}\n",
                DateTime.UtcNow,
                tick,
                n,
                n / secs,
                n == 0 ? 0 : sum / n,
                P(0.5),
                P(0.99),
                n == 0 ? 0 : ticks[n - 1],
                OptionState(),
                m == 0 ? 0 : busy.Sum() / m,
                B(0.5),
                B(0.99),
                m == 0 ? 0 : busy[m - 1]
            )
        );
        ticks.Clear();
        window.Restart();
    }

    private void Totals()
    {
        var totals = new SortedDictionary<string, MyFixedPoint>(StringComparer.Ordinal);
        foreach (var block in Blocks())
        {
            for (var i = 0; i < block.InventoryCount; i++)
            {
                foreach (var item in block.GetInventory(i).GetItems())
                {
                    var key = item.Content.GetId().ToString();
                    totals.TryGetValue(key, out var amount);
                    totals[key] = amount + item.Amount;
                }
            }
        }

        var sb = new StringBuilder();
        foreach (var pair in totals)
            sb.Append(tick)
                .Append('\t')
                .Append(pair.Key)
                .Append('\t')
                .Append(pair.Value.RawValue)
                .Append('\n');
        Write("totals.tsv", sb.ToString());
    }

    private static IEnumerable<MyCubeBlock> Blocks()
    {
        foreach (
            var entity in MyEntities
                .GetEntities()
                .OfType<MyCubeGrid>()
                .OrderBy(g => g.EntityId)
                .ToList()
        )
        foreach (var block in entity.GetFatBlocks().OrderBy(b => b.EntityId))
            yield return block;
    }

    // Performance's config and ConveyorSearchPatch.Update, found by name
    private bool FindOption()
    {
        if (optionProperty != null)
            return true;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var common = assembly.GetType("Shared.Plugin.Common", false);
            var patch = assembly.GetType("Shared.Patches.ConveyorSearchPatch", false);
            if (common == null || patch == null)
                continue;
            config = common
                .GetProperty("Config", BindingFlags.Public | BindingFlags.Static)
                ?.GetValue(null);
            optionProperty = config?.GetType().GetProperty("FixConveyorSearch");
            applyOption = patch.GetMethod("Update", BindingFlags.Public | BindingFlags.Static);
            return optionProperty != null && applyOption != null;
        }
        return false;
    }

    private string OptionState() =>
        FindOption() ? optionProperty.GetValue(config).ToString() : "n/a";

    private void SetOption(bool on)
    {
        optionProperty.SetValue(config, on);
        applyOption.Invoke(null, null);
    }

    private void Compare()
    {
        if (!FindOption())
        {
            Write(
                "compare.log",
                $"pass {passesDone}: Performance with ConveyorSearchPatch not found\n"
            );
            return;
        }

        pullElements ??= typeof(MyGridConveyorSystem).GetMethod(
            "GetPullElementsForBlock",
            BindingFlags.NonPublic | BindingFlags.Instance
        );
        pushElements ??= typeof(MyGridConveyorSystem).GetMethod(
            "GetPushElementsForBlock",
            BindingFlags.NonPublic | BindingFlags.Instance
        );

        var endpoints = Blocks()
            .OfType<IMyConveyorEndpointBlock>()
            .Where(b => b.ConveyorEndpoint?.CubeBlock?.CubeGrid != null)
            .ToList();
        var random = new Random(passesDone * 7919 + endpoints.Count);
        var sources = endpoints.OrderBy(_ => random.Next()).Take(Sources).ToList();
        var byGroup = endpoints
            .GroupBy(b =>
                MyCubeGridGroups.Static.Logical.GetGroup(b.ConveyorEndpoint.CubeBlock.CubeGrid)
            )
            .ToDictionary(g => g.Key ?? (object)"none", g => g.ToList());
        var pairs = new List<(IMyConveyorEndpointBlock, IMyConveyorEndpointBlock)>();
        foreach (var source in sources)
        {
            var group = MyCubeGridGroups.Static.Logical.GetGroup(
                source.ConveyorEndpoint.CubeBlock.CubeGrid
            );
            var mates = byGroup[group ?? (object)"none"];
            for (var i = 0; i < Targets; i++)
            {
                // Mostly the same conveyor group, where the answers are interesting
                var pool = i % 4 == 3 ? endpoints : mates;
                pairs.Add((source, pool[random.Next(pool.Count)]));
            }
        }

        var items = new List<MyDefinitionId?> { null };
        foreach (var name in ItemNames)
            if (MyDefinitionId.TryParse(name, out var id))
                items.Add(id);

        var before = (bool)optionProperty.GetValue(config);
        List<string> off,
            on;
        double offMs,
            onMs;
        try
        {
            SetOption(false);
            var sw = Stopwatch.StartNew();
            off = Run(sources, pairs, items);
            offMs = sw.Elapsed.TotalMilliseconds;

            SetOption(true);
            sw.Restart();
            on = Run(sources, pairs, items);
            onMs = sw.Elapsed.TotalMilliseconds;
        }
        finally
        {
            SetOption(before);
        }

        var mismatches = 0;
        var sb = new StringBuilder();
        for (var i = 0; i < Math.Min(off.Count, on.Count); i++)
        {
            if (off[i] == on[i])
                continue;
            if (++mismatches <= 20)
                sb.Append("  MISMATCH ").Append(off[i]).Append(" | ").Append(on[i]).Append('\n');
        }
        if (off.Count != on.Count)
            mismatches++;

        var positives = off.Count(r => r.EndsWith("=True"));
        var exceptions = off.Count(r => r.Contains("=EX:"));
        Write(
            "compare.log",
            string.Format(
                CultureInfo.InvariantCulture,
                "pass {0} tick={1} endpoints={2} sources={3} pairs={4} results={5} true={6} exceptions={7} mismatches={8} off_ms={9:F1} on_ms={10:F1}\n{11}",
                passesDone,
                tick,
                endpoints.Count,
                sources.Count,
                pairs.Count,
                off.Count,
                positives,
                exceptions,
                mismatches,
                offMs,
                onMs,
                sb
            )
        );
    }

    private static string Id(IMyConveyorEndpoint e) => e?.CubeBlock?.EntityId.ToString() ?? "null";

    private static string Ids(IEnumerable<IMyConveyorEndpoint> list) =>
        string.Join(",", list.Select(Id));

    private static string Ids(IEnumerable<IMyConveyorEndpointBlock> list) =>
        list == null ? "null" : string.Join(",", list.Select(b => Id(b.ConveyorEndpoint)));

    private static void Record(List<string> results, string key, Func<object> query)
    {
        string value;
        try
        {
            value = query()?.ToString() ?? "null";
        }
        catch (Exception e)
        {
            value = "EX:" + e.GetType().Name;
        }
        results.Add(key + "=" + value);
    }

    private List<string> Run(
        List<IMyConveyorEndpointBlock> sources,
        List<(IMyConveyorEndpointBlock, IMyConveyorEndpointBlock)> pairs,
        List<MyDefinitionId?> items
    )
    {
        var results = new List<string>(pairs.Count * 20);
        var list = new List<IMyConveyorEndpoint>();
        Predicate<IMyConveyorEndpoint> working = e => e.CubeBlock.IsWorking;
        Predicate<IMyConveyorEndpoint> someBlocks = e => e.CubeBlock.EntityId % 3 != 0;
        Predicate<IMyPathEdge<IMyConveyorEndpoint>> functionalLines = e =>
            !(e is MyConveyorLine line) || line.IsFunctional;

        foreach (var (a, b) in pairs)
        {
            var key = Id(a.ConveyorEndpoint) + ">" + Id(b.ConveyorEndpoint);
            var owner = a.ConveyorEndpoint.CubeBlock.OwnerId;
            foreach (var item in items)
                Record(
                    results,
                    $"CanTransfer {key} {item}",
                    () => MyGridConveyorSystem.ComputeCanTransfer(a, b, item)
                );
            Record(
                results,
                $"Reachable {key}",
                () => MyGridConveyorSystem.Reachable(a.ConveyorEndpoint, b.ConveyorEndpoint)
            );
            foreach (var item in items)
            {
                if (item == null)
                    continue;
                Record(
                    results,
                    $"ReachableBy {key} {item}",
                    () => MyGridConveyorSystem.Reachable(a, b, owner, item.Value, null)
                );
            }
            Record(
                results,
                $"ReachableByFiltered {key}",
                () =>
                    MyGridConveyorSystem.Reachable(a, b, owner, items.Last() ?? default, someBlocks)
            );
        }

        foreach (var a in sources)
        {
            var key = Id(a.ConveyorEndpoint);
            var owner = a.ConveyorEndpoint.CubeBlock.OwnerId;
            Record(
                results,
                $"FindReachable {key}",
                () =>
                {
                    list.Clear();
                    MyGridConveyorSystem.FindReachable(a.ConveyorEndpoint, list);
                    return Ids(list);
                }
            );
            Record(
                results,
                $"FindReachablePredicates {key}",
                () =>
                {
                    list.Clear();
                    MyGridConveyorSystem.FindReachable(
                        a.ConveyorEndpoint,
                        list,
                        someBlocks,
                        working,
                        functionalLines
                    );
                    return Ids(list);
                }
            );
            Record(
                results,
                $"FindReachableInverted {key}",
                () =>
                {
                    list.Clear();
                    MyGridConveyorSystem.FindReachableInverted(a.ConveyorEndpoint, list);
                    return Ids(list);
                }
            );
            foreach (var item in items)
            {
                if (item == null)
                    continue;
                Record(
                    results,
                    $"Append {key} {item}",
                    () =>
                    {
                        list.Clear();
                        MyGridConveyorSystem.AppendReachableEndpoints(a, owner, list, item.Value);
                        return Ids(list);
                    }
                );
                Record(
                    results,
                    $"ItemAmount {key} {item}",
                    () =>
                    {
                        var block = a.ConveyorEndpoint.CubeBlock;
                        var inventory = block.HasInventory ? block.GetInventory(0) : null;
                        return MyGridConveyorSystem
                            .ConveyorSystemItemAmount(a, inventory, owner, item.Value)
                            .RawValue;
                    }
                );
            }

            var system = a.ConveyorEndpoint.CubeBlock.CubeGrid.GridSystems?.ConveyorSystem;
            if (system != null)
            {
                Record(
                    results,
                    $"Pull {key}",
                    () =>
                        Ids(
                            (List<IMyConveyorEndpointBlock>)
                                pullElements.Invoke(system, new object[] { a })
                        )
                );
                Record(
                    results,
                    $"Push {key}",
                    () =>
                        Ids(
                            (List<IMyConveyorEndpointBlock>)
                                pushElements.Invoke(system, new object[] { a })
                        )
                );
            }
        }

        return results;
    }
}

[HarmonyPatch(typeof(MySession), nameof(MySession.Update))]
internal static class SessionUpdateTiming
{
    private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void Postfix(long __state)
    {
        Plugin.Busy.Add(Stopwatch.GetTimestamp() - __state);
        BreakCheck.Ask();
    }
}

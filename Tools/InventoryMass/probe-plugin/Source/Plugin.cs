using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using Havok;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRage.Plugins;
using VRageMath;

namespace InventoryMassProbe;

// Test plugin for FixInventoryMass (SE-2598). Writes into MASS_PROBE_DIR:
//
// ticks.log    every 10 s: tick rate, the main thread's busy time per tick (MySession.Update), the
//              time in MyCubeGrid.UpdateInventoryMass per tick (summed over the threads running
//              it) and the option's state
// compare.log  every MASS_PROBE_EVERY ticks after MASS_PROBE_WARMUP, and at each scenario step:
//              for every grid the game computes, the patch's mass properties against the game's
//              own computation from scratch at the same moment, bit for bit. Needs the option on.
// steps.tsv    with MASS_PROBE_SCENARIO=1: the mass state of every grid after each step of a
//              fixed scenario (fill and empty inventories, convert the largest static grid to a
//              ship and back, a pilot, a static grid joining a shared inertia tensor), for
//              comparing a run with the option off against one with it on
//
// MASS_PROBE_CONVERT=1 turns the largest static grid into a ship once the world is ready, so a
// timing run measures the ship path on the same grid.
public class Plugin : IPlugin
{
    private static readonly string Dir = Environment.GetEnvironmentVariable("MASS_PROBE_DIR");
    private static readonly int Warmup = Env("MASS_PROBE_WARMUP", 1200);
    private static readonly int Every = Env("MASS_PROBE_EVERY", 600);
    private static readonly int StepTicks = Env("MASS_PROBE_STEP_TICKS", 120);
    private static readonly bool Scenario = Env("MASS_PROBE_SCENARIO", 0) != 0;
    private static readonly bool Convert = Env("MASS_PROBE_CONVERT", 0) != 0;

    private static readonly string[] Steps =
    {
        "fill",
        "empty",
        "convert-to-ship",
        "fill-ship",
        "empty-ship",
        "pilot-in",
        "pilot-out",
        "convert-to-station",
        "static-cockpit-fill",
        "share-tensor",
        "end",
    };

    private readonly Stopwatch window = new();
    private readonly List<double> ticks = new(1024);
    private long last;
    private int tick;
    private int step;
    private string lastStep = "start";
    private bool converted;
    private int mismatchesTotal;
    private int notApplied;
    private long comparedTotal;

    private MyCubeGrid platform;
    private MyCubeGrid cockpitGrid;
    private readonly List<MyCubeBlock> filled = new();

    internal static readonly List<long> Busy = new(1024);

    // Probe tick of each grid's last shared inertia tensor recompute, by entity id
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<
        long,
        int
    > TensorTicks = new();
    internal static int CurrentTick;
    internal static long MassTicks;
    internal static int MassCalls;

    private static PropertyInfo optionProperty;
    private static object config;
    private static MethodInfo combineForProbe;
    private static MethodInfo staleBlocksForProbe;

    private static readonly MethodInfo CollectBlockInventories = AccessTools.Method(
        typeof(MyGridShape),
        "CollectBlockInventories"
    );

    private static readonly FieldInfo OriginalMassProperties = AccessTools.Field(
        typeof(MyGridShape),
        "m_originalMassProperties"
    );

    private static readonly FieldInfo MassPropertiesField = AccessTools.Field(
        typeof(MyGridShape),
        "m_massProperties"
    );

    private static readonly MyObjectBuilder_PhysicalObject Iron =
        MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_Ore>("Iron");

    private static int Env(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : fallback;

    public void Init(object gameInstance)
    {
        if (Dir == null)
            return;
        Directory.CreateDirectory(Dir);
        new Harmony("InventoryMassProbe").PatchAll(typeof(Plugin).Assembly);
    }

    public void Dispose() { }

    public void Update()
    {
        if (Dir == null || MySession.Static?.Ready != true)
            return;

        tick++;
        CurrentTick = tick;
        Ticks();

        try
        {
            if (Convert && !converted)
            {
                converted = true;
                var grid = LargestStatic();
                if (grid != null)
                {
                    grid.OnConvertToDynamic();
                    Write("compare.log", $"converted {grid.DisplayName} to a ship\n");
                }
            }

            if (Scenario && tick >= Warmup && (tick - Warmup) % StepTicks == 0)
            {
                if (step <= Steps.Length)
                {
                    Record(lastStep);
                    Compare(lastStep);
                    if (step < Steps.Length)
                    {
                        lastStep = Steps[step];
                        Act(lastStep);
                    }
                    else
                    {
                        Write(
                            "compare.log",
                            $"done mismatches={mismatchesTotal} compared={comparedTotal} not_applied={notApplied}\n"
                        );
                    }
                    step++;
                }
            }
            else if (!Scenario && tick >= Warmup && (tick - Warmup) % Every == 0)
            {
                Compare("pass");
            }
        }
        catch (Exception e)
        {
            Write("compare.log", $"tick {tick} failed: {e}\n");
        }
    }

    private static void Write(string file, string text) =>
        File.AppendAllText(Path.Combine(Dir, file), text);

    private static IEnumerable<MyCubeGrid> Grids() =>
        MyEntities.GetEntities().OfType<MyCubeGrid>().OrderBy(g => g.EntityId).ToList();

    private static MyCubeGrid LargestStatic() =>
        Grids()
            .Where(g => g.IsStatic && g.Physics != null)
            .OrderByDescending(g => g.BlocksCount)
            .FirstOrDefault();

    private static string F(float v) => v.ToString("R", CultureInfo.InvariantCulture);

    private static string V(Vector3 v) => $"{F(v.X)},{F(v.Y)},{F(v.Z)}";

    // Every field of the mass properties, for exact comparison
    private static string Full(HkMassProperties p)
    {
        var m = p.InertiaTensor;
        return string.Join(
            ",",
            new[]
            {
                p.Mass,
                p.Volume,
                p.CenterOfMass.X,
                p.CenterOfMass.Y,
                p.CenterOfMass.Z,
                m.M11,
                m.M12,
                m.M13,
                m.M21,
                m.M22,
                m.M23,
                m.M31,
                m.M32,
                m.M33,
            }.Select(F)
        );
    }

    // ---- option and patch, found by name in the Performance assembly

    private static bool FindPerformance()
    {
        if (optionProperty != null)
            return true;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var common = assembly.GetType("Shared.Plugin.Common", false);
            var patch = assembly.GetType("Shared.Patches.InventoryMassPatch", false);
            if (common == null || patch == null)
                continue;
            config = common
                .GetProperty("Config", BindingFlags.Public | BindingFlags.Static)
                ?.GetValue(null);
            optionProperty = config?.GetType().GetProperty("FixInventoryMass");
            combineForProbe = patch.GetMethod(
                "CombineForProbe",
                BindingFlags.NonPublic | BindingFlags.Static
            );
            staleBlocksForProbe = patch.GetMethod(
                "StaleBlocksForProbe",
                BindingFlags.NonPublic | BindingFlags.Static
            );
            return optionProperty != null && combineForProbe != null;
        }
        return false;
    }

    private static bool OptionOn() => FindPerformance() && (bool)optionProperty.GetValue(config);

    private static string OptionState() =>
        FindPerformance() ? optionProperty.GetValue(config).ToString() : "n/a";

    // ---- tick timing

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
        var n = ticks.Count;
        var busy = Busy.Select(b => b * 1000.0 / Stopwatch.Frequency).OrderBy(b => b).ToList();
        Busy.Clear();
        var m = busy.Count;
        double B(double q) => m == 0 ? 0 : busy[Math.Min(m - 1, (int)(q * m))];
        var massMs = Interlocked.Exchange(ref MassTicks, 0) * 1000.0 / Stopwatch.Frequency;
        var calls = Interlocked.Exchange(ref MassCalls, 0);
        Write(
            "ticks.log",
            string.Format(
                CultureInfo.InvariantCulture,
                "{0:O} tick={1} ticks={2} ups={3:F2} busy_mean_ms={4:F3} busy_p50_ms={5:F3} busy_p99_ms={6:F2} busy_max_ms={7:F2} mass_ms={8:F4} mass_calls={9:F2} option={10}\n",
                DateTime.UtcNow,
                tick,
                n,
                n / secs,
                m == 0 ? 0 : busy.Sum() / m,
                B(0.5),
                B(0.99),
                m == 0 ? 0 : busy[m - 1],
                n == 0 ? 0 : massMs / n,
                n == 0 ? 0 : (double)calls / n,
                OptionState()
            )
        );
        ticks.Clear();
        window.Restart();
    }

    // ---- comparison with the game's computation

    // The grids the game computes, by its own guard
    private static bool Computed(MyCubeGrid grid)
    {
        var rb = grid.Physics?.RigidBody;
        return rb != null && (rb.IsFixed || !rb.IsFixedOrKeyframed);
    }

    private static HkMassProperties Vanilla(
        MyGridShape shape,
        HashSet<MyCubeBlock> blocks,
        out float pilotMass
    )
    {
        var multiplier = 1f / MySession.Static.BlocksInventorySizeMultiplier;
        var array = new HkMassElement[blocks.Count + 1];
        var args = new object[] { blocks, multiplier, array, 0f };
        var count = (int)CollectBlockInventories.Invoke(null, args);
        pilotMass = (float)args[3];
        array[count++] = new HkMassElement
        {
            Properties = (HkMassProperties)OriginalMassProperties.GetValue(shape),
            Tranform = Matrix.Identity,
        };
        HkInertiaTensorComputer.CombineMassProperties(
            new Span<HkMassElement>(array, 0, count),
            out var result
        );
        return result;
    }

    private static bool Same(HkMassProperties a, HkMassProperties b) =>
        a.Mass.Equals(b.Mass)
        && a.Volume.Equals(b.Volume)
        && a.CenterOfMass.Equals(b.CenterOfMass)
        && a.InertiaTensor.Equals(b.InertiaTensor);

    // Performance skips all its patches when another plugin changed a method it checks, so the
    // option can be on while nothing is patched in. Comparing then would only compare the probe's
    // own cache with the game.
    private static bool PatchApplied() =>
        Harmony
            .GetPatchInfo(AccessTools.Method(typeof(MyGridShape), "UpdateMassFromInventories"))
            ?.Prefixes.Any(p => p.PatchMethod.DeclaringType?.Name == "InventoryMassPatch") == true;

    private void Compare(string label)
    {
        if (!OptionOn())
            return;
        if (!PatchApplied())
        {
            notApplied++;
            Write(
                "compare.log",
                $"NOT APPLIED tick={tick} step={label}: InventoryMassPatch is not patched in, see the Performance log for conflicting code changes\n"
            );
            return;
        }

        int grids = 0,
            blocks = 0,
            mismatches = 0;
        foreach (var grid in Grids())
        {
            if (!Computed(grid))
                continue;
            var shape = grid.Physics.Shape;
            if (staleBlocksForProbe != null)
            {
                var stale = (List<string>)staleBlocksForProbe.Invoke(null, new object[] { shape });
                foreach (var line in stale)
                    Write("compare.log", $"STALE tick={tick} step={label} {line}\n");
            }
            var args = new object[] { shape, 0f };
            var patched = (HkMassProperties)combineForProbe.Invoke(null, args);
            var vanilla = Vanilla(shape, grid.Inventories, out var vanillaPilot);
            grids++;
            blocks += grid.Inventories.Count;
            if (!Same(patched, vanilla) || !((float)args[1]).Equals(vanillaPilot))
            {
                mismatches++;
                Write(
                    "compare.log",
                    $"MISMATCH tick={tick} step={label} grid={grid.DisplayName} static={grid.IsStatic} patched={F(patched.Mass)}@{V(patched.CenterOfMass)} vanilla={F(vanilla.Mass)}@{V(vanilla.CenterOfMass)} pilot={F((float)args[1])}/{F(vanillaPilot)}\n"
                );
            }
        }
        mismatchesTotal += mismatches;
        comparedTotal += grids;
        Write(
            "compare.log",
            $"compare tick={tick} step={label} grids={grids} inventory_blocks={blocks} mismatches={mismatches}\n"
        );
    }

    // ---- scenario

    private void Record(string label)
    {
        var sb = new StringBuilder();
        foreach (var grid in Grids())
        {
            var physics = grid.Physics;
            if (physics?.RigidBody == null)
                continue;
            var rb = physics.RigidBody;
            var shapeMass = (HkMassProperties)MassPropertiesField.GetValue(physics.Shape);
            var inventoryMass = grid.Inventories.Sum(b =>
                Enumerable
                    .Range(0, b.InventoryCount)
                    .Sum(i => (double)b.GetInventory(i).CurrentMass)
            );
            var inertia = rb.InertiaTensor;
            TensorTicks.TryGetValue(grid.EntityId, out var tensorTick);
            sb.Append(
                string.Join(
                    "\t",
                    label,
                    tick.ToString(CultureInfo.InvariantCulture),
                    grid.EntityId.ToString(CultureInfo.InvariantCulture),
                    grid.DisplayName,
                    grid.IsStatic ? "static" : "ship",
                    inventoryMass.ToString("R", CultureInfo.InvariantCulture),
                    F(physics.Mass),
                    V(rb.CenterOfMassLocal),
                    V(new Vector3(inertia.M11, inertia.M22, inertia.M33)),
                    F(shapeMass.Mass),
                    V(shapeMass.CenterOfMass),
                    F(grid.GetCurrentMass()),
                    Full(shapeMass),
                    tensorTick.ToString(CultureInfo.InvariantCulture)
                )
            );
            sb.Append('\n');
        }
        Write("steps.tsv", sb.ToString());
    }

    private void Act(string name)
    {
        platform ??= LargestStatic();
        cockpitGrid ??= Grids()
            .FirstOrDefault(g => !g.IsStatic && g.GetFatBlocks().OfType<MyCockpit>().Any());

        switch (name)
        {
            case "fill":
                Fill(Grids().Where(g => g != cockpitGrid));
                break;
            case "empty":
            case "empty-ship":
                Empty();
                break;
            case "convert-to-ship":
                platform?.OnConvertToDynamic();
                break;
            case "fill-ship":
                Fill(new[] { platform });
                break;
            case "convert-to-station":
                if (platform != null)
                {
                    platform.Physics.LinearVelocity = Vector3.Zero;
                    platform.Physics.AngularVelocity = Vector3.Zero;
                    platform.ConvertToStatic();
                }
                break;
            case "static-cockpit-fill":
                if (cockpitGrid != null)
                {
                    cockpitGrid.Physics.LinearVelocity = Vector3.Zero;
                    cockpitGrid.Physics.AngularVelocity = Vector3.Zero;
                    cockpitGrid.ConvertToStatic();
                    Fill(new[] { cockpitGrid });
                }
                break;
            case "share-tensor":
                ShareTensor();
                break;
            case "pilot-in":
                Pilot(true);
                break;
            case "pilot-out":
                Pilot(false);
                break;
        }
        Write("compare.log", $"step {name} at tick {tick}\n");
    }

    // 1000 kg of iron ore into the first five inventory blocks of each grid
    private void Fill(IEnumerable<MyCubeGrid> grids)
    {
        filled.Clear();
        foreach (var grid in grids)
        {
            if (grid == null)
                continue;
            foreach (var block in grid.Inventories.OrderBy(b => b.EntityId).Take(5))
            {
                var inventory = block.GetInventory(0);
                if (inventory == null)
                    continue;
                // Iron ore is 1 kg per unit
                if (inventory.AddItems(1000, Iron))
                    filled.Add(block);
            }
        }
    }

    private void Empty()
    {
        foreach (var block in filled)
            block.GetInventory(0)?.RemoveItemsOfType(1000, Iron);
        filled.Clear();
    }

    private void ShareTensor()
    {
        if (cockpitGrid == null)
            return;
        MySession.Static.Settings.EnableShareInertiaTensor = true;
        var share = AccessTools.Property(
            typeof(MyMechanicalConnectionBlockBase),
            "ShareInertiaTensor"
        );
        foreach (var grid in Grids())
        foreach (var block in grid.GetFatBlocks().OfType<MyMechanicalConnectionBlockBase>())
        {
            if (block.CubeGrid == cockpitGrid || block.TopGrid == cockpitGrid)
                share.SetValue(block, true);
        }
    }

    private void Pilot(bool enter)
    {
        var character = MySession.Static.LocalCharacter;
        var cockpit = cockpitGrid?.GetFatBlocks().OfType<MyCockpit>().FirstOrDefault();
        if (character == null || cockpit == null)
        {
            Write("compare.log", "no local character or cockpit, pilot step skipped\n");
            return;
        }
        if (enter)
            cockpit.AttachPilot(character, 0);
        else
            cockpit.RemovePilot();
        Write("compare.log", $"pilot seated: {cockpit.Pilot != null}\n");
    }
}

[HarmonyPatch(typeof(MySession), nameof(MySession.Update))]
internal static class SessionUpdateTiming
{
    private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void Postfix(long __state) =>
        Plugin.Busy.Add(Stopwatch.GetTimestamp() - __state);
}

[HarmonyPatch(typeof(MyCubeGrid), "UpdateInventoryMass")]
internal static class InventoryMassTiming
{
    private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void Postfix(long __state)
    {
        Interlocked.Add(ref Plugin.MassTicks, Stopwatch.GetTimestamp() - __state);
        Interlocked.Increment(ref Plugin.MassCalls);
    }
}

[HarmonyPatch(typeof(MyGridShape), "SetSharedTensorST")]
internal static class SharedTensorTick
{
    private static readonly AccessTools.FieldRef<MyGridShape, MyCubeGrid> Grid =
        AccessTools.FieldRefAccess<MyGridShape, MyCubeGrid>("m_grid");

    private static void Postfix(MyGridShape __instance) =>
        Plugin.TensorTicks[Grid(__instance).EntityId] = Plugin.CurrentTick;
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Entities.Planet;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using Sandbox.ModAPI.Interfaces;
using VRage;
using VRage.Game;
using VRage.Game.ObjectBuilders.ComponentSystem;
using VRage.ObjectBuilders;
using VRage.Plugins;
using VRageMath;

namespace OreProbe;

// Test probe for SE-1607 on an offline client, .NET 10 only. Once the world is ready:
//  1. At Earth surface spots and asteroid centers, for 50, 150 and 250 m, runs the ore detector
//     query of a fresh MyOreDetectorComponent with the Performance plugin's FixOreDetector off
//     (vanilla) and on, and compares the deposit cells, the cells read, the job time and the
//     marker distances. Lines in compare.tsv.
//  2. Rotates an asteroid and compares where the markers land.
// ORE_PROBE_DIR gets probe.log (ending in DONE), compare.tsv and summary.txt (PASS or FAIL lines).
public class Plugin : IPlugin
{
    public void Init(object gameInstance)
    {
        Probe.Install();
        Probe.Log("loaded");
    }

    public void Update() => Probe.Tick();

    public void Dispose() { }
}

public static class Probe
{
    private static readonly string Dir = Environment.GetEnvironmentVariable("ORE_PROBE_DIR") ?? ".";
    private static IEnumerator script;
    private static bool done;

    // Counters of the patched game methods
    private static long cellsRead;
    private static long jobTicks;
    private static long jobs;

    [ThreadStatic]
    private static long jobStart;
    private static readonly List<(long detector, double time)> JobStarts = new();

    private static readonly Type QueryType = AccessTools.TypeByName(
        "Sandbox.Game.Entities.Cube.MyDepositQuery"
    );
    private static readonly Type GroupType = AccessTools.TypeByName(
        "Sandbox.Game.Entities.Cube.MyOreDepositGroup"
    );
    private static readonly PropertyInfo DetectorIdProperty = AccessTools.Property(
        QueryType,
        "DetectorId"
    );
    private static readonly FieldInfo GroupsField = AccessTools.Field(
        typeof(MyOreDetectorComponent),
        "m_depositGroupsByEntity"
    );
    private static readonly FieldInfo TasksField = AccessTools.Field(GroupType, "m_tasksRunning");
    private static readonly PropertyInfo DepositsProperty = AccessTools.Property(
        GroupType,
        "Deposits"
    );
    private static readonly MethodInfo UpdateDeposits = AccessTools.Method(
        GroupType,
        "UpdateDeposits"
    );

    private static readonly List<string> Summary = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    public static void Log(string text)
    {
        Directory.CreateDirectory(Dir);
        File.AppendAllText(Path.Combine(Dir, "probe.log"), $"{DateTime.UtcNow:HH:mm:ss} {text}\n");
    }

    private static void Check(string name, bool ok, string detail)
    {
        var line = $"{(ok ? "PASS" : "FAIL")} {name}: {detail}";
        Summary.Add(line);
        Log(line);
    }

    public static void Install()
    {
        var harmony = new Harmony("OreProbe");
        harmony.Patch(
            AccessTools.Method(QueryType, "ParallelTasks.IWork.DoWork"),
            prefix: new HarmonyMethod(typeof(Probe), nameof(DoWorkPrefix)),
            postfix: new HarmonyMethod(typeof(Probe), nameof(DoWorkPostfix))
        );
        harmony.Patch(
            AccessTools.Method(QueryType, "ProcessCell"),
            prefix: new HarmonyMethod(typeof(Probe), nameof(ProcessCellPrefix))
        );
    }

    private static void DoWorkPrefix(object __instance)
    {
        jobStart = Stopwatch.GetTimestamp();
        var detector = (long)DetectorIdProperty.GetValue(__instance);
        lock (JobStarts)
            JobStarts.Add((detector, Clock.Elapsed.TotalSeconds));
    }

    private static void DoWorkPostfix()
    {
        Interlocked.Add(ref jobTicks, Stopwatch.GetTimestamp() - jobStart);
        Interlocked.Increment(ref jobs);
    }

    private static void ProcessCellPrefix() => Interlocked.Increment(ref cellsRead);

    public static void Tick()
    {
        if (done || MySession.Static?.Ready != true)
            return;
        try
        {
            script ??= Script();
            if (!script.MoveNext())
                Finish();
        }
        catch (Exception e)
        {
            Log("ERROR " + e);
            Check("probe", false, e.Message);
            Finish();
        }
    }

    private static void Finish()
    {
        done = true;
        File.WriteAllLines(Path.Combine(Dir, "summary.txt"), Summary);
        Log("DONE");
    }

    #region Performance plugin

    private static object performanceConfig;
    private static PropertyInfo fixProperty;

    private static void FindPerformance()
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var type = assembly.GetType("ClientPlugin.Config");
            if (type == null || assembly.GetType("Shared.Patches.OreQuery") == null)
                continue;
            performanceConfig = type.GetField("Current", BindingFlags.Public | BindingFlags.Static)
                .GetValue(null);
            fixProperty = type.GetProperty("FixOreDetector");
            return;
        }
        throw new Exception("Performance client plugin with OreQuery not loaded");
    }

    private static bool Patched() =>
        Harmony
            .GetPatchInfo(UpdateDeposits)
            ?.Prefixes.Any(p => p.PatchMethod.DeclaringType?.Name == "MyOreDepositGroupPatch")
        == true;

    private static IEnumerable SetFix(bool on)
    {
        fixProperty.SetValue(performanceConfig, on);
        for (var i = 0; i < 3; i++)
            yield return null;
        if (Patched() != on)
            throw new Exception(
                $"FixOreDetector={on} but the patch is {(Patched() ? "applied" : "not applied")}"
            );
    }

    #endregion

    #region Queries

    private sealed class Deposit
    {
        public string Key;
        public bool InRange;
        public string Materials;
        public double MaxDistance;
        public List<(string ore, Vector3D position)> Ores = new();
    }

    private sealed class Run
    {
        public long Cells;
        public double JobMs;
        public double WallMs;
        public Dictionary<string, Deposit> Deposits = new();
    }

    private static int nextDetectorId = 1607000;

    // A fresh detector component's query at the point, as an ore detector block runs it
    private static IEnumerable Query(Vector3D point, float range, Run run)
    {
        var component = new MyOreDetectorComponent { DetectionRadius = range };
        Interlocked.Exchange(ref cellsRead, 0);
        Interlocked.Exchange(ref jobTicks, 0);
        var started = Stopwatch.GetTimestamp();
        component.Update(point, nextDetectorId++, checkControl: false);
        var groups = ((IDictionary)GroupsField.GetValue(component)).Values.Cast<object>().ToList();
        for (var frame = 0; groups.Any(g => (int)TasksField.GetValue(g) != 0); frame++)
        {
            if (frame > 1800)
                throw new Exception("query did not finish in 30 s");
            yield return null;
        }

        run.WallMs = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
        run.Cells = Interlocked.Read(ref cellsRead);
        run.JobMs = Interlocked.Read(ref jobTicks) * 1000.0 / Stopwatch.Frequency;
        foreach (var group in groups)
        foreach (MyEntityOreDeposit deposit in (IEnumerable)DepositsProperty.GetValue(group))
        {
            var voxelMap = deposit.VoxelMap;
            var d = new Deposit
            {
                Key = $"{voxelMap.EntityId}:{deposit.CellCoord}",
                InRange = Touches(voxelMap, point, range, deposit.CellCoord),
                Materials = string.Join(
                    ",",
                    deposit.Materials.Select(m => m.Material.Id.SubtypeName).OrderBy(s => s)
                ),
            };
            foreach (var data in deposit.Materials)
            {
                // MyEntityOreDeposit.Data.ComputeWorldPosition
                var position =
                    voxelMap.PositionComp.GetPosition()
                    - (Vector3D)voxelMap.StorageMin
                    + data.AverageLocalPosition;
                d.Ores.Add((data.Material.MinedOre, position));
                d.MaxDistance = Math.Max(d.MaxDistance, Vector3D.Distance(position, point));
            }
            run.Deposits[d.Key] = d;
        }

        component.Clear();
    }

    // Whether the cell has a voxel within the range, in the voxel map's own frame
    private static bool Touches(MyVoxelBase voxelMap, Vector3D point, double range, Vector3I cell)
    {
        var c =
            Vector3D.Transform(point, voxelMap.PositionComp.WorldMatrixNormalizedInv)
            + voxelMap.SizeInMetresHalf
            + voxelMap.StorageMin;
        double Axis(int i, double p)
        {
            var low = i * 32.0;
            return p < low ? low - p
                : p > low + 32 ? p - low - 32
                : 0;
        }
        var dx = Axis(cell.X, c.X);
        var dy = Axis(cell.Y, c.Y);
        var dz = Axis(cell.Z, c.Z);
        return dx * dx + dy * dy + dz * dz <= range * range;
    }

    private static IEnumerable Measure(Vector3D point, float range, bool patched, List<Run> runs)
    {
        foreach (var _ in SetFix(patched))
            yield return null;
        for (var rep = 0; rep < 3; rep++)
        {
            var run = new Run();
            foreach (var _ in Query(point, range, run))
                yield return null;
            runs.Add(run);
        }
    }

    // Repetitions of each timed query, ORE_PROBE_REPS (at least 5 for final numbers)
    private static readonly int Reps = Math.Max(
        1,
        int.TryParse(Environment.GetEnvironmentVariable("ORE_PROBE_REPS"), out var reps) ? reps : 3
    );

    // Vanilla and patched queries interleaved, the order alternating every repetition, so a
    // change in the machine's load hits both alike
    private static IEnumerable Interleaved(
        Vector3D point,
        float range,
        List<Run> vanillaRuns,
        List<Run> patchedRuns
    )
    {
        for (var rep = 0; rep < Reps; rep++)
            foreach (var patched in rep % 2 == 0 ? new[] { false, true } : new[] { true, false })
            {
                foreach (var _ in SetFix(patched))
                    yield return null;
                var run = new Run();
                foreach (var _ in Query(point, range, run))
                    yield return null;
                (patched ? patchedRuns : vanillaRuns).Add(run);
            }
    }

    // ORE_PROBE_TIMING_ONLY=1: only the comparisons, for timing runs
    private static readonly bool TimingOnly =
        Environment.GetEnvironmentVariable("ORE_PROBE_TIMING_ONLY") == "1";

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted[sorted.Count / 2];
    }

    private static string F(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);

    // Half the box diagonal of a cell: the farthest an ore of a cell touching the sphere can be
    private const double CellReach = 32 * 1.7320508;

    private static IEnumerable Compare(
        string place,
        Vector3D point,
        float range,
        StringBuilder table
    )
    {
        var vanillaRuns = new List<Run>();
        var patchedRuns = new List<Run>();
        foreach (var _ in Interleaved(point, range, vanillaRuns, patchedRuns))
            yield return null;

        var vanilla = vanillaRuns.Last().Deposits;
        var patched = patchedRuns.Last().Deposits;
        var missing = vanilla.Values.Where(d => d.InRange && !patched.ContainsKey(d.Key)).ToList();
        var extra = patched.Keys.Count(k => !vanilla.ContainsKey(k));
        var outside = patched.Values.Count(d => !d.InRange);
        var changed = patched.Values.Count(d =>
            vanilla.TryGetValue(d.Key, out var v) && v.Materials != d.Materials
        );
        var vanillaFar = vanilla.Values.Count(d => d.MaxDistance > range + CellReach);
        var vanillaMax = vanilla.Count == 0 ? 0 : vanilla.Values.Max(d => d.MaxDistance);
        var patchedMax = patched.Count == 0 ? 0 : patched.Values.Max(d => d.MaxDistance);
        // Reruns must agree
        var stable =
            vanillaRuns.All(r => r.Deposits.Count == vanilla.Count)
            && patchedRuns.All(r => r.Deposits.Count == patched.Count);

        table
            .Append(
                string.Join(
                    "\t",
                    place,
                    range,
                    vanillaRuns[0].Cells,
                    patchedRuns[0].Cells,
                    F(vanillaRuns.Min(r => r.JobMs)),
                    F(Median(vanillaRuns.Select(r => r.JobMs))),
                    F(patchedRuns.Min(r => r.JobMs)),
                    F(Median(patchedRuns.Select(r => r.JobMs))),
                    F(Median(vanillaRuns.Select(r => r.WallMs))),
                    F(Median(patchedRuns.Select(r => r.WallMs))),
                    vanilla.Count,
                    vanilla.Values.Count(d => d.InRange),
                    patched.Count,
                    missing.Count,
                    extra,
                    outside,
                    changed,
                    F(vanillaMax),
                    F(patchedMax),
                    vanillaFar
                )
            )
            .Append('\n');
        File.WriteAllText(Path.Combine(Dir, "compare.tsv"), table.ToString());

        Check(
            $"{place} {range} m",
            missing.Count == 0
                && outside == 0
                && changed == 0
                && stable
                && patchedMax <= range + CellReach,
            $"deposit cells vanilla {vanilla.Count} (in range {vanilla.Values.Count(d => d.InRange)}), patched {patched.Count}, missing {missing.Count}, extra {extra}, outside {outside}, changed {changed}, stable {stable}; cells read {vanillaRuns[0].Cells} -> {patchedRuns[0].Cells}; farthest marker {F(vanillaMax)} -> {F(patchedMax)} m"
        );
        lastPatched = patched;
    }

    private static Dictionary<string, Deposit> lastPatched;

    #endregion

    private static IEnumerator Script()
    {
        Log("world ready");
        FindPerformance();
        // Procedural asteroids appear around the player in the first seconds
        for (var i = 0; i < 600; i++)
            yield return null;

        var table = new StringBuilder(
            "place\trange\tcells_vanilla\tcells_patched\tjob_ms_vanilla_min\tjob_ms_vanilla_median\tjob_ms_patched_min\tjob_ms_patched_median\twall_ms_vanilla\twall_ms_patched\tdeposits_vanilla\tdeposits_vanilla_in_range\tdeposits_patched\tmissing\textra\toutside\tchanged\tfarthest_vanilla\tfarthest_patched\tvanilla_markers_past_reach\n"
        );

        var spots = EarthSpots();

        var asteroids = MyEntities
            .GetEntities()
            .OfType<MyVoxelMap>()
            .Where(v => v.Storage != null)
            .OrderByDescending(v => v.Storage.Size.Volume())
            .Take(3)
            .ToList();
        Log(
            $"asteroids loaded: {MyEntities.GetEntities().OfType<MyVoxelMap>().Count()}, using {asteroids.Count}"
        );
        for (var i = 0; i < Math.Min(2, asteroids.Count); i++)
            spots.Add(($"asteroid{i}", asteroids[i].PositionComp.GetPosition()));

        foreach (var (name, point) in spots)
        foreach (var range in new[] { 50f, 150f, 250f })
        {
            foreach (var _ in Compare(name, point, range, table))
                yield return null;
        }

        // A rotated asteroid: vanilla places the box along the world axes
        if (asteroids.Count > 0 && !TimingOnly)
        {
            var asteroid = asteroids.Last();
            var original = asteroid.WorldMatrix;
            var rotated = MatrixD.CreateRotationX(0.6) * MatrixD.CreateRotationY(0.8);
            rotated.Translation = original.Translation;
            asteroid.PositionComp.SetWorldMatrix(ref rotated);
            // Off the center, where the world-axis box and the rotated one differ most
            var point = original.Translation + rotated.Right * 100 + rotated.Up * 60;
            Log(
                $"rotation applied: right {asteroid.WorldMatrix.Right} (was {original.Right}), corner {asteroid.PositionLeftBottomCorner}, size {asteroid.SizeInMetres}"
            );
            var runs = new List<Run>();
            foreach (var _ in Measure(point, 150f, false, runs))
                yield return null;
            var vanilla = runs.Last().Deposits.Values.ToList();
            runs.Clear();
            foreach (var _ in Measure(point, 150f, true, runs))
                yield return null;
            var patched = runs.Last().Deposits.Values.ToList();
            asteroid.PositionComp.SetWorldMatrix(ref original);
            // In range: the cell has a voxel within 150 m in the asteroid's own frame
            var vanillaIn = vanilla.Where(d => d.InRange).Select(d => d.Key).ToHashSet();
            var patchedKeys = patched.Select(d => d.Key).ToHashSet();
            Check(
                "rotated asteroid 150 m",
                vanillaIn.IsSubsetOf(patchedKeys) && patched.All(d => d.InRange),
                $"vanilla {vanilla.Count} deposit cells, {vanillaIn.Count} in range, {vanilla.Count(d => d.MaxDistance > 150 + CellReach)} with markers past reach; patched {patched.Count}, all in range {patched.All(d => d.InRange)}"
            );
        }
    }

    private static MyPlanet Earth() =>
        MyPlanets
            .GetPlanets()
            .FirstOrDefault(p => p.Generator?.Id.SubtypeName?.StartsWith("Earth") == true)
        ?? throw new Exception("no Earth planet");

    // The same six points 2 m over Earth's surface in every run of the same world
    private static List<(string, Vector3D)> EarthSpots()
    {
        var earth = Earth();
        var spots = new List<(string, Vector3D)>();
        var random = new Random(1607);
        for (var i = 0; i < 6; i++)
        {
            var dir = Vector3D.Normalize(
                new Vector3D(
                    random.NextDouble() - 0.5,
                    random.NextDouble() - 0.5,
                    random.NextDouble() - 0.5
                )
            );
            var center = earth.PositionComp.GetPosition();
            var surface = earth.GetClosestSurfacePointGlobal(
                center + dir * earth.MaximumRadius * 1.2
            );
            spots.Add(($"earth{i}", surface + Vector3D.Normalize(surface - center) * 2));
        }
        return spots;
    }
}

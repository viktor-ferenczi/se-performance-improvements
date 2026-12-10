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

// Test probe for SE-1607 and DIS-0151 on an offline client, .NET 10 only. Once the world is ready:
//  1. At Earth surface spots and asteroid centers, for 50, 150 and 250 m, runs the ore detector
//     query of a fresh MyOreDetectorComponent with the Performance plugin's FixOreDetector off
//     (vanilla) and on, and compares the deposit cells, the cells read, the job time and the
//     marker distances. Lines in compare.tsv.
//  2. Rotates an asteroid and compares where the markers land.
//  3. Builds an ore detector with a battery at the richest Earth spot, sets its "OreGpsLines"
//     property as a script would, and checks the GPS lines in its custom info, the query period,
//     the mod storage and the trimming.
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
            script ??=
                Sync.IsDedicated ? ServerScript()
                : Sync.IsServer ? Script()
                : ClientScript();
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
    private static PropertyInfo gpsProperty;

    // What the game last put on the clipboard: the platform setter is watched, the same one the
    // GPS screen's own copy button calls. Reading the OS clipboard back isn't reliable headless.
    private static string clipboard;

    private static void WatchClipboard()
    {
        var system = VRage.MyVRage.Platform.System;
        var map = system.GetType().GetInterfaceMap(typeof(VRage.IVRageSystem));
        var setter = map.TargetMethods[
            Array.FindIndex(map.InterfaceMethods, m => m.Name == "set_Clipboard")
        ];
        new Harmony("OreProbe.Clipboard").Patch(
            setter,
            // First: LinuxCompat's own prefix on this setter returns false, which skips later prefixes
            prefix: new HarmonyMethod(typeof(Probe), nameof(ClipboardPrefix))
            {
                priority = Priority.First,
            }
        );
    }

    private static void ClipboardPrefix(string __0) => clipboard = __0;

    private static Sandbox.Game.Gui.ITerminalControl Control(string id) =>
        Sandbox
            .Game.Gui.MyTerminalControlFactory.GetControls(typeof(MyOreDetector))
            .FirstOrDefault(c => c.Id == id);

    private static bool Stored(MyOreDetector detector) =>
        detector
            .GetObjectBuilderCubeBlock(true)
            .ComponentContainer?.Components.Select(c => c.Component)
            .OfType<MyObjectBuilder_ModStorageComponent>()
            .Any(c =>
                c.Storage.Dictionary.ContainsKey(new Guid("6f1c2a5e-0b1d-4a57-9d47-3e1607d15151"))
            ) == true;

    // Presses the "Copy ore GPS" button and returns what went to the clipboard
    private static string PressCopy(MyOreDetector detector)
    {
        clipboard = null;
        var button = (Sandbox.Game.Gui.MyTerminalControlButton<MyOreDetector>)Control("CopyOreGps");
        if (button.Enabled(detector))
            button.Action(detector);
        return clipboard;
    }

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
            gpsProperty = type.GetProperty("OreDetectorGps");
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
        WatchClipboard();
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

        string richSpotName = null;
        var richSpot = Vector3D.Zero;
        var richCount = -1;
        foreach (var (name, point) in spots)
        foreach (var range in new[] { 50f, 150f, 250f })
        {
            foreach (var _ in Compare(name, point, range, table))
                yield return null;
            if (range == 150f && name.StartsWith("earth") && lastPatched.Count > richCount)
            {
                richCount = lastPatched.Count;
                richSpot = point;
                richSpotName = name;
            }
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

        if (TimingOnly)
            yield break;
        foreach (var step in GpsTest(richSpotName, richSpot))
            yield return step;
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

    private static Vector3D SharedSpot(out Vector3D up)
    {
        var name = Environment.GetEnvironmentVariable("ORE_PROBE_SPOT") ?? "earth0";
        var spot = EarthSpots().First(s => s.Item1 == name).Item2;
        up = Vector3D.Normalize(spot - Earth().PositionComp.GetPosition());
        return spot;
    }

    #region Multiplayer

    // Dedicated server: builds detectors A (5 lines, set here), B and C (owned by someone else)
    // at ORE_PROBE_SPOT once a player is in, then follows what the client does to B and C
    private static IEnumerator ServerScript()
    {
        Log("world ready (server)");
        var spot = SharedSpot(out var up);
        for (
            var frame = 0;
            !MySession
                .Static.Players.GetOnlinePlayers()
                .Any(p => p.Character != null && !p.Character.IsDead);
            frame++
        )
        {
            if (frame > 60 * 900)
                throw new Exception("no player joined in 15 minutes");
            yield return null;
        }
        Log("player in world");

        var side = Vector3D.CalculatePerpendicularVector(up);
        var other = MySession.Static.Players.CreateNewIdentity("OreProbeOther").IdentityId;
        // A belongs to the player and carries a script that reads its lines
        var player = MySession.Static.Players.GetOnlinePlayers().First().Identity.IdentityId;
        var a = Spawn(
            "OreProbeA",
            spot + up * 6,
            up,
            player,
            MyOwnershipShareModeEnum.All,
            ReaderScript
        );
        var b = Spawn("OreProbeB", spot + up * 6 + side * 12, up, 0, MyOwnershipShareModeEnum.All);
        var c = Spawn(
            "OreProbeC",
            spot + up * 6 + side * 24,
            up,
            other,
            MyOwnershipShareModeEnum.None
        );
        for (var i = 0; i < 120; i++)
            yield return null;
        var da = Detector(a);
        var db = Detector(b);
        var dc = Detector(c);
        Property(da).SetValue(da, 5f);
        Log("grids ready");

        var lines = new List<string>();
        for (var frame = 0; frame < 60 * 30 && (lines = GpsLines(da)).Count == 0; frame++)
            yield return null;
        Check("server A lines", lines.Count is >= 1 and <= 5, $"{lines.Count} lines on the server");

        var pb = a.GetFatBlocks()
            .OfType<Sandbox.Game.Entities.Blocks.MyProgrammableBlock>()
            .Single();
        var read = new List<string>();
        for (var frame = 0; frame < 60 * 30; frame++)
        {
            read = pb.CustomData.Split('\n').Where(l => l.StartsWith("GPS:")).ToList();
            if (read.Count != 0 && read.SequenceEqual(GpsLines(da)))
                break;
            yield return null;
        }
        Check(
            "PB reads the lines",
            read.Count != 0 && read.SequenceEqual(GpsLines(da)),
            $"the script copied {read.Count} GPS lines of {GpsLines(da).Count}; PB working {pb.IsWorking}, detailed info '{pb.DetailedInfo.ToString().Trim()}'"
        );

        for (var frame = 0; Property(db).GetValue(db) != 4f; frame++)
        {
            if (frame > 60 * 600)
                throw new Exception("B never got 4 lines from the client");
            yield return null;
        }
        Check("server took the client's B=4", true, "");
        for (var frame = 0; Property(db).GetValue(db) != 0f; frame++)
        {
            if (frame > 60 * 300)
                throw new Exception("B never went back to 0");
            yield return null;
        }
        Check("server took the client's B=0", true, "");
        Check(
            "server refused C",
            Property(dc).GetValue(dc) == 0f && GpsLines(dc).Count == 0,
            $"C {Property(dc).GetValue(dc)}"
        );
    }

    // Client of the dedicated server: goes to the spot and checks the synced lines and slider
    private static IEnumerator ClientScript()
    {
        Log("world ready (client)");
        WatchClipboard();
        for (
            var frame = 0;
            MySession.Static.LocalCharacter == null || MySession.Static.LocalCharacter.IsDead;
            frame++
        )
        {
            if (frame > 60 * 900)
                throw new Exception("no character in 15 minutes");
            yield return null;
        }

        var spot = SharedSpot(out var up);
        MyOreDetector da = null,
            db = null,
            dc = null;
        for (var frame = 0; da == null || db == null || dc == null; frame++)
        {
            if (frame % 600 == 0)
                MyMultiplayer.TeleportControlledEntity(
                    spot + up * 8 - Vector3D.CalculatePerpendicularVector(up) * 15
                );
            if (frame > 60 * 600)
                throw new Exception("the detector grids never showed up");
            var grids = MyEntities.GetEntities().OfType<MyCubeGrid>().ToList();
            da = grids
                .FirstOrDefault(g => g.DisplayName == "OreProbeA")
                ?.GetFatBlocks()
                .OfType<MyOreDetector>()
                .FirstOrDefault();
            db = grids
                .FirstOrDefault(g => g.DisplayName == "OreProbeB")
                ?.GetFatBlocks()
                .OfType<MyOreDetector>()
                .FirstOrDefault();
            dc = grids
                .FirstOrDefault(g => g.DisplayName == "OreProbeC")
                ?.GetFatBlocks()
                .OfType<MyOreDetector>()
                .FirstOrDefault();
            yield return null;
        }
        Log("grids visible");

        var lines = new List<string>();
        for (var frame = 0; frame < 60 * 60 && (lines = GpsLines(da)).Count == 0; frame++)
            yield return null;
        Check(
            "client sees A",
            Property(da).GetValue(da) == 5f && lines.Count is >= 1 and <= 5,
            $"A {Property(da).GetValue(da)}, {lines.Count} lines; first {lines.FirstOrDefault()}"
        );
        var control = Sandbox
            .Game.Gui.MyTerminalControlFactory.GetControls(typeof(MyOreDetector))
            .FirstOrDefault(c => c.Id == "OreGpsLines");
        Check(
            "slider shown",
            control != null && control.IsVisible(da),
            $"control {(control == null ? "missing" : "visible " + control.IsVisible(da))}"
        );

        var copied = PressCopy(da);
        Check(
            "client copy button",
            copied != null
                && copied.Split('\n').Where(l => l.Length != 0).SequenceEqual(GpsLines(da)),
            $"{copied?.Split('\n').Count(l => l.Length != 0) ?? 0} lines to the clipboard, {GpsLines(da).Count} shown"
        );

        Property(db).SetValue(db, 4f);
        for (var frame = 0; frame < 60 * 60 && (lines = GpsLines(db)).Count == 0; frame++)
            yield return null;
        Check("client set B", lines.Count is >= 1 and <= 4, $"{lines.Count} lines");

        Property(dc).SetValue(dc, 4f);
        for (var frame = 0; frame < 60 * 15; frame++)
            yield return null;
        Check(
            "client refused C",
            Property(dc).GetValue(dc) == 0f && GpsLines(dc).Count == 0,
            $"C {Property(dc).GetValue(dc)}, {GpsLines(dc).Count} lines"
        );

        Property(db).SetValue(db, 0f);
        for (var frame = 0; frame < 60 * 15 && GpsLines(db).Count != 0; frame++)
            yield return null;
        Check("client cleared B", GpsLines(db).Count == 0, $"{GpsLines(db).Count} lines");
        // The server checks B=0 before it stops
        for (var frame = 0; frame < 60 * 10; frame++)
            yield return null;
    }

    private static MyCubeGrid Spawn(
        string name,
        Vector3D position,
        Vector3D up,
        long owner,
        MyOwnershipShareModeEnum share,
        string program = null
    )
    {
        var grid = new MyObjectBuilder_CubeGrid
        {
            GridSizeEnum = MyCubeSize.Large,
            IsStatic = true,
            PersistentFlags = MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.Enabled,
            PositionAndOrientation = new MyPositionAndOrientation(
                MatrixD.CreateWorld(position, Vector3D.CalculatePerpendicularVector(up), up)
            ),
            CreatePhysics = true,
            DisplayName = name,
        };
        grid.CubeBlocks.Add(
            new MyObjectBuilder_BatteryBlock
            {
                SubtypeName = "LargeBlockBatteryBlock",
                Min = new SerializableVector3I(0, 0, 0),
                IntegrityPercent = 1,
                BuildPercent = 1,
                Owner = owner,
                ShareMode = share,
                CurrentStoredPower = 3f,
                MaxStoredPower = 3f,
                Enabled = true,
                ProducerEnabled = true,
            }
        );
        grid.CubeBlocks.Add(
            new MyObjectBuilder_OreDetector
            {
                SubtypeName = "LargeOreDetector",
                Min = new SerializableVector3I(0, 0, 1),
                IntegrityPercent = 1,
                BuildPercent = 1,
                Owner = owner,
                ShareMode = share,
                Enabled = true,
                DetectionRadius = 150f,
            }
        );
        if (program != null)
            grid.CubeBlocks.Add(
                new MyObjectBuilder_MyProgrammableBlock
                {
                    SubtypeName = "LargeProgrammableBlock",
                    Min = new SerializableVector3I(1, 0, 0),
                    IntegrityPercent = 1,
                    BuildPercent = 1,
                    Owner = owner,
                    ShareMode = share,
                    Enabled = true,
                    Program = program,
                }
            );
        MyEntities.RemapObjectBuilder(grid);
        return (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(grid, false);
    }

    // A script as a player would write it: copies the ore detector's custom info into its own
    // custom data every 100 frames
    private const string ReaderScript =
        @"
List<IMyOreDetector> detectors = new List<IMyOreDetector>();
public Program() { Runtime.UpdateFrequency = UpdateFrequency.Update100; }
public void Main(string argument, UpdateType updateSource)
{
    GridTerminalSystem.GetBlocksOfType(detectors);
    Me.CustomData = detectors.Count == 0 ? ""no detector"" : detectors[0].CustomInfo;
}
";

    private static MyOreDetector Detector(MyCubeGrid grid) =>
        grid.GetFatBlocks().OfType<MyOreDetector>().Single();

    private static ITerminalProperty<float> Property(MyOreDetector detector) =>
        ((Sandbox.ModAPI.IMyTerminalBlock)detector).GetProperty("OreGpsLines")?.AsFloat()
        ?? throw new Exception("no OreGpsLines property");

    #endregion

    #region GPS lines

    private static IEnumerable GpsTest(string spotName, Vector3D spot)
    {
        foreach (var _ in SetFix(true))
            yield return null;

        var up = Vector3D.Normalize(
            spot
                - MyPlanets
                    .GetPlanets()
                    .First(p => p.Generator?.Id.SubtypeName?.StartsWith("Earth") == true)
                    .PositionComp.GetPosition()
        );
        var matrix = MatrixD.CreateWorld(
            spot + up * 6,
            Vector3D.CalculatePerpendicularVector(up),
            up
        );
        var owner = MySession.Static.LocalPlayerId;
        var grid = new MyObjectBuilder_CubeGrid
        {
            GridSizeEnum = MyCubeSize.Large,
            IsStatic = true,
            PersistentFlags = MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.Enabled,
            PositionAndOrientation = new MyPositionAndOrientation(matrix),
            CreatePhysics = true,
            DisplayName = "OreProbe",
        };
        grid.CubeBlocks.Add(
            new MyObjectBuilder_BatteryBlock
            {
                SubtypeName = "LargeBlockBatteryBlock",
                Min = new SerializableVector3I(0, 0, 0),
                IntegrityPercent = 1,
                BuildPercent = 1,
                Owner = owner,
                ShareMode = MyOwnershipShareModeEnum.All,
                CurrentStoredPower = 3f,
                MaxStoredPower = 3f,
                Enabled = true,
                ProducerEnabled = true,
            }
        );
        grid.CubeBlocks.Add(
            new MyObjectBuilder_OreDetector
            {
                SubtypeName = "LargeOreDetector",
                Min = new SerializableVector3I(0, 0, 1),
                IntegrityPercent = 1,
                BuildPercent = 1,
                Owner = owner,
                ShareMode = MyOwnershipShareModeEnum.All,
                Enabled = true,
                DetectionRadius = 150f,
            }
        );
        MyEntities.RemapObjectBuilder(grid);
        var entity = (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(grid, false);
        for (var i = 0; i < 120; i++)
            yield return null;

        var detector = entity.GetFatBlocks().OfType<MyOreDetector>().Single();
        Check(
            "detector working",
            detector.IsWorking,
            $"IsWorking {detector.IsWorking}, range {detector.Range}% at {spotName}"
        );
        var property = ((Sandbox.ModAPI.IMyTerminalBlock)detector)
            .GetProperty("OreGpsLines")
            ?.AsFloat();
        Check("property", property != null, "OreGpsLines terminal property exists");
        if (property == null)
            yield break;

        var position = detector.PositionComp.GetPosition();
        var reference = new Run();
        foreach (var _ in Query(position, 150f, reference))
            yield return null;
        var known = reference.Deposits.Values.SelectMany(d => d.Ores).ToList();

        // Off, the default: setting the property changes nothing, no query runs, nothing is
        // saved, and the slider and the button stay hidden
        lock (JobStarts)
            JobStarts.Clear();
        property.SetValue(detector, 10f);
        for (var frame = 0; frame < 60 * 25; frame++)
            yield return null;
        int offJobs;
        lock (JobStarts)
            offJobs = JobStarts.Count(j => j.detector == detector.EntityId);
        detector.RefreshCustomInfo();
        var hidden =
            !Control("OreGpsLines").IsVisible(detector)
            && !Control("CopyOreGps").IsVisible(detector);
        Check(
            "off by default",
            !(bool)gpsProperty.GetValue(performanceConfig)
                && property.GetValue(detector) == 0f
                && offJobs == 0
                && detector.CustomInfo.Length == 0
                && !Stored(detector)
                && hidden
                && PressCopy(detector) == null,
            $"N {property.GetValue(detector)} after setting 10, {offJobs} query jobs in 25 s, custom info '{detector.CustomInfo}', stored {Stored(detector)}, controls hidden {hidden}"
        );

        gpsProperty.SetValue(performanceConfig, true);
        yield return null;
        lock (JobStarts)
            JobStarts.Clear();
        var setAt = Clock.Elapsed.TotalSeconds;
        property.SetValue(detector, 10f);
        var lines = new List<string>();
        for (var frame = 0; frame < 900; frame++)
        {
            lines = GpsLines(detector);
            if (lines.Count > 0)
                break;
            yield return null;
        }
        var delay = Clock.Elapsed.TotalSeconds - setAt;
        var pattern = new Regex(@"^GPS:[^:]+:-?\d+\.\d\d:-?\d+\.\d\d:-?\d+\.\d\d:$");
        var parsed = lines
            .Select(l => l.Split(':'))
            .Select(p =>
                (
                    ore: p[1],
                    position: new Vector3D(
                        double.Parse(p[2], CultureInfo.InvariantCulture),
                        double.Parse(p[3], CultureInfo.InvariantCulture),
                        double.Parse(p[4], CultureInfo.InvariantCulture)
                    )
                )
            )
            .ToList();
        var matched = parsed.Count(g =>
            known.Any(k => k.ore == g.ore && Vector3D.Distance(k.position, g.position) < 0.01)
        );
        Check(
            "gps lines",
            lines.Count >= Math.Min(10, known.Count)
                && lines.Count <= 10
                && lines.All(pattern.IsMatch)
                && matched == lines.Count,
            $"{lines.Count} lines after {F(delay)} s, {matched} match the {known.Count} ores of a direct query; first: {lines.FirstOrDefault()}"
        );
        Check(
            "gps within range",
            parsed.All(g => Vector3D.Distance(g.position, position) <= 150 + CellReach),
            $"farthest {F(parsed.Count == 0 ? 0 : parsed.Max(g => Vector3D.Distance(g.position, position)))} m"
        );

        var copied = PressCopy(detector);
        var current = GpsLines(detector);
        var readBack = VRage.MyVRage.Platform.System.Clipboard;
        Check(
            "copy button",
            copied != null && copied.Split('\n').Where(l => l.Length != 0).SequenceEqual(current),
            $"{copied?.Split('\n').Count(l => l.Length != 0) ?? 0} lines to the clipboard, {current.Count} shown; OS clipboard read back {(readBack == copied ? "the same" : "different")}"
        );

        var builder = detector.GetObjectBuilderCubeBlock(true);
        var stored = builder
            .ComponentContainer?.Components.Select(c => c.Component)
            .OfType<MyObjectBuilder_ModStorageComponent>()
            .SelectMany(c => c.Storage.Dictionary)
            .Where(p => p.Key == new Guid("6f1c2a5e-0b1d-4a57-9d47-3e1607d15151"))
            .Select(p => p.Value)
            .FirstOrDefault();
        Check("saved in mod storage", stored == "10", $"stored {stored ?? "nothing"}");

        // Queries repeat every 10 +-1 s while the lines are on
        for (var frame = 0; frame < 60 * 32; frame++)
            yield return null;
        List<double> batches;
        lock (JobStarts)
            batches = JobStarts
                .Where(j => j.detector == detector.EntityId)
                .Select(j => j.time)
                .OrderBy(t => t)
                .ToList();
        var starts = new List<double>();
        foreach (var t in batches)
            if (starts.Count == 0 || t - starts.Last() > 2)
                starts.Add(t);
        var gaps = starts.Zip(starts.Skip(1), (a, b) => b - a).ToList();
        Check(
            "query period",
            gaps.Count >= 2 && gaps.All(g => g >= 8.5 && g <= 11.9),
            $"{starts.Count} queries in {F(Clock.Elapsed.TotalSeconds - setAt)} s, gaps {string.Join(" ", gaps.Select(F))} s"
        );

        var before = GpsLines(detector);
        property.SetValue(detector, 3f);
        yield return null;
        var trimmed = GpsLines(detector);
        Check(
            "trim to 3",
            trimmed.SequenceEqual(before.Skip(Math.Max(0, before.Count - 3))),
            $"{before.Count} lines -> {trimmed.Count}, the newest kept"
        );

        property.SetValue(detector, 0f);
        yield return null;
        var off = GpsLines(detector);
        var builderOff = detector.GetObjectBuilderCubeBlock(true);
        var storedOff =
            builderOff
                .ComponentContainer?.Components.Select(c => c.Component)
                .OfType<MyObjectBuilder_ModStorageComponent>()
                .Any(c =>
                    c.Storage.Dictionary.ContainsKey(
                        new Guid("6f1c2a5e-0b1d-4a57-9d47-3e1607d15151")
                    )
                ) == true;
        Check("off", off.Count == 0 && !storedOff, $"{off.Count} lines, stored {storedOff}");
        entity.Close();
    }

    private static List<string> GpsLines(MyOreDetector detector)
    {
        detector.RefreshCustomInfo();
        return detector.CustomInfo.ToString().Split('\n').Where(l => l.StartsWith("GPS:")).ToList();
    }

    #endregion
}

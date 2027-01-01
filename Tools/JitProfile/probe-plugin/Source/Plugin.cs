using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage;
using VRage.FileSystem;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.ObjectBuilders;
using VRage.Plugins;
using VRageMath;

namespace JitProbe;

// Measurement probe for SE-2584, client (Pulsar) and dedicated server (Magnetar). For every MySession.Update once the world is ready it writes one line into
// JIT_PROBE_DIR/ticks.tsv: the update's own time, the time since the previous update, the time
// the game thread spent in the JIT inside the update and since the previous update's end, the methods it
// compiled, the JIT time and methods of the whole process and the GC pause time in the interval.
// The JitInfo counters are exact; dotnet-trace gives the method names (analyze.cs joins both).
// .NET Framework (Legacy) has neither JitInfo nor GC pause totals: those columns are -1 there and
// the JIT time comes from an ETW trace alone.
// The JitProbe EventSource marks each tick in a trace, so trace events can be put into ticks.
// probe.log gets "world ready" with the totals of the load, then a summary every 600 ticks, and
// "done" once JIT_PROBE_SECONDS have passed since the world was ready.
public class Plugin : IPlugin
{
    public void Init(object gameInstance)
    {
        Phases.GameThread = System.Threading.Thread.CurrentThread.ManagedThreadId;
        var harmony = new Harmony("JitProbe");
        harmony.PatchAll(typeof(Plugin).Assembly);
        Phases.Patch(harmony);
        Probe.Log("loaded");
    }

    public void Update() { }

    public void Dispose()
    {
        Probe.Flush();
        Phases.Flush();
    }
}

[EventSource(Name = "JitProbe")]
public sealed class ProbeEvents : EventSource
{
    public static readonly ProbeEvents Log = new();

    // Written at the end of each update; updateUs reaches back to the update's start. Three
    // longs have a WriteEvent overload; the object[] one dropped the events in a test.
    [Event(1, Level = EventLevel.Informational)]
    public void Tick(long frame, long updateUs, long jitUs) =>
        WriteEvent(1, frame, updateUs, jitUs);

    [Event(2, Level = EventLevel.Informational)]
    public void Ready(long loadMs) => WriteEvent(2, loadMs);

    // JIT_PROBE_SECONDS after the world is ready; dotnet-trace stops on it
    [Event(3, Level = EventLevel.Informational)]
    public void Done(long frame) => WriteEvent(3, frame);
}

public struct TickStart
{
    public long Timestamp;
    public long JitUs;
    public long Methods;
}

public static class Probe
{
    private static readonly double DoneAfterSeconds = double.TryParse(
        Environment.GetEnvironmentVariable("JIT_PROBE_SECONDS"),
        out double seconds
    )
        ? seconds
        : double.PositiveInfinity;
    private static bool done;

    public static readonly string Dir =
        Environment.GetEnvironmentVariable("JIT_PROBE_DIR")
        ?? Path.Combine(MyFileSystem.UserDataPath, "jit-probe");
    private static readonly double TickUs = 1e6 / Stopwatch.Frequency;

    // System.Runtime.JitInfo and GC.GetTotalPauseDuration exist from .NET 6 and 7 on
    private static readonly Func<bool, TimeSpan> CompilationTime = Bind<Func<bool, TimeSpan>>(
        Type.GetType("System.Runtime.JitInfo"),
        "GetCompilationTime"
    );
    private static readonly Func<bool, long> CompiledMethods = Bind<Func<bool, long>>(
        Type.GetType("System.Runtime.JitInfo"),
        "GetCompiledMethodCount"
    );
    private static readonly Func<TimeSpan> PauseDuration = Bind<Func<TimeSpan>>(
        typeof(GC),
        "GetTotalPauseDuration"
    );

    private static T Bind<T>(Type type, string name)
        where T : Delegate
    {
        var parameters = typeof(T)
            .GetMethod("Invoke")
            .GetParameters()
            .Select(p => p.ParameterType)
            .ToArray();
        var method = type?.GetMethod(name, parameters);
        return method == null ? null : (T)Delegate.CreateDelegate(typeof(T), method);
    }

    private static long JitUs(bool thread) =>
        CompilationTime == null ? -1 : Us(CompilationTime(thread));

    private static long Methods(bool thread) =>
        CompiledMethods == null ? -1 : CompiledMethods(thread);

    private const double BudgetUs = 1e6 / 60;

    private static readonly StringBuilder Lines = new();
    private static int frame = -1;
    public static int Frame => frame;
    private static long readyAt;
    private static TickStart last;
    private static long lastAllJit;
    private static long lastAllMethods;
    private static long lastPause;

    // Per summary period
    private static int periodHitches;
    private static int periodJitTicks;
    private static double periodJitMs;
    private static double periodHitchJitMs;
    private static double periodMaxUpdateMs;

    public static void Log(string line)
    {
        Directory.CreateDirectory(Dir);
        File.AppendAllText(Path.Combine(Dir, "probe.log"), $"{DateTime.UtcNow:O} {line}\n");
    }

    private static long Us(TimeSpan span) => span.Ticks / 10;

    public static TickStart Begin()
    {
        Phases.GameThread = System.Threading.Thread.CurrentThread.ManagedThreadId;
        return new()
        {
            Timestamp = Stopwatch.GetTimestamp(),
            JitUs = JitUs(true),
            Methods = Methods(true),
        };
    }

    public static void End(TickStart start)
    {
        long end = Stopwatch.GetTimestamp();
        long threadJit = JitUs(true);
        long threadMethods = Methods(true);
        long allJit = JitUs(false);
        long allMethods = Methods(false);
        long pause = PauseDuration == null ? -1 : Us(PauseDuration());

        if (frame < 0)
        {
            if (MySession.Static?.Ready != true)
                return;
            frame = 0;
            readyAt = end;
            long loadMs = (long)
                (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;
            ProbeEvents.Log.Ready(loadMs);
            // Wall clock of t_s = 0, to line up a client's ticks with a server's arrivals
            Directory.CreateDirectory(Dir);
            File.WriteAllText(
                Path.Combine(Dir, "ready_epoch.txt"),
                FormattableString.Invariant(
                    $"{(DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds:F3}\n"
                )
            );
            if (Environment.GetEnvironmentVariable("JIT_PROBE_GRIDS") == "1")
                MyEntities.OnEntityAdd += entity =>
                {
                    if (entity is MyCubeGrid grid)
                        Log(
                            $"grid added: {grid.DisplayName}, {grid.BlocksCount} blocks, frame {frame}"
                        );
                };
            // Starting a profile again saves the one recorded so far: the game's own
            // StartProfile at startup records the load, and on Linux no exit path saves it
            if (Environment.GetEnvironmentVariable("JIT_PROBE_WRITE_PROFILE") == "1")
            {
                System.Runtime.ProfileOptimization.StartProfile("Startup.profile");
                Log("multicore JIT profile written");
            }
            Log(
                FormattableString.Invariant(
                    $"world ready after {loadMs / 1000.0:F1} s; game thread JIT {threadJit / 1000.0:F0} ms in {threadMethods} methods, process JIT {allJit / 1000.0:F0} ms in {allMethods} methods, GC pauses {pause / 1000.0:F0} ms"
                )
            );
            Phases.EndTick(-1, 0);
            Lines.Append(
                "frame\tt_s\tupdate_ms\tinterval_ms\tjit_ms\tjit_methods\tjit_interval_ms\tjit_interval_methods\tall_jit_ms\tall_jit_methods\tgc_pause_ms\n"
            );
        }
        else
        {
            double updateUs = (end - start.Timestamp) * TickUs;
            double intervalUs = (end - last.Timestamp) * TickUs;
            long jitUs = CompilationTime == null ? -1 : threadJit - start.JitUs;
            int jitMethods = (int)(threadMethods - start.Methods);
            ProbeEvents.Log.Tick(frame, (long)updateUs, jitUs);
            Lines.Append(
                FormattableString.Invariant(
                    $"{frame}\t{(end - readyAt) * TickUs / 1e6:F3}\t{updateUs / 1000:F3}\t{intervalUs / 1000:F3}\t{jitUs / 1000.0:F3}\t{jitMethods}\t{(threadJit - last.JitUs) / 1000.0:F3}\t{threadMethods - last.Methods}\t{(allJit - lastAllJit) / 1000.0:F3}\t{allMethods - lastAllMethods}\t{(pause - lastPause) / 1000.0:F3}\n"
                )
            );

            if (updateUs > BudgetUs)
            {
                periodHitches++;
                periodHitchJitMs += jitUs / 1000.0;
            }
            if (jitUs > 0)
                periodJitTicks++;
            periodJitMs += Math.Max(0, jitUs) / 1000.0;
            periodMaxUpdateMs = Math.Max(periodMaxUpdateMs, updateUs / 1000);

            if (!done && (end - readyAt) * TickUs / 1e6 >= DoneAfterSeconds)
            {
                done = true;
                ProbeEvents.Log.Done(frame);
                Log($"done after {frame} ticks");
            }

            if (frame % 600 == 0)
            {
                Log(
                    FormattableString.Invariant(
                        $"ticks {frame}: last 600 had {periodHitches} over 16.7 ms (JIT {periodHitchJitMs:F1} ms in them), {periodJitTicks} with game thread JIT, {periodJitMs:F1} ms JIT, max update {periodMaxUpdateMs:F1} ms"
                    )
                );
                periodHitches = periodJitTicks = 0;
                periodJitMs = periodHitchJitMs = periodMaxUpdateMs = 0;
                Flush();
            }
        }

        if (frame >= 0)
        {
            var t = (end - readyAt) * TickUs / 1e6;
            Arrivals.Update(frame, t);
            Clones.Update(frame, t);
            GroupLinks.Update(frame, t);
            if (frame > 0)
                Phases.EndTick(frame, t);
        }

        frame++;
        // The interval columns run from the previous update's end to this one's
        last = new TickStart
        {
            Timestamp = end,
            JitUs = threadJit,
            Methods = threadMethods,
        };
        lastAllJit = allJit;
        lastAllMethods = allMethods;
        lastPause = pause;
    }

    public static void Flush()
    {
        if (Lines.Length == 0)
            return;
        Directory.CreateDirectory(Dir);
        File.AppendAllText(Path.Combine(Dir, "ticks.tsv"), Lines.ToString());
        Lines.Clear();
    }
}

// Grid arrivals for SE-2586: JIT_PROBE_SPAWN=N spawns N prefabs, one every JIT_PROBE_SPAWN_EVERY
// seconds (default 20) from JIT_PROBE_SPAWN_START seconds after the world is ready (default 60),
// far out in space. The prefabs are picked greedily by the block types they bring that the
// world (and the prefabs picked before) doesn't have, so every arrival has new code to run.
// Even arrivals go through MyPrefabManager.SpawnPrefab (encounters, admin spawns), odd ones
// through MyEntities.CreateFromObjectBuilderParallel (blueprints, mods, the cube builder).
// arrivals.tsv gets one line per arrival; analyze the ticks after each with arrivals.py.
public static class Arrivals
{
    private static readonly int Count = int.TryParse(
        Environment.GetEnvironmentVariable("JIT_PROBE_SPAWN"),
        out int count
    )
        ? count
        : 0;
    private static readonly double Start = Seconds("JIT_PROBE_SPAWN_START", 60);
    private static readonly double Every = Seconds("JIT_PROBE_SPAWN_EVERY", 20);

    // On a server with a client joined (rig.py stream): spawn 1.5 km above the first player
    // with a character, 800 m apart, so the grids stream to that client; the schedule counts
    // from when that player is found
    private static readonly bool NearPlayer =
        Environment.GetEnvironmentVariable("JIT_PROBE_SPAWN_NEAR_PLAYER") == "1";
    private static double origin = double.NaN;
    private static Vector3D center;
    private static readonly Vector3D[] Directions =
    {
        new Vector3D(1, 0, 0),
        new Vector3D(-1, 0, 0),
        new Vector3D(0, 0, 1),
        new Vector3D(0, 0, -1),
        new Vector3D(0.7, 0, 0.7),
        new Vector3D(-0.7, 0, -0.7),
        new Vector3D(0.7, 0, -0.7),
        new Vector3D(-0.7, 0, 0.7),
    };
    private const int MaxBlocks = 4000;

    private static List<(MyPrefabDefinition Prefab, int NewTypes, int Blocks)> picks;
    private static int next;

    private static double Seconds(string name, double fallback) =>
        double.TryParse(Environment.GetEnvironmentVariable(name), out double value)
            ? value
            : fallback;

    public static void Update(int frame, double t)
    {
        if (Count <= 0)
            return;

        if (double.IsNaN(origin))
        {
            if (!NearPlayer)
                origin = 0;
            else if (!FindPlayer(t))
                return;
        }

        var since = t - origin;
        if (picks == null)
        {
            // Loading the prefab files takes a while: well before the first arrival
            if (since < Start - 15)
                return;
            Pick();
        }

        if (next >= picks.Count || since < Start + next * Every)
            return;

        var (prefab, newTypes, blocks) = picks[next];
        var index = next++;
        var position = NearPlayer
            ? center + 800 * Directions[index % Directions.Length]
            : new Vector3D(150000 + 5000 * index, 150000, 150000);
        var parallel = index % 2 == 1;
        var spawnFrame = frame;
        Action done = () =>
            Write(
                FormattableString.Invariant(
                    $"{index}\t{prefab.Id.SubtypeName}\t{(parallel ? "parallel" : "prefab")}\t{newTypes}\t{blocks}\t{spawnFrame}\t{t:F3}\t{Probe.Frame}\n"
                )
            );
        try
        {
            if (parallel)
                SpawnParallel(prefab, position, done);
            else
                MyPrefabManager.Static.SpawnPrefab(
                    prefab.Id.SubtypeName,
                    position,
                    Vector3.Forward,
                    Vector3.Up,
                    spawningOptions: SpawningOptions.None,
                    callbacks: new Stack<Action>(new[] { done })
                );
        }
        catch (Exception e)
        {
            Probe.Log($"arrival {index} {prefab.Id.SubtypeName} failed: {e.Message}");
        }
    }

    private static bool FindPlayer(double t)
    {
        var player = MySession
            .Static.Players.GetOnlinePlayers()
            .FirstOrDefault(p => p.Character != null && !p.Character.IsDead);
        if (player == null)
            return false;

        var position = player.Character.PositionComp.GetPosition();
        var gravity =
            Sandbox.Game.GameSystems.MyGravityProviderSystem.CalculateNaturalGravityInPoint(
                position
            );
        var up = gravity.LengthSquared() > 0.01f ? -Vector3D.Normalize(gravity) : Vector3D.Up;
        center = position + 1500 * up;
        origin = t;
        Probe.Log(
            FormattableString.Invariant(
                $"arrivals: player {player.DisplayName} at {position.X:F0} {position.Y:F0} {position.Z:F0}, spawning around {center.X:F0} {center.Y:F0} {center.Z:F0} from {t + Start:F0} s"
            )
        );
        return true;
    }

    private static void SpawnParallel(MyPrefabDefinition prefab, Vector3D position, Action done)
    {
        var grids = new List<MyObjectBuilder_EntityBase>();
        foreach (var grid in prefab.CubeGrids)
            grids.Add((MyObjectBuilder_CubeGrid)grid.Clone());
        MyEntities.RemapObjectBuilderCollection(grids);
        Vector3D origin = grids[0].PositionAndOrientation.HasValue
            ? (Vector3D)grids[0].PositionAndOrientation.Value.Position
            : Vector3D.Zero;
        var remaining = grids.Count;
        foreach (MyObjectBuilder_CubeGrid grid in grids)
        {
            var at = grid.PositionAndOrientation ?? new MyPositionAndOrientation(MatrixD.Identity);
            at.Position = position + ((Vector3D)at.Position - origin);
            grid.PositionAndOrientation = at;
            grid.IsStatic = false;
            MyEntities.CreateFromObjectBuilderParallel(
                grid,
                addToScene: true,
                completionCallback: _ =>
                {
                    if (--remaining == 0)
                        done();
                }
            );
        }
    }

    private static void Pick()
    {
        var stopwatch = Stopwatch.StartNew();
        var have = new HashSet<MyDefinitionId>();
        foreach (var entity in MyEntities.GetEntities())
        {
            if (entity is MyCubeGrid grid)
                foreach (var block in grid.GetFatBlocks())
                    have.Add(block.BlockDefinition.Id);
        }

        var candidates =
            new List<(MyPrefabDefinition Prefab, HashSet<MyDefinitionId> Ids, int Blocks)>();
        foreach (var prefab in MyDefinitionManager.Static.GetPrefabDefinitions().Values)
        {
            try
            {
                var grids = prefab.CubeGrids;
                if (grids == null || grids.Length == 0)
                    continue;
                var ids = new HashSet<MyDefinitionId>();
                var blocks = 0;
                foreach (var grid in grids)
                {
                    blocks += grid.CubeBlocks.Count;
                    foreach (var block in grid.CubeBlocks)
                    {
                        var id = new MyDefinitionId(block.TypeId, block.SubtypeName);
                        // Armor and other blocks without a class of their own bring no code
                        if (block.TypeId != typeof(MyObjectBuilder_CubeBlock))
                            ids.Add(id);
                    }
                }
                if (blocks <= MaxBlocks)
                    candidates.Add((prefab, ids, blocks));
            }
            catch (Exception)
            {
                // A prefab file which doesn't load
            }
        }

        picks = new List<(MyPrefabDefinition, int, int)>();
        while (picks.Count < Count && candidates.Count > 0)
        {
            var best = candidates
                .OrderByDescending(c => c.Ids.Count(id => !have.Contains(id)))
                .ThenBy(c => c.Prefab.Id.SubtypeName, StringComparer.Ordinal)
                .First();
            candidates.Remove(best);
            var newTypes = best.Ids.Count(id => !have.Contains(id));
            if (newTypes == 0)
                break;
            have.UnionWith(best.Ids);
            picks.Add((best.Prefab, newTypes, best.Blocks));
        }

        Probe.Log(
            $"arrivals: picked {picks.Count} prefabs in {stopwatch.ElapsedMilliseconds} ms: "
                + string.Join(
                    ", ",
                    picks.Select(p =>
                        $"{p.Prefab.Id.SubtypeName} ({p.NewTypes} new block types, {p.Blocks} blocks)"
                    )
                )
        );
        Write("index\tprefab\tpath\tnew_types\tblocks\tspawn_frame\tspawn_t_s\tdone_frame\n");
    }

    private static void Write(string line)
    {
        Probe.Flush();
        File.AppendAllText(Path.Combine(Probe.Dir, "arrivals.tsv"), line);
    }
}

[HarmonyPatch(typeof(MySession), nameof(MySession.Update))]
public static class MySessionUpdatePatch
{
    public static void Prefix(out TickStart __state) => __state = Probe.Begin();

    public static void Postfix(TickStart __state) => Probe.End(__state);
}

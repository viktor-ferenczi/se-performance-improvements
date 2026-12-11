using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using HarmonyLib;
using Havok;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using SpaceEngineers.Game.ModAPI.Ingame;
using VRage.FileSystem;
using VRage.Game.Entity;
using VRage.Plugins;
using VRage.Utils;
using VRageMath;

namespace GearProbe;

// Regression probe for SE-2596 (Performance: skip landing gear lock searches while nothing can
// be in range), client (Pulsar) and dedicated server (Magnetar). Writes into GEAR_PROBE_DIR:
//   probe.log    progress, "world ready", "window open", violations, the summary and DONE
//   modes.tsv    every LockMode change: frame, gear id, old mode, new mode
//   actions.tsv  what the scenario driver did: frame, action, entity id
//   stats.tsv    one line per 600 frames: searches, skips, checks, session and query times
//
// Shadow check (GEAR_PROBE_VERIFY=1, the default): every lock search that Performance skipped
// (fix on), or would skip (fix off, asked through MyLandingGearPatch.NothingInRange), is
// repeated as a synchronous Havok box query at the start of the next physics step, which is
// when the game runs the queued query. If that query finds a body the gear could lock to
// (the game's own CanAttachTo), the skip changed the result: a violation. The searches the
// fix keeps are checked the same way as a control, to show the check does find lock targets.
//
// Scenario (GEAR_PROBE_SCENARIO=1): every 300 frames of the measured window, unlocks the
// gears of a few ships and pushes them away (take off), pushes a few free ships toward their
// nearest neighbor (drift into range) and flips auto-lock on a few gears.
//
// Storm (GEAR_PROBE_STORM=1): every second of the window every ship gets a random 1 m/s push,
// more than the dampeners stop in that time, so everything keeps moving. A timing run for the
// fix's change tracking. The picks come
// from a fixed seed over gears sorted by id, so on and off runs do the same things.
public class Plugin : IPlugin
{
    public void Init(object gameInstance)
    {
        new Harmony("GearProbe").PatchAll(typeof(Plugin).Assembly);
        Probe.Log($"loaded, fix check: {(Probe.NothingInRange != null ? "found" : "missing")}");
    }

    public void Update() { }

    public void Dispose() { }
}

public static class Probe
{
    private static readonly string Dir =
        Environment.GetEnvironmentVariable("GEAR_PROBE_DIR")
        ?? Path.Combine(MyFileSystem.UserDataPath, "gear-probe");
    private static readonly int Warmup = Env("GEAR_PROBE_WARMUP", 1200);
    private static readonly int Frames = Env("GEAR_PROBE_FRAMES", 3600);
    private static readonly bool Verify = Env("GEAR_PROBE_VERIFY", 1) != 0;
    private static readonly bool Scenario = Env("GEAR_PROBE_SCENARIO", 0) != 0;
    private static readonly int Seed = Env("GEAR_PROBE_SEED", 2596);
    private static readonly bool Storm = Env("GEAR_PROBE_STORM", 0) != 0;
    private static readonly double TickMs = 1000.0 / Stopwatch.Frequency;

    public static readonly Func<MyLandingGear, bool> NothingInRange = FindNothingInRange();

    private static readonly AccessTools.FieldRef<MyLandingGear, int> QueriesCount =
        AccessTools.FieldRefAccess<MyLandingGear, int>("m_parallelQueriesCount");

    private static readonly Func<
        MyLandingGear,
        HkBodyCollision,
        MyEntity,
        Vector3D,
        bool
    > CanAttachTo = AccessTools.MethodDelegate<
        Func<MyLandingGear, HkBodyCollision, MyEntity, Vector3D, bool>
    >(AccessTools.Method(typeof(MyLandingGear), "CanAttachTo"));

    private static int frame = -1;
    private static bool done;
    public static bool Measuring => frame >= Warmup && !done;

    private static readonly List<MyLandingGear> Gears = new();
    private static readonly Dictionary<long, LandingGearMode> Modes = new();
    private static readonly StringBuilder ModeLines = new();
    private static readonly StringBuilder ActionLines = new();

    // Gears whose skipped (true) or kept (false) search is checked at the next physics step
    private static readonly object PendingLock = new();
    private static List<(MyLandingGear gear, bool skipped)> pending = new();
    private static readonly List<HkBodyCollision> Penetrations = new();

    // Counters of the current stats interval and of the whole measured window
    private sealed class Counters
    {
        public long Searches,
            Skipped,
            Predicted,
            Checked,
            Violations,
            Kept,
            KeptFound;
        public long SessionTicks,
            QueryTicks,
            SearchTicks,
            Frames;
    }

    private static Counters interval = new();
    private static readonly Counters Window = new();

    private static int Env(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : fallback;

    private static Func<MyLandingGear, bool> FindNothingInRange()
    {
        var type = AccessTools.TypeByName("Shared.Patches.MyLandingGearPatch");
        var method = type == null ? null : AccessTools.Method(type, "NothingInRange");
        return method == null
            ? null
            : AccessTools.MethodDelegate<Func<MyLandingGear, bool>>(method);
    }

    public static void Log(string message)
    {
        Directory.CreateDirectory(Dir);
        File.AppendAllText(
            Path.Combine(Dir, "probe.log"),
            $"{DateTime.UtcNow:HH:mm:ss.fff} {message}{Environment.NewLine}"
        );
        MyLog.Default.WriteLine("GearProbe: " + message);
    }

    public static void BeginFrame()
    {
        if (done || MySession.Static?.Ready != true)
            return;
        frame++;
        if (frame == 0)
        {
            RefreshGears();
            Log($"world ready, {Gears.Count} gears, warmup {Warmup} frames, measuring {Frames}");
        }
        if (frame == Warmup)
            Log("window open");
    }

    public static void EndFrame(long sessionTicks)
    {
        if (done || frame < 0)
            return;

        if (frame % 60 == 0)
            RefreshGears();
        TraceModes();

        if (Storm && Measuring && (frame - Warmup) % 60 == 0)
            PushAll();

        if (Scenario && Measuring)
        {
            var offset = frame - Warmup;
            if (offset % 300 == 150)
                Drive(offset / 300);
            if (offset == 60)
                LockScenario.Spawn(Gears, Action);
            if (offset == 1260)
                LockScenario.Paste(Action);
            if (offset == 2460)
                LockScenario.Release(Action);
        }

        if (!Measuring)
            return;

        interval.SessionTicks += sessionTicks;
        interval.Frames++;
        if ((frame - Warmup + 1) % 600 == 0)
            Flush();
        if (frame + 1 >= Warmup + Frames)
            Finish();
    }

    private static void RefreshGears()
    {
        Gears.Clear();
        foreach (var entity in MyEntities.GetEntities())
        {
            if (entity is MyCubeGrid grid && !grid.MarkedForClose)
                Gears.AddRange(grid.GetFatBlocks<MyLandingGear>());
        }
        Gears.Sort((a, b) => a.EntityId.CompareTo(b.EntityId));
    }

    private static void TraceModes()
    {
        foreach (var gear in Gears)
        {
            if (gear.MarkedForClose)
                continue;
            var mode = gear.LockMode;
            if (Modes.TryGetValue(gear.EntityId, out var old) && old == mode)
                continue;
            if (Modes.ContainsKey(gear.EntityId) || frame == 0)
                ModeLines.Append(
                    $"{frame}\t{gear.EntityId}\t{(Modes.ContainsKey(gear.EntityId) ? old.ToString() : "-")}\t{mode}\n"
                );
            Modes[gear.EntityId] = mode;
        }
    }

    // FindBodyParallel prefix: remembers whether the game would search at all
    public static int BeforeSearch(MyLandingGear gear) =>
        Measuring && !gear.CubeGrid.IsPreview && gear.LockPositions?.Length > 0
            ? QueriesCount(gear)
            : -1;

    // FindBodyParallel postfix: counts the search, and queues it for the shadow check
    public static void AfterSearch(MyLandingGear gear, int before, long ticks)
    {
        if (before != 0)
            return;

        var counters = interval;
        Interlocked.Increment(ref counters.Searches);
        Interlocked.Add(ref counters.SearchTicks, ticks);

        bool skipped;
        if (QueriesCount(gear) == 0)
        {
            Interlocked.Increment(ref counters.Skipped);
            skipped = true;
        }
        else if (Verify && NothingInRange != null && NothingInRange(gear))
        {
            Interlocked.Increment(ref counters.Predicted);
            skipped = true;
        }
        else
        {
            skipped = false;
        }

        if (!Verify)
            return;
        lock (PendingLock)
            pending.Add((gear, skipped));
    }

    // Start of the physics step, where the game runs the queued box queries
    public static void CheckPending()
    {
        List<(MyLandingGear gear, bool skipped)> work;
        lock (PendingLock)
        {
            if (pending.Count == 0)
                return;
            work = pending;
            pending = new List<(MyLandingGear, bool)>();
        }

        foreach (var (gear, skipped) in work)
        {
            if (gear.MarkedForClose || gear.CubeGrid.Physics == null)
                continue;

            var found = FindLockTarget(gear, out var target);
            if (skipped)
            {
                interval.Checked++;
                if (found)
                {
                    interval.Violations++;
                    Log(
                        $"VIOLATION frame {frame}: gear {gear.EntityId} on '{gear.CubeGrid.DisplayName}' skipped, "
                            + $"but could lock to {target.GetType().Name} {target.EntityId} '{target.DisplayName}' "
                            + $"at {Vector3D.Distance(target.PositionComp.WorldAABB.Center, gear.PositionComp.GetPosition()):F1} m"
                    );
                }
            }
            else
            {
                interval.Kept++;
                if (found)
                    interval.KeptFound++;
            }
        }
    }

    // The game's FindBody/FindBodyResult test, run synchronously
    internal static bool FindLockTarget(MyLandingGear gear, out MyEntity target)
    {
        target = null;
        foreach (var lockPosition in gear.LockPositions ?? Array.Empty<Matrix>())
        {
            gear.GetBoxFromMatrix(
                lockPosition,
                out var halfExtents,
                out var position,
                out var orientation
            );
            halfExtents *= new Vector3(2f, 1f, 2f);
            orientation.Normalize();
            try
            {
                MyPhysics.GetPenetrationsBox(
                    ref halfExtents,
                    ref position,
                    ref orientation,
                    Penetrations,
                    15
                );
                foreach (var penetration in Penetrations)
                {
                    if (!(penetration.GetCollisionEntity() is MyEntity entity))
                        continue;
                    var top = entity.GetTopMostParent();
                    if (
                        top.GetPhysicsBody() != null
                        && CanAttachTo(gear, penetration, top, position)
                    )
                    {
                        target = top;
                        return true;
                    }
                }
            }
            finally
            {
                Penetrations.Clear();
            }
        }
        return false;
    }

    public static void AddQueryTicks(long ticks)
    {
        if (Measuring)
            interval.QueryTicks += ticks;
    }

    private static void Drive(int step)
    {
        var random = new Random(Seed + step);
        var gears = Gears
            .Where(g =>
                !g.MarkedForClose
                && g.CubeGrid.Physics != null
                && !g.CubeGrid.IsStatic
                && g.CubeGrid.DisplayName?.StartsWith("GearProbe") != true
            )
            .ToList();
        if (gears.Count == 0)
            return;

        // Take off: unlock every gear of the ship and push it away
        var locked = gears.Where(g => g.LockMode == LandingGearMode.Locked).ToList();
        foreach (var grid in Pick(locked, 5, random).Select(g => g.CubeGrid).Distinct())
        {
            foreach (var gear in grid.GetFatBlocks<MyLandingGear>())
            {
                if (gear.LockMode == LandingGearMode.Locked)
                    gear.RequestLock(false);
            }
            Push(grid, RandomDirection(random) * 2f);
            Action("takeoff", grid.EntityId);
        }

        // Drift into range: push a free ship toward its nearest neighbor
        var free = gears.Where(g => g.LockMode != LandingGearMode.Locked).ToList();
        foreach (var grid in Pick(free, 5, random).Select(g => g.CubeGrid).Distinct())
        {
            var center = grid.PositionComp.WorldAABB.Center;
            var sphere = new BoundingSphereD(center, 300);
            var nearest = MyEntities
                .GetTopMostEntitiesInSphere(ref sphere)
                .OfType<MyCubeGrid>()
                .Where(other => other != grid && other.Physics != null)
                .OrderBy(other =>
                    Vector3D.DistanceSquared(other.PositionComp.WorldAABB.Center, center)
                )
                .FirstOrDefault();
            if (nearest == null)
                continue;
            var direction = Vector3D.Normalize(nearest.PositionComp.WorldAABB.Center - center);
            Push(grid, (Vector3)direction * 3f);
            Action("approach", grid.EntityId);
        }

        // Flip auto-lock
        foreach (var gear in Pick(gears, 5, random))
        {
            ((IMyLandingGear)gear).AutoLock = !gear.AutoLock;
            Action(gear.AutoLock ? "autolock-on" : "autolock-off", gear.EntityId);
        }
    }

    // Worst case for the fix's change tracking: every ship drifts, so everything moves every tick
    private static void PushAll()
    {
        var random = new Random(Seed + frame);
        var grids = MyEntities
            .GetEntities()
            .OfType<MyCubeGrid>()
            .Where(g => g.Physics != null && !g.IsStatic)
            .OrderBy(g => g.EntityId)
            .ToList();
        foreach (var grid in grids)
            Push(grid, RandomDirection(random));
        if (frame == Warmup)
            Log($"storm: pushing {grids.Count} grids every second");
    }

    private static IEnumerable<T> Pick<T>(List<T> items, int count, Random random)
    {
        for (var i = 0; i < count && items.Count > 0; i++)
            yield return items[random.Next(items.Count)];
    }

    private static Vector3 RandomDirection(Random random) =>
        Vector3.Normalize(
            new Vector3(
                random.NextDouble() - 0.5,
                random.NextDouble() - 0.5,
                random.NextDouble() - 0.5
            )
        );

    private static void Push(MyCubeGrid grid, Vector3 velocity)
    {
        grid.Physics.LinearVelocity += velocity;
        grid.Physics.RigidBody?.Activate();
    }

    private static void Action(string action, long id) =>
        ActionLines.Append($"{frame}\t{action}\t{id}\n");

    private static void Flush()
    {
        var c = interval;
        interval = new Counters();
        Window.Searches += c.Searches;
        Window.Skipped += c.Skipped;
        Window.Predicted += c.Predicted;
        Window.Checked += c.Checked;
        Window.Violations += c.Violations;
        Window.Kept += c.Kept;
        Window.KeptFound += c.KeptFound;
        Window.SessionTicks += c.SessionTicks;
        Window.QueryTicks += c.QueryTicks;
        Window.SearchTicks += c.SearchTicks;
        Window.Frames += c.Frames;

        var stats = Path.Combine(Dir, "stats.tsv");
        if (!File.Exists(stats))
            File.WriteAllText(
                stats,
                "frame\tgears\tunlocked\tready\tlocked\tsearches\tskipped\tpredicted\tchecked\tviolations\tkept\tkept_found\tsession_ms\tquery_ms\tsearch_ms\n"
            );
        var modes = Gears
            .Where(g => !g.MarkedForClose)
            .GroupBy(g => g.LockMode)
            .ToDictionary(g => g.Key, g => g.Count());
        double PerFrame(long ticks) => c.Frames == 0 ? 0 : ticks * TickMs / c.Frames;
        File.AppendAllText(
            stats,
            $"{frame}\t{Gears.Count}\t{modes.GetValueOrDefault(LandingGearMode.Unlocked)}\t{modes.GetValueOrDefault(LandingGearMode.ReadyToLock)}\t{modes.GetValueOrDefault(LandingGearMode.Locked)}\t"
                + $"{c.Searches}\t{c.Skipped}\t{c.Predicted}\t{c.Checked}\t{c.Violations}\t{c.Kept}\t{c.KeptFound}\t"
                + $"{PerFrame(c.SessionTicks):F3}\t{PerFrame(c.QueryTicks):F3}\t{PerFrame(c.SearchTicks):F3}\n"
        );
        File.AppendAllText(Path.Combine(Dir, "modes.tsv"), ModeLines.ToString());
        ModeLines.Clear();
        File.AppendAllText(Path.Combine(Dir, "actions.tsv"), ActionLines.ToString());
        ActionLines.Clear();
    }

    private static void Finish()
    {
        if (interval.Frames > 0)
            Flush();
        done = true;
        var w = Window;
        double PerFrame(long ticks) => w.Frames == 0 ? 0 : ticks * TickMs / w.Frames;
        Log(
            $"SUMMARY frames={w.Frames} gears={Gears.Count} searches={w.Searches} skipped={w.Skipped} predicted={w.Predicted} "
                + $"checked={w.Checked} violations={w.Violations} kept={w.Kept} kept_found={w.KeptFound} "
                + $"session_ms={PerFrame(w.SessionTicks):F3} query_ms={PerFrame(w.QueryTicks):F3} search_ms={PerFrame(w.SearchTicks):F3}"
        );
        Log("DONE");
    }
}

[HarmonyPatch(typeof(MySession), nameof(MySession.Update))]
public static class SessionUpdatePatch
{
    public static void Prefix(out long __state)
    {
        Probe.BeginFrame();
        __state = Stopwatch.GetTimestamp();
    }

    public static void Postfix(long __state) => Probe.EndFrame(Stopwatch.GetTimestamp() - __state);
}

[HarmonyPatch(typeof(MyLandingGear), "FindBodyParallel")]
public static class FindBodyParallelPatch
{
    // Before Performance's prefix, after it on the way out
    [HarmonyPriority(Priority.First)]
    public static void Prefix(MyLandingGear __instance, out (int before, long start) __state) =>
        __state = (Probe.BeforeSearch(__instance), Stopwatch.GetTimestamp());

    [HarmonyPriority(Priority.Last)]
    public static void Postfix(MyLandingGear __instance, (int before, long start) __state) =>
        Probe.AfterSearch(__instance, __state.before, Stopwatch.GetTimestamp() - __state.start);
}

[HarmonyPatch(typeof(MyPhysics), "ExecuteParallelRayCasts")]
public static class ExecuteParallelRayCastsPatch
{
    public static void Prefix(out long __state)
    {
        if (Probe.Measuring)
            Probe.CheckPending();
        __state = Stopwatch.GetTimestamp();
    }

    public static void Postfix(long __state) =>
        Probe.AddQueryTicks(Stopwatch.GetTimestamp() - __state);
}

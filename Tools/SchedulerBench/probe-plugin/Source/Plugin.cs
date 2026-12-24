using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage.Plugins;
using VRage.Voxels;
using VRageMath;
using VRageRender.ExternalApp;

namespace SchedProbe;

// Measurement probe for SE-3031, client (Pulsar) and dedicated server (Magnetar). Runs next to
// JitProbe, whose rig starts it and whose folder (JIT_PROBE_DIR) it writes into:
//   load.tsv    seconds from MySession.Load or LoadMultiplayer to the first update of the ready world
//   sched.tsv   per update: the update, the parallel entity updates in it, voxel jobs waiting and
//               voxel batches running at its end, the tour stop
//   render.tsv  per frame: the CPU time of MyRenderThread.Draw (client with rendering only)
// SCHED_PROBE_STOPS="x y z;x y z" teleports the player there one after another, every
// SCHED_PROBE_STOP_SECONDS from SCHED_PROBE_FIRST_STOP seconds after the world is ready. Stops
// near a planet are put 50 m above its surface.
public class Plugin : IPlugin
{
    public void Init(object gameInstance)
    {
        new Harmony("SchedProbe").PatchAll(typeof(Plugin).Assembly);
        Probe.Log("loaded");
    }

    public void Update() { }

    public void Dispose() { }
}

public static class Probe
{
    private static readonly string Dir = Environment.GetEnvironmentVariable("JIT_PROBE_DIR") ?? ".";
    private static readonly double Seconds = Number("JIT_PROBE_SECONDS", double.PositiveInfinity);
    private static readonly double FirstStop = Number("SCHED_PROBE_FIRST_STOP", 60);
    private static readonly double StopSeconds = Number("SCHED_PROBE_STOP_SECONDS", 20);
    private static readonly Vector3D[] Stops = (
        Environment.GetEnvironmentVariable("SCHED_PROBE_STOPS") ?? ""
    )
        .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
        .Select(s => s.Trim().Split(' '))
        .Select(p => new Vector3D(Parse(p[0]), Parse(p[1]), Parse(p[2])))
        .ToArray();

    private static readonly FieldInfo Precalc = Field("m_instance");
    private static readonly FieldInfo Queue = Field("m_workQueue");
    private static readonly FieldInfo Active = Field("m_activeWorkers");
    private static PropertyInfo queueCount;

    public static long LoadStart;
    public static long ParallelTicks;
    private static readonly StringBuilder Ticks = new(
        "t_s\tupdate_ms\tparallel_ms\tpending\tactive\tstop\n"
    );
    private static readonly StringBuilder Frames = new("t_s\tdraw_ms\n");
    private static long readyAt;
    private static volatile bool done;
    private static bool framesDone;
    private static int stop;

    private static FieldInfo Field(string name) =>
        AccessTools.Field(typeof(MyPrecalcComponent), name)
        ?? throw new MissingFieldException(name);

    private static double Parse(string s) => double.Parse(s, CultureInfo.InvariantCulture);

    private static double Number(string name, double fallback)
    {
        var text = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrEmpty(text) ? fallback : Parse(text);
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    public static void Log(string line) => Append("sched.log", $"{DateTime.UtcNow:O} {line}\n");

    private static void Append(string file, string text)
    {
        Directory.CreateDirectory(Dir);
        File.AppendAllText(Path.Combine(Dir, file), text);
    }

    private static void Flush(StringBuilder lines, string file)
    {
        Append(file, lines.ToString());
        lines.Clear();
    }

    // A stop close to a planet moves to 50 m above its surface
    private static Vector3D AboveSurface(Vector3D position)
    {
        var planet = MyGamePruningStructure.GetClosestPlanet(position);
        if (planet == null)
            return position;
        var center = planet.PositionComp.WorldAABB.Center;
        if (Vector3D.Distance(position, center) > planet.MaximumRadius * 1.1)
            return position;
        return planet.GetClosestSurfacePointGlobal(ref position)
            + Vector3D.Normalize(position - center) * 50;
    }

    public static void Tick(long start)
    {
        var end = Stopwatch.GetTimestamp();
        if (done || MySession.Static?.Ready != true)
            return;
        if (readyAt == 0)
        {
            readyAt = end;
            ParallelTicks = 0;
            Append(
                "load.tsv",
                FormattableString.Invariant($"load_s\n{Ms(end - LoadStart) / 1000:F3}\n")
            );
            return;
        }

        var t = Ms(end - readyAt) / 1000;
        int pending = 0,
            active = 0;
        if (Precalc.GetValue(null) is { } precalc)
        {
            var queue = Queue.GetValue(precalc);
            queueCount ??= queue.GetType().GetProperty("Count");
            pending = (int)queueCount.GetValue(queue);
            active = (int)Active.GetValue(precalc);
        }
        Ticks.Append(
            FormattableString.Invariant(
                $"{t:F3}\t{Ms(end - start):F3}\t{Ms(ParallelTicks):F3}\t{pending}\t{active}\t{stop}\n"
            )
        );
        ParallelTicks = 0;

        if (stop < Stops.Length && t >= FirstStop + stop * StopSeconds)
        {
            var player = MySession.Static.LocalHumanPlayer;
            if (player?.Character == null || player.Character.IsDead)
                Log($"stop {stop} skipped, the player has no character");
            else
                MyMultiplayer.TeleportControlledEntity(AboveSurface(Stops[stop]));
            stop++;
            Log(FormattableString.Invariant($"stop {stop} at {t:F1} s"));
        }

        if (t < Seconds && Ticks.Length < 1 << 16)
            return;
        Flush(Ticks, "sched.tsv");
        if (t >= Seconds)
        {
            if (Stops.Length > 0 && MySession.Static.LocalCharacter is { } character)
                Log($"the player ended at {character.PositionComp.GetPosition()}");
            done = true;
        }
    }

    public static void Frame(long start)
    {
        if (readyAt == 0 || framesDone)
            return;
        var end = Stopwatch.GetTimestamp();
        Frames.Append(
            FormattableString.Invariant($"{Ms(end - readyAt) / 1000:F3}\t{Ms(end - start):F3}\n")
        );
        framesDone = done;
        if (framesDone || Frames.Length >= 1 << 16)
            Flush(Frames, "render.tsv");
    }
}

[HarmonyPatch]
public static class LoadPatch
{
    public static IEnumerable<MethodBase> TargetMethods() =>
        AccessTools
            .GetDeclaredMethods(typeof(MySession))
            .Where(m => m.IsStatic && (m.Name is "Load" or "LoadMultiplayer"));

    public static void Prefix() => Probe.LoadStart = Stopwatch.GetTimestamp();
}

[HarmonyPatch(typeof(MySession), nameof(MySession.Update))]
public static class UpdatePatch
{
    public static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    public static void Postfix(long __state) => Probe.Tick(__state);
}

[HarmonyPatch(typeof(MyParallelEntityUpdateOrchestrator), "PerformParallelUpdate")]
public static class ParallelUpdatePatch
{
    public static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    public static void Postfix(long __state) =>
        Probe.ParallelTicks += Stopwatch.GetTimestamp() - __state;
}

[HarmonyPatch(typeof(MyRenderThread), "Draw")]
public static class DrawPatch
{
    public static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    public static void Postfix(long __state) => Probe.Frame(__state);
}

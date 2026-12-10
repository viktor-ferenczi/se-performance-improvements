using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Threading;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage.Game.Components;
using VRage.ModAPI;
using VRage.Plugins;

namespace GridUpdatesProbe;

// Measurement probe for SE-2595, dedicated server (Magnetar) and client (Pulsar).
// Counts frames from the first session update, skips GUP_WARMUP frames, measures GUP_FRAMES
// frames, writes its tables into GUP_DIR and then DONE into probe.log:
//   frames.tsv  frame, MySession.Update time (main thread busy time), grid dispatches (with
//               GUP_SEQ=1), and with GUP_GRIDTIME=1 the main thread's time in
//               MyCubeGrid.UpdateBeforeSimulation and UpdateAfterSimulation. Patching those two
//               leaves Dispatch, BeginUpdate and EndUpdate inlined into them, as in the game.
//   locks.tsv   with GUP_LOCKS=1: waits for the locks in MyCubeGrid's Schedule, DeSchedule,
//               BeginUpdate and EndUpdate, by lock (the static pending list or a grid's own
//               queues) and thread (main or worker). Times the game's own code, so leave it off
//               where the Performance fix replaces those methods.
//   seq.tsv     with GUP_SEQ=1: per frame and grid, the number of callbacks dispatched and a hash
//               of them in order (queue, parallel flag, priority, method, target)
public class Plugin : IPlugin
{
    public void Init(object gameInstance)
    {
        var harmony = new Harmony("GridUpdatesProbe");
        harmony.PatchAll(typeof(Plugin).Assembly);
        if (Probe.Locks)
            LockProbe.Patch(harmony);
        if (Probe.Seq)
            SeqProbe.Patch(harmony);
        if (Probe.GridTime)
            GridTimeProbe.Patch(harmony);
        Probe.Log($"loaded locks={Probe.Locks} seq={Probe.Seq} gridtime={Probe.GridTime}");
    }

    public void Update() { }

    public void Dispose() { }
}

public static class Probe
{
    public static readonly string Dir =
        Environment.GetEnvironmentVariable("GUP_DIR") ?? Path.GetTempPath();
    public static readonly int Warmup = Env("GUP_WARMUP", 1800);
    public static readonly int Frames = Env("GUP_FRAMES", 3600);
    public static readonly bool Locks = Env("GUP_LOCKS", 0) != 0;
    public static readonly bool Seq = Env("GUP_SEQ", 0) != 0;
    public static readonly bool GridTime = Env("GUP_GRIDTIME", 0) != 0;
    public static readonly double TickMs = 1e3 / Stopwatch.Frequency;

    // Frame number of the session update running now, -1 before the first one
    public static volatile int Frame = -1;
    public static int MainThread;
    public static bool Measuring => Frame >= Warmup && Frame < Warmup + Frames;

    private static readonly StringBuilder FrameLines = new();
    private static long dispatches;
    private static bool done;

    public static int Env(string name, int value) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : value;

    public static void Log(string text)
    {
        Directory.CreateDirectory(Dir);
        File.AppendAllText(Path.Combine(Dir, "probe.log"), $"{DateTime.UtcNow:O} {text}\n");
    }

    public static void CountDispatch()
    {
        if (Measuring)
            Interlocked.Increment(ref dispatches);
    }

    public static void BeginFrame()
    {
        if (MySession.Static?.Ready != true)
            return;
        if (Frame < 0)
        {
            MainThread = Thread.CurrentThread.ManagedThreadId;
            Log("world ready");
        }
        Frame++;
    }

    public static void EndFrame(long ticks)
    {
        if (!Measuring)
        {
            if (Frame == Warmup + Frames && !done)
                Finish();
            return;
        }
        FrameLines.Append(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{Frame - Warmup}\t{ticks * TickMs:F4}\t{Interlocked.Exchange(ref dispatches, 0)}\t{GridTimeProbe.TakeMs():F4}\n"
            )
        );
    }

    private static void Finish()
    {
        done = true;
        File.WriteAllText(
            Path.Combine(Dir, "frames.tsv"),
            "frame\tupdate_ms\tdispatches\tgrid_update_ms\n" + FrameLines
        );
        if (Locks)
            LockProbe.Write();
        if (Seq)
            SeqProbe.Write();
        var lines = FrameLines
            .ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('\t'))
            .ToList();
        var ms = lines
            .Select(l => double.Parse(l[1], CultureInfo.InvariantCulture))
            .OrderBy(x => x)
            .ToList();
        var gridMs = lines.Average(l => double.Parse(l[3], CultureInfo.InvariantCulture));
        Log(
            string.Create(
                CultureInfo.InvariantCulture,
                $"frames={ms.Count} update_ms mean={ms.Average():F3} p50={ms[ms.Count / 2]:F3} p99={ms[(int)(ms.Count * 0.99)]:F3} grid_update_ms mean={gridMs:F4}"
            )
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

// Replaces Monitor.Enter(object, ref bool) in the four methods with a timed one
public static class LockProbe
{
    // [lock kind * 2 + worker]: 0 static pending list, 1 the grid's own queues
    private static readonly long[] Acquired = new long[4];
    private static readonly long[] Contended = new long[4];
    private static readonly long[] Waited = new long[4];
    private static object pendingList;

    public static void Patch(Harmony harmony)
    {
        pendingList = AccessTools.Field(typeof(MyCubeGrid), "m_pendingAddedUpdates").GetValue(null);
        var transpiler = new HarmonyMethod(typeof(LockProbe), nameof(Transpiler));
        foreach (var name in new[] { "Schedule", "DeSchedule", "BeginUpdate", "EndUpdate" })
            harmony.Patch(
                AccessTools.DeclaredMethod(typeof(MyCubeGrid), name),
                transpiler: transpiler
            );
    }

    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions
    )
    {
        var enter = AccessTools.Method(
            typeof(Monitor),
            nameof(Monitor.Enter),
            new[] { typeof(object), typeof(bool).MakeByRefType() }
        );
        var timed = AccessTools.Method(typeof(LockProbe), nameof(Enter));
        foreach (var ci in instructions)
        {
            if (ci.Calls(enter))
                ci.operand = timed;
            yield return ci;
        }
    }

    public static void Enter(object obj, ref bool taken)
    {
        if (!Probe.Measuring)
        {
            Monitor.Enter(obj, ref taken);
            return;
        }
        var slot =
            (obj == pendingList ? 0 : 2)
            + (Thread.CurrentThread.ManagedThreadId == Probe.MainThread ? 0 : 1);
        Interlocked.Increment(ref Acquired[slot]);
        Monitor.TryEnter(obj, ref taken);
        if (taken)
            return;
        var start = Stopwatch.GetTimestamp();
        Monitor.Enter(obj, ref taken);
        Interlocked.Increment(ref Contended[slot]);
        Interlocked.Add(ref Waited[slot], Stopwatch.GetTimestamp() - start);
    }

    public static void Write()
    {
        var sb = new StringBuilder(
            "lock\tthread\tacquired\tcontended\twait_ms\twait_ms_per_frame\n"
        );
        for (var slot = 0; slot < 4; slot++)
        {
            var ms = Waited[slot] * Probe.TickMs;
            sb.Append(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{(slot < 2 ? "static" : "grid")}\t{(slot % 2 == 0 ? "main" : "worker")}\t{Acquired[slot]}\t{Contended[slot]}\t{ms:F2}\t{ms / Probe.Frames:F4}\n"
                )
            );
        }
        File.WriteAllText(Path.Combine(Probe.Dir, "locks.tsv"), sb.ToString());
        Probe.Log("locks\n" + sb);
    }
}

// Hashes the callbacks each dispatch runs. A dispatch runs the entries of the queue that are not
// removed and have the dispatched parallel flag, in list order. Changes to the queue during the
// dispatch are parked, so the list at the start of Dispatch is what runs.
public static class SeqProbe
{
    private static MethodInfo getQueue;
    private static FieldInfo callbackField,
        priorityField,
        parallelField;
    private static readonly ConcurrentDictionary<MethodInfo, ulong> MethodHashes = new();
    private static readonly ConcurrentDictionary<
        (int frame, long grid),
        (ulong hash, int count)
    > Frames = new();

    public static void Patch(Harmony harmony)
    {
        getQueue = AccessTools.DeclaredMethod(typeof(MyCubeGrid), "GetQueue");
        var update = AccessTools.Inner(typeof(MyCubeGrid), "Update");
        callbackField = AccessTools.Field(update, "Callback");
        priorityField = AccessTools.Field(update, "Priority");
        parallelField = AccessTools.Field(update, "Parallel");
        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(MyCubeGrid), "Dispatch"),
            prefix: new HarmonyMethod(typeof(SeqProbe), nameof(DispatchPrefix))
        );
    }

    private static void DispatchPrefix(MyCubeGrid __instance, object[] __args)
    {
        Probe.CountDispatch();
        if (!Probe.Measuring)
            return;
        var queue = __args[0];
        var parallel = (bool)__args[1];
        var q = Convert.ToInt32(queue);
        var list = (IList)getQueue.Invoke(__instance, new[] { queue });
        var hash = Mix(14695981039346656037UL, (ulong)(q * 2 + (parallel ? 1 : 0)));
        var count = 0;
        foreach (var entry in list)
        {
            var callback = (Action)callbackField.GetValue(entry);
            if (callback == null || (bool)parallelField.GetValue(entry) != parallel)
                continue;
            count++;
            hash = Mix(hash, (ulong)(int)priorityField.GetValue(entry));
            hash = Mix(
                hash,
                MethodHashes.GetOrAdd(
                    callback.Method,
                    m => Text($"{m.DeclaringType?.FullName}.{m.Name}")
                )
            );
            hash = Mix(hash, TargetId(callback.Target));
        }
        // A grid is dispatched by one thread at a time, in the same order every frame
        Frames.AddOrUpdate(
            (Probe.Frame - Probe.Warmup, __instance.EntityId),
            (hash, count),
            (_, old) => (Mix(old.hash, hash), old.count + count)
        );
    }

    private static ulong TargetId(object target) =>
        target switch
        {
            null => 0,
            IMyEntity entity => (ulong)entity.EntityId,
            MyEntityComponentBase component => Mix(
                (ulong)(component.Entity?.EntityId ?? 0),
                Text(component.GetType().FullName)
            ),
            _ => Text(target.GetType().FullName),
        };

    private static ulong Text(string text)
    {
        var hash = 14695981039346656037UL;
        foreach (var ch in text ?? "")
            hash = Mix(hash, ch);
        return hash;
    }

    private static ulong Mix(ulong hash, ulong value) => (hash ^ value) * 1099511628211UL;

    public static void Write()
    {
        var sb = new StringBuilder("frame\tgrid\tcallbacks\thash\n");
        foreach (var p in Frames.OrderBy(p => p.Key.frame).ThenBy(p => p.Key.grid))
            sb.Append($"{p.Key.frame}\t{p.Key.grid}\t{p.Value.count}\t{p.Value.hash:x16}\n");
        File.WriteAllText(Path.Combine(Probe.Dir, "seq.tsv"), sb.ToString());
    }
}

// Main thread time in the grids' synchronous update methods
public static class GridTimeProbe
{
    private static long ticks;

    public static double TakeMs() => Interlocked.Exchange(ref ticks, 0) * Probe.TickMs;

    public static void Patch(Harmony harmony)
    {
        var prefix = new HarmonyMethod(typeof(GridTimeProbe), nameof(Prefix));
        var postfix = new HarmonyMethod(typeof(GridTimeProbe), nameof(Postfix));
        foreach (var name in new[] { "UpdateBeforeSimulation", "UpdateAfterSimulation" })
            harmony.Patch(
                AccessTools.DeclaredMethod(typeof(MyCubeGrid), name),
                prefix: prefix,
                postfix: postfix
            );
    }

    private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void Postfix(long __state)
    {
        if (Probe.Measuring)
            Interlocked.Add(ref ticks, Stopwatch.GetTimestamp() - __state);
    }
}

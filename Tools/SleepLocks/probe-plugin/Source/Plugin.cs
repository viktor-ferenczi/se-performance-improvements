using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.GameSystems;
using Sandbox.Game.World;
using VRage.Game.Entity;
using VRage.Plugins;

namespace SleepProbe;

// Test plugin for SE-2601. Writes into SLEEP_PROBE_DIR every 10 s:
//
// ticks.log  tick rate, tick time percentiles and the main thread's busy time per tick
//            (MySession.Update, so not the wait for the next tick)
// calls.log  with SLEEP_PROBE_COUNT=1: calls per tick of each game method whose Performance
//            prefix asks ForcedSleepService (IsSlept or HoldActivation), how many of them ran
//            on the main thread, and how many threads made them. Counting adds prefixes to
//            those methods, so leave it off in timing runs.
public class Plugin : IPlugin
{
    private static readonly string Dir = Environment.GetEnvironmentVariable("SLEEP_PROBE_DIR");
    private static readonly bool Count =
        Environment.GetEnvironmentVariable("SLEEP_PROBE_COUNT") == "1";

    private readonly Stopwatch window = new();
    private readonly List<double> ticks = new(1024);
    private long last;
    private int tick;
    private int windowStart;

    // Main thread time in MySession.Update per tick, in Stopwatch ticks
    internal static readonly List<long> Busy = new(1024);

    internal static int MainThread;

    // Target name, sleep checks per call
    private static readonly (string Name, MethodBase Method, int Checks)[] Targets =
    {
        (
            "MyCubeGrid.ActivatePhysics",
            AccessTools.Method(typeof(MyCubeGrid), nameof(MyCubeGrid.ActivatePhysics)),
            1
        ),
        (
            "MyMotorStator.ActivatePhysics",
            AccessTools.Method(typeof(MyMotorStator), "ActivatePhysics"),
            2
        ),
        (
            "MyMotorSuspension.ActivatePhysics",
            AccessTools.Method(typeof(MyMotorSuspension), "ActivatePhysics"),
            2
        ),
        (
            "MyThrusterBlockThrustComponent.UpdateBeforeSimulation",
            AccessTools.Method(
                AccessTools.TypeByName(
                    "Sandbox.Game.EntityComponents.MyThrusterBlockThrustComponent"
                ),
                "UpdateBeforeSimulation",
                new[] { typeof(bool), typeof(MyEntity) }
            ),
            1
        ),
        ("MyGridGyroSystem.Update", AccessTools.Method(typeof(MyGridGyroSystem), "Update"), 1),
        (
            "HkEntity.Activate",
            AccessTools.Method(typeof(Havok.HkEntity), nameof(Havok.HkEntity.Activate)),
            1
        ),
        (
            "HkEntity.ActivateAsCriticalOperation",
            AccessTools.Method(
                typeof(Havok.HkEntity),
                nameof(Havok.HkEntity.ActivateAsCriticalOperation)
            ),
            1
        ),
    };

    private static readonly long[] Calls = new long[Targets.Length];
    private static readonly long[] MainCalls = new long[Targets.Length];
    private static readonly HashSet<int>[] Threads = Targets
        .Select(_ => new HashSet<int>())
        .ToArray();

    public void Init(object gameInstance)
    {
        if (Dir == null)
            return;
        Directory.CreateDirectory(Dir);
        var harmony = new Harmony("SleepProbe");
        harmony.PatchAll(typeof(Plugin).Assembly);
        if (!Count)
            return;
        for (var i = 0; i < Targets.Length; i++)
        {
            // One prefix per target, told apart by a generated stub index
            var prefix = typeof(Plugin).GetMethod(
                $"Count{i}",
                BindingFlags.Static | BindingFlags.NonPublic
            );
            harmony.Patch(
                Targets[i].Method,
                prefix: new HarmonyMethod(prefix) { priority = Priority.First }
            );
        }
    }

    public void Dispose() { }

    private static void Hit(int i)
    {
        Interlocked.Increment(ref Calls[i]);
        var id = Environment.CurrentManagedThreadId;
        if (id == MainThread)
            Interlocked.Increment(ref MainCalls[i]);
        lock (Threads[i])
            Threads[i].Add(id);
    }

    private static void Count0() => Hit(0);

    private static void Count1() => Hit(1);

    private static void Count2() => Hit(2);

    private static void Count3() => Hit(3);

    private static void Count4() => Hit(4);

    private static void Count5() => Hit(5);

    private static void Count6() => Hit(6);

    public void Update()
    {
        if (Dir == null || MySession.Static?.Ready != true)
            return;

        MainThread = Environment.CurrentManagedThreadId;
        tick++;
        Ticks();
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
            windowStart = tick;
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
        double P(double q) => n == 0 ? 0 : ticks[Math.Min(n - 1, (int)(q * n))];
        Write(
            "ticks.log",
            string.Format(
                CultureInfo.InvariantCulture,
                "{0:O} tick={1} ticks={2} ups={3:F2} mean_ms={4:F3} p50_ms={5:F2} p99_ms={6:F2} max_ms={7:F2} busy_mean_ms={8:F3} busy_p50_ms={9:F3} busy_p99_ms={10:F2} busy_max_ms={11:F2}\n",
                DateTime.UtcNow,
                tick,
                n,
                n / secs,
                n == 0 ? 0 : ticks.Sum() / n,
                P(0.5),
                P(0.99),
                n == 0 ? 0 : ticks[n - 1],
                m == 0 ? 0 : busy.Sum() / m,
                B(0.5),
                B(0.99),
                m == 0 ? 0 : busy[m - 1]
            )
        );

        if (Count)
        {
            var span = Math.Max(1, tick - windowStart);
            double checks = 0,
                mainChecks = 0;
            var parts = new List<string>();
            for (var i = 0; i < Targets.Length; i++)
            {
                var calls = Interlocked.Exchange(ref Calls[i], 0);
                var main = Interlocked.Exchange(ref MainCalls[i], 0);
                int threads;
                lock (Threads[i])
                {
                    threads = Threads[i].Count;
                    Threads[i].Clear();
                }
                checks += calls * Targets[i].Checks;
                mainChecks += main * Targets[i].Checks;
                if (calls > 0)
                    parts.Add(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "{0}={1:F1}/tick(main {2:F1}, threads {3})",
                            Targets[i].Name,
                            (double)calls / span,
                            (double)main / span,
                            threads
                        )
                    );
            }
            Write(
                "calls.log",
                string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:O} tick={1} checks_per_tick={2:F1} main_checks_per_tick={3:F1} {4}\n",
                    DateTime.UtcNow,
                    tick,
                    checks / span,
                    mainChecks / span,
                    string.Join(" ", parts)
                )
            );
        }

        ticks.Clear();
        windowStart = tick;
        window.Restart();
    }
}

[HarmonyPatch(typeof(MySession), nameof(MySession.Update))]
internal static class SessionUpdateTiming
{
    private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void Postfix(long __state) =>
        Plugin.Busy.Add(Stopwatch.GetTimestamp() - __state);
}

using System;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;
using Sandbox.Game.World;
using VRage.FileSystem;
using VRage.Plugins;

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
        new Harmony("JitProbe").PatchAll(typeof(Plugin).Assembly);
        Probe.Log("loaded");
    }

    public void Update() { }

    public void Dispose() => Probe.Flush();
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

    private static readonly string Dir =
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

    public static TickStart Begin() =>
        new()
        {
            Timestamp = Stopwatch.GetTimestamp(),
            JitUs = JitUs(true),
            Methods = Methods(true),
        };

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

[HarmonyPatch(typeof(MySession), nameof(MySession.Update))]
public static class MySessionUpdatePatch
{
    public static void Prefix(out TickStart __state) => __state = Probe.Begin();

    public static void Postfix(TickStart __state) => Probe.End(__state);
}

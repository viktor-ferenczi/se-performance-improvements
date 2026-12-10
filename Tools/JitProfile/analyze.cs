#:package Microsoft.Diagnostics.Tracing.TraceEvent@3.2.4
// SE-2584 JIT report: joins the JitProbe tick events with the runtime's JIT, loader, GC
// suspension, contention and exception events of one dotnet-trace recording (rig.py --trace).
//
//     dotnet run analyze.cs -- <trace.nettrace|trace.etl> <out dir> [--top N]
//
// A .etl file (PerfView or another ETW recording on Windows, for .NET Framework) works too; the
// probe has no JitInfo there, so the per-tick JIT time comes from the trace's JIT events.
//
// Writes report.md (printed too), methods.tsv (every method compiled, load included),
// precompile.tsv (the game thread's first compiles after the world was ready, the list to compile
// at load) and ticks.tsv (every tick with its JIT, suspension and contention time). The game thread is
// the thread that writes the JitProbe tick events.

using System.Globalization;
using System.Text;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: dotnet run analyze.cs -- <trace.nettrace> <out dir> [--top N]");
    return 2;
}
string tracePath = args[0];
string outDir = args[1];
int top = args.Length > 3 && args[2] == "--top" ? int.Parse(args[3]) : 40;
Directory.CreateDirectory(outDir);

var ticks = new List<Tick>();
double readyMs = double.NaN;
int gameThread = -1;
var modules = new Dictionary<long, string>();
var starts = new Dictionary<(int, long), double>();
var jits = new List<Jit>();
var suspends = new List<Suspend>();
var openSuspend = new Dictionary<int, (double, string)>();
var contention = new List<(int Thread, double Start, double Ms)>();
var openContention = new Dictionary<int, double>();
var exceptions = new List<(int Thread, double At, string Type)>();
double traceEndMs = 0;
int gameProcess = -1;
bool truncated = false;
var multicoreJit = new List<(int Process, string Text)>();
var multicoreJitReturned = new List<int>();

using (
    TraceEventDispatcher source = tracePath.EndsWith(".etl", StringComparison.OrdinalIgnoreCase)
        ? new ETWTraceEventSource(tracePath)
        : new EventPipeEventSource(tracePath)
)
{
    var clr = source.Clr;
    var rundown = new ClrRundownTraceEventParser(source);
    var runtimePrivate = new ClrPrivateTraceEventParser(source);
    runtimePrivate.ClrMulticoreJitCommon += e =>
        multicoreJit.Add(
            (
                e.ProcessID,
                $"{e.TimeStampRelativeMSec / 1000:F1} s {e.String1} {e.String2} {e.Int1} {e.Int2} {e.Int3}"
            )
        );
    runtimePrivate.ClrMulticoreJitMethodCodeReturned += e => multicoreJitReturned.Add(e.ProcessID);

    source.Dynamic.All += e =>
    {
        if (e.ProviderName != "JitProbe")
            return;
        gameProcess = e.ProcessID;
        if (e.EventName == "Tick")
        {
            gameThread = e.ThreadID;
            ticks.Add(
                new Tick(
                    e.TimeStampRelativeMSec,
                    (int)(long)e.PayloadByName("frame"),
                    (long)e.PayloadByName("updateUs") / 1000.0,
                    (long)e.PayloadByName("jitUs") / 1000.0
                )
            );
        }
        else if (e.EventName == "Ready")
            readyMs = e.TimeStampRelativeMSec;
    };

    void Module(long id, string path) => modules[id] = path;
    clr.LoaderModuleLoad += e => Module(e.ModuleID, e.ModuleILPath);
    rundown.LoaderModuleDCStop += e => Module(e.ModuleID, e.ModuleILPath);

    clr.MethodJittingStarted += e => starts[(e.ThreadID, e.MethodID)] = e.TimeStampRelativeMSec;
    clr.MethodLoadVerbose += e =>
    {
        if (!starts.Remove((e.ThreadID, e.MethodID), out double start))
            return; // ReadyToRun code being restored, not compiled
        jits.Add(
            new Jit(
                e.ProcessID,
                e.ThreadID,
                start,
                e.TimeStampRelativeMSec - start,
                $"{e.MethodNamespace}::{e.MethodName}",
                e.MethodSignature,
                e.OptimizationTier,
                e.ModuleID,
                e.IsDynamic
            )
        );
    };

    clr.GCSuspendEEStart += e =>
        openSuspend[e.ThreadID] = (e.TimeStampRelativeMSec, e.Reason.ToString());
    clr.GCRestartEEStop += e =>
    {
        if (openSuspend.Remove(e.ThreadID, out var s))
            suspends.Add(
                new Suspend(e.ProcessID, s.Item1, e.TimeStampRelativeMSec - s.Item1, s.Item2)
            );
    };
    clr.ContentionStart += e => openContention[e.ThreadID] = e.TimeStampRelativeMSec;
    clr.ContentionStop += e =>
    {
        if (openContention.Remove(e.ThreadID, out double s))
            contention.Add((e.ThreadID, s, e.TimeStampRelativeMSec - s));
    };
    clr.ExceptionStart += e =>
        exceptions.Add((e.ThreadID, e.TimeStampRelativeMSec, e.ExceptionType));
    source.AllEvents += e => traceEndMs = e.TimeStampRelativeMSec;

    try
    {
        source.Process();
    }
    catch (Exception e) when (e is FormatException or EndOfStreamException)
    {
        // A trace cut off by a killed dotnet-trace still has everything up to the cut
        truncated = true;
    }
}

// ETW records every process on the machine; keep the one that wrote the tick events. Thread ids
// are unique across processes, so the contention and exception lists need no filter.
jits.RemoveAll(j => j.Process != gameProcess);
suspends.RemoveAll(s => s.Process != gameProcess);

if (ticks.Count == 0)
{
    Console.Error.WriteLine(
        "no JitProbe tick events in the trace; was the JitProbe provider enabled and the world ready?"
    );
    return 1;
}
ticks.Sort((a, b) => a.End.CompareTo(b.End));
if (double.IsNaN(readyMs))
    readyMs = ticks[0].End - ticks[0].UpdateMs;
double playStart = ticks[0].End - ticks[0].UpdateMs;
double IntervalMs(int i) => i == 0 ? ticks[0].UpdateMs : ticks[i].End - ticks[i - 1].End;

string Origin(Jit j)
{
    if (j.Dynamic)
        return j.Name.Contains("DMD<") || j.Name.Contains("_Patch") ? "harmony" : "dynamic";
    string path = modules.GetValueOrDefault(j.Module, "");
    string file = Path.GetFileNameWithoutExtension(path);
    if (
        file.StartsWith("Sandbox")
        || file.StartsWith("VRage")
        || file.StartsWith("SpaceEngineers")
        || file == "HavokWrapper"
        || file == "ProtoBuf.Net"
        || file == "ProtoBuf.Net.Core"
    )
        return "game";
    if (
        file.StartsWith("System")
        || file.StartsWith("Microsoft")
        || file is "mscorlib" or "netstandard"
    )
        return "bcl";
    if (file is "0Harmony" || file.StartsWith("MonoMod"))
        return "harmony";
    if (
        path.Contains("Magnetar")
        || path.Contains("Pulsar")
        || path.Contains("DevFolder")
        || path.Contains("Plugins")
    )
        return "plugin";
    if (path == "" || !path.Contains('/'))
        return "in-memory"; // mods, PB scripts and source-built plugins compiled by the game or loader
    return "other";
}

string TierGroup(OptimizationTier t) =>
    t switch
    {
        OptimizationTier.QuickJitted or OptimizationTier.MinOptJitted => "tier0",
        OptimizationTier.Optimized => "optimized", // not tiered: dynamic methods, loops without OSR, AggressiveOptimization
        OptimizationTier.OptimizedTier1OSR => "osr",
        OptimizationTier.QuickJittedInstrumented or OptimizationTier.OptimizedTier1Instrumented =>
            "instrumented",
        OptimizationTier.OptimizedTier1 => "tier1",
        _ => t.ToString(),
    };

// Index of the tick whose window (previous tick end, this tick end] holds the time
int TickAt(double t)
{
    int lo = 0,
        hi = ticks.Count - 1;
    if (t <= playStart || t > ticks[hi].End)
        return -1;
    while (lo < hi)
    {
        int mid = (lo + hi) / 2;
        if (ticks[mid].End < t)
            lo = mid + 1;
        else
            hi = mid;
    }
    return lo;
}

var perTick = ticks.Select(_ => new TickStats()).ToArray();
foreach (var j in jits.Where(j => j.Thread == gameThread))
{
    int i = TickAt(j.Start);
    if (i < 0)
        continue;
    var s = perTick[i];
    bool inUpdate = j.Start >= ticks[i].End - ticks[i].UpdateMs;
    s.TraceJitMs += j.Ms;
    if (inUpdate)
    {
        s.TraceJitInUpdateMs += j.Ms;
        s.MethodsInUpdate++;
    }
    s.Methods.Add(j);
}
foreach (var p in suspends)
{
    for (int i = Math.Max(0, TickAt(p.Start)); i >= 0 && i < ticks.Count; i++)
    {
        double from = ticks[i].End - ticks[i].UpdateMs;
        double overlap = Math.Min(ticks[i].End, p.Start + p.Ms) - Math.Max(from, p.Start);
        if (overlap > 0)
        {
            if (p.Reason.Contains("GC"))
                perTick[i].GcSuspendMs += overlap;
            else
                perTick[i].OtherSuspendMs += overlap;
        }
        if (ticks[i].End >= p.Start + p.Ms)
            break;
    }
}
foreach (var c in contention.Where(c => c.Thread == gameThread))
{
    int i = TickAt(c.Start);
    if (i >= 0)
        perTick[i].ContentionMs += c.Ms;
}
foreach (var x in exceptions.Where(x => x.Thread == gameThread))
{
    int i = TickAt(x.At);
    if (i >= 0)
        perTick[i].Exceptions++;
}

// .NET Framework has no JitInfo: the probe sends -1, so take the trace's JIT time in the update
if (ticks.Any(t => t.JitMs < 0))
    for (int i = 0; i < ticks.Count; i++)
        ticks[i] = ticks[i] with { JitMs = perTick[i].TraceJitInUpdateMs };

const double Budget = 1000.0 / 60;
var report = new StringBuilder();
void P(string line = "") => report.AppendLine(line);
string F(double v) => v.ToString("F1");

double playMs = ticks[^1].End - playStart;
var load = jits.Where(j => j.Start < readyMs).ToList();
var play = jits.Where(j => j.Start >= readyMs).ToList();
var gamePlay = play.Where(j => j.Thread == gameThread).ToList();
int hitches = ticks.Count(t => t.UpdateMs > Budget);
var hitchIdx = Enumerable.Range(0, ticks.Count).Where(i => ticks[i].UpdateMs > Budget).ToList();
double hitchExcess = hitchIdx.Sum(i => ticks[i].UpdateMs - Budget);
double hitchJit = hitchIdx.Sum(i => ticks[i].JitMs);

P($"# JIT report: {Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(tracePath)))}");
P();
if (truncated)
    P("The trace file is cut off (dotnet-trace was killed); this report covers it up to the cut.");
P(
    $"Trace {F(traceEndMs / 1000)} s; world ready at {F(readyMs / 1000)} s; {ticks.Count} ticks in {F(playMs / 1000)} s of play after that."
);
P(
    $"Game thread: {gameThread}. JitInfo says the game thread spent {F(ticks.Sum(t => t.JitMs))} ms in the JIT inside session updates; the trace's JIT events on that thread add up to {F(perTick.Sum(s => s.TraceJitInUpdateMs))} ms inside updates ({perTick.Sum(s => s.MethodsInUpdate)} methods) and {F(perTick.Sum(s => s.TraceJitMs))} ms over the whole ticks."
);
P();
P("## Ticks");
P();
P("| | count | share |");
P("|---|---:|---:|");
P($"| ticks | {ticks.Count} | |");
foreach (double limit in new[] { Budget, 33.3, 50, 100 })
{
    int n = ticks.Count(t => t.UpdateMs > limit);
    P($"| update over {limit:F1} ms | {n} | {100.0 * n / ticks.Count:F2}% |");
}
int jitTicks = ticks.Count(t => t.JitMs > 0);
P($"| with game thread JIT | {jitTicks} | {100.0 * jitTicks / ticks.Count:F2}% |");
P($"| over budget with JIT | {hitchIdx.Count(i => ticks[i].JitMs > 0)} | |");
P(
    $"| over budget, JIT is >= half the excess | {hitchIdx.Count(i => ticks[i].JitMs >= 0.5 * (ticks[i].UpdateMs - Budget))} | |"
);
P();
P(
    $"Mean update {ticks.Average(t => t.UpdateMs):F2} ms, p99 {Percentile(ticks.Select(t => t.UpdateMs), 0.99):F1} ms, max {ticks.Max(t => t.UpdateMs):F1} ms."
);
P(
    $"Over budget ticks spent {F(hitchExcess)} ms beyond 16.7 ms; JIT on the game thread was {F(hitchJit)} ms of that ({(hitchExcess > 0 ? 100 * hitchJit / hitchExcess : 0):F1}%)."
);
P(
    $"Non-GC runtime suspensions inside updates: {F(perTick.Sum(s => s.OtherSuspendMs))} ms; GC suspensions: {F(perTick.Sum(s => s.GcSuspendMs))} ms; game thread lock contention: {F(perTick.Sum(s => s.ContentionMs))} ms; exceptions on the game thread: {perTick.Sum(s => s.Exceptions)}."
);
P();

P("## JIT by phase, thread and tier");
P();
P("| phase | thread | tier | methods | ms | max ms |");
P("|---|---|---|---:|---:|---:|");
foreach (
    var g in jits.GroupBy(j =>
            (
                Phase: j.Start < readyMs ? "load" : "play",
                Thread: j.Thread == gameThread ? "game" : "other",
                Tier: TierGroup(j.Tier)
            )
        )
        .OrderBy(g => g.Key.Phase == "play")
        .ThenBy(g => g.Key.Thread)
        .ThenByDescending(g => g.Sum(j => j.Ms))
)
    P(
        $"| {g.Key.Phase} | {g.Key.Thread} | {g.Key.Tier} | {g.Count()} | {F(g.Sum(j => j.Ms))} | {g.Max(j => j.Ms):F1} |"
    );
P();

P("## JIT after load by thread (top 8)");
P();
P("| thread | methods | ms | max ms | tier0 | osr | tier1 + instrumented |");
P("|---|---:|---:|---:|---:|---:|---:|");
foreach (var g in play.GroupBy(j => j.Thread).OrderByDescending(g => g.Sum(j => j.Ms)).Take(8))
    P(
        $"| {(g.Key == gameThread ? "game" : g.Key.ToString())} | {g.Count()} | {F(g.Sum(j => j.Ms))} | {g.Max(j => j.Ms):F1} | {g.Count(j => TierGroup(j.Tier) == "tier0")} | {g.Count(j => TierGroup(j.Tier) == "osr")} | {g.Count(j => TierGroup(j.Tier) is "tier1" or "instrumented")} |"
    );
P();

P("## Game thread JIT after load, by origin");
P();
P("| origin | methods | ms | in over-budget ticks ms |");
P("|---|---:|---:|---:|");
var hitchSet = new HashSet<Jit>(hitchIdx.SelectMany(i => perTick[i].Methods));
foreach (var g in gamePlay.GroupBy(Origin).OrderByDescending(g => g.Sum(j => j.Ms)))
    P(
        $"| {g.Key} | {g.Count()} | {F(g.Sum(j => j.Ms))} | {F(g.Where(hitchSet.Contains).Sum(j => j.Ms))} |"
    );
P();

P("## Over time (game thread, per minute of play)");
P();
P(
    "| minute | ticks | over budget | with JIT | JIT ms | methods | tier0 | osr | other threads JIT ms | non-GC suspend ms | max update ms |"
);
P("|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
for (int m = 0; m * 60000.0 < playMs; m++)
{
    double from = playStart + m * 60000.0,
        to = from + 60000.0;
    var idx = Enumerable
        .Range(0, ticks.Count)
        .Where(i => ticks[i].End > from && ticks[i].End <= to)
        .ToList();
    if (idx.Count == 0)
        continue;
    var gm = gamePlay.Where(j => j.Start > from && j.Start <= to).ToList();
    double otherMs = play.Where(j => j.Thread != gameThread && j.Start > from && j.Start <= to)
        .Sum(j => j.Ms);
    P(
        $"| {m} | {idx.Count} | {idx.Count(i => ticks[i].UpdateMs > Budget)} | {idx.Count(i => ticks[i].JitMs > 0)} | {F(idx.Sum(i => ticks[i].JitMs))} | {gm.Count} | {gm.Count(j => TierGroup(j.Tier) == "tier0")} | {gm.Count(j => TierGroup(j.Tier) == "osr")} | {F(otherMs)} | {F(idx.Sum(i => perTick[i].OtherSuspendMs))} | {idx.Max(i => ticks[i].UpdateMs):F1} |"
    );
}
P();

P($"## Top {Math.Min(top, 25)} ticks by game thread JIT time");
P();
P(
    "| frame | t s | update ms | JIT ms | methods | non-GC suspend ms | GC suspend ms | top methods |"
);
P("|---:|---:|---:|---:|---:|---:|---:|---|");
foreach (
    int i in Enumerable
        .Range(0, ticks.Count)
        .Where(i => ticks[i].JitMs > 0)
        .OrderByDescending(i => ticks[i].JitMs)
        .Take(Math.Min(top, 25))
)
{
    var t = ticks[i];
    var names = string.Join(
        "; ",
        perTick[i]
            .Methods.OrderByDescending(j => j.Ms)
            .Take(3)
            .Select(j => $"{Short(j.Name)} {j.Ms:F1}")
    );
    P(
        $"| {t.Frame} | {(t.End - playStart) / 1000:F1} | {t.UpdateMs:F1} | {t.JitMs:F1} | {perTick[i].MethodsInUpdate} | {perTick[i].OtherSuspendMs:F1} | {perTick[i].GcSuspendMs:F1} | {names} |"
    );
}
P();

P($"## Top {top} methods compiled on the game thread after load");
P();
P("| ms | count | tier | origin | method |");
P("|---:|---:|---|---|---|");
foreach (
    var g in gamePlay
        .GroupBy(j => (j.Name, Tier: TierGroup(j.Tier)))
        .OrderByDescending(g => g.Sum(j => j.Ms))
        .Take(top)
)
    P(
        $"| {g.Sum(j => j.Ms):F2} | {g.Count()} | {g.Key.Tier} | {Origin(g.First())} | `{g.Key.Name}` |"
    );
P();

P("## Multicore JIT (ProfileOptimization)");
P();
var mcj = multicoreJit.Where(m => m.Process == gameProcess).Select(m => m.Text).ToList();
P(
    mcj.Count == 0
        ? "No multicore JIT events (the runtime's private provider was not recorded, or nothing started a profile)."
        : $"{multicoreJitReturned.Count(p => p == gameProcess)} methods were taken from the background player's precompiled code. Events:"
);

// Module dependencies and the player's progress lines are many; keep their count and the last one
foreach (string kind in new[] { "ADDMODULEDEPENDENCY", "PLAYERSUMMARY" })
{
    var lines = mcj.Where(l => l.Contains($" {kind} ")).ToList();
    if (lines.Count > 0)
        P($"- {lines.Count} {kind} events, the last: {lines[^1]}");
}
foreach (
    string line in mcj.Where(l =>
            !l.Contains(" ADDMODULEDEPENDENCY ") && !l.Contains(" PLAYERSUMMARY ")
        )
        .Take(20)
)
    P($"- {line}");
P();

P("## Runtime suspensions after load");
P();
P("| reason | count | total ms | max ms |");
P("|---|---:|---:|---:|");
foreach (
    var g in suspends
        .Where(s => s.Start >= readyMs)
        .GroupBy(s => s.Reason)
        .OrderByDescending(g => g.Sum(s => s.Ms))
)
    P($"| {g.Key} | {g.Count()} | {F(g.Sum(s => s.Ms))} | {g.Max(s => s.Ms):F2} |");

File.WriteAllText(Path.Combine(outDir, "report.md"), report.ToString());
Console.Write(report);

using (var w = new StreamWriter(Path.Combine(outDir, "methods.tsv")))
{
    w.WriteLine("t_s\tthread\tphase\ttier\torigin\tms\tin_frame\tmethod\tsignature");
    foreach (var j in jits.OrderBy(j => j.Start))
    {
        int i = j.Thread == gameThread ? TickAt(j.Start) : -1;
        w.WriteLine(
            $"{(j.Start - readyMs) / 1000:F3}\t{(j.Thread == gameThread ? "game" : j.Thread.ToString())}\t{(j.Start < readyMs ? "load" : "play")}\t{TierGroup(j.Tier)}\t{Origin(j)}\t{j.Ms:F3}\t{(i >= 0 ? ticks[i].Frame : "")}\t{j.Name}\t{j.Signature}"
        );
    }
}

// The candidates for compiling at load (SE-2585): first compiles on the game thread after the
// world was ready. Tier-1, instrumented and OSR compiles happen later by design.
using (var w = new StreamWriter(Path.Combine(outDir, "precompile.tsv")))
{
    w.WriteLine("ms\tcount\torigin\tmethod\tsignature");
    foreach (
        var g in gamePlay
            .Where(j => TierGroup(j.Tier) is "tier0" or "optimized")
            .GroupBy(j => (j.Name, j.Signature))
            .OrderByDescending(g => g.Sum(j => j.Ms))
    )
        w.WriteLine(
            $"{g.Sum(j => j.Ms):F3}\t{g.Count()}\t{Origin(g.First())}\t{g.Key.Name}\t{g.Key.Signature}"
        );
}
using (var w = new StreamWriter(Path.Combine(outDir, "ticks.tsv")))
{
    w.WriteLine(
        "frame\tt_s\tupdate_ms\tinterval_ms\tjit_ms\tjit_methods\ttrace_jit_ms\tnon_gc_suspend_ms\tgc_suspend_ms\tcontention_ms\texceptions"
    );
    for (int i = 0; i < ticks.Count; i++)
    {
        var t = ticks[i];
        var s = perTick[i];
        w.WriteLine(
            $"{t.Frame}\t{(t.End - playStart) / 1000:F3}\t{t.UpdateMs:F3}\t{IntervalMs(i):F3}\t{t.JitMs:F3}\t{s.MethodsInUpdate}\t{s.TraceJitMs:F3}\t{s.OtherSuspendMs:F3}\t{s.GcSuspendMs:F3}\t{s.ContentionMs:F3}\t{s.Exceptions}"
        );
    }
}
return 0;

static string Short(string name) => name.Length > 90 ? name[..87] + "..." : name;

static double Percentile(IEnumerable<double> values, double p)
{
    var sorted = values.OrderBy(v => v).ToArray();
    return sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)(p * sorted.Length))];
}

record Tick(double End, int Frame, double UpdateMs, double JitMs);

record Jit(
    int Process,
    int Thread,
    double Start,
    double Ms,
    string Name,
    string Signature,
    OptimizationTier Tier,
    long Module,
    bool Dynamic
);

record Suspend(int Process, double Start, double Ms, string Reason);

class TickStats
{
    public double TraceJitMs;
    public double TraceJitInUpdateMs;
    public int MethodsInUpdate;
    public double OtherSuspendMs;
    public double GcSuspendMs;
    public double ContentionMs;
    public int Exceptions;
    public readonly List<Jit> Methods = new();
}

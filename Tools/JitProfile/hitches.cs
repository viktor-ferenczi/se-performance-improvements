#:package Microsoft.Diagnostics.Tracing.TraceEvent@3.2.4
// SE-2835 hitch profile: what the game thread did in the long ticks of a rig.py --sample trace.
//
//     dotnet run hitches.cs -- <trace.nettrace> [--over MS] [--frames A-B,C] [--top N] [--thread game|all]
//
// A tick runs from the end of the previous JitProbe tick event to the end of its own, so work
// between two MySession.Update calls (the game's invoke queue, where a parallel entity init
// lands) counts to the next tick. Selected are the ticks longer than --over ms (default 50) or the
// frames listed. Prints, over the samples of the game thread in those ticks, the methods with
// the most inclusive and exclusive time and the hottest call paths (callee chains of 4 frames
// from the bottom), in ms at the sampler's 1 ms period, then one line per selected tick with
// its top exclusive methods. --root TEXT counts the samples of any thread whose stack has a frame
// containing TEXT, cut above that frame, for example --root CallInitEntity for the parallel init.

using System.Globalization;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

if (args.Length < 1)
{
    Console.Error.WriteLine(
        "usage: dotnet run hitches.cs -- <trace.nettrace> [--over MS] [--frames A-B,C] [--top N] [--thread game|all] [--root TEXT]"
    );
    return 2;
}
double overMs = 50;
int top = 40;
bool allThreads = false;
string root = null;
var frames = new HashSet<long>();
for (int i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--over":
            overMs = double.Parse(args[++i]);
            break;
        case "--top":
            top = int.Parse(args[++i]);
            break;
        case "--thread":
            allThreads = args[++i] == "all";
            break;
        case "--root":
            root = args[++i];
            allThreads = true;
            break;
        case "--frames":
            foreach (var part in args[++i].Split(','))
            {
                var range = part.Split('-');
                long a = long.Parse(range[0]),
                    b = range.Length > 1 ? long.Parse(range[1]) : a;
                for (long f = a; f <= b; f++)
                    frames.Add(f);
            }
            break;
    }
}

var etlx = TraceLog.CreateFromEventPipeDataFile(
    args[0],
    null,
    new TraceLogOptions { ContinueOnError = true }
);
using var log = new TraceLog(etlx);

// Pass 1: tick ends on the game thread
var ticks = new List<(long Frame, double End, double IntervalMs, int Thread)>();
double lastEnd = double.NaN;
foreach (var e in log.Events)
{
    if (e.ProviderName != "JitProbe" || e.EventName != "Tick")
        continue;
    var end = e.TimeStampRelativeMSec;
    var frame = Convert.ToInt64(e.PayloadValue(0));
    if (!double.IsNaN(lastEnd))
        ticks.Add((frame, end, end - lastEnd, e.ThreadID));
    lastEnd = end;
}
if (ticks.Count == 0)
{
    Console.Error.WriteLine("no JitProbe tick events");
    return 1;
}
int gameThread = ticks[0].Thread;
var selected = ticks
    .Where(t => frames.Count > 0 ? frames.Contains(t.Frame) : t.IntervalMs > overMs)
    .ToList();
Console.WriteLine(
    $"{ticks.Count} ticks, {selected.Count} selected, {selected.Sum(t => t.IntervalMs):F0} ms in them; game thread {gameThread}"
);
if (selected.Count == 0)
    return 0;
var starts = selected.Select(t => t.End - t.IntervalMs).ToArray();
var ends = selected.Select(t => t.End).ToArray();

int Find(double at)
{
    int lo = 0,
        hi = ends.Length - 1;
    while (lo <= hi)
    {
        int mid = (lo + hi) / 2;
        if (ends[mid] < at)
            lo = mid + 1;
        else
            hi = mid - 1;
    }
    return lo < ends.Length && starts[lo] <= at ? lo : -1;
}

var inclusive = new Dictionary<string, int>();
var exclusive = new Dictionary<string, int>();
var paths = new Dictionary<string, int>();
var perTick = selected.Select(_ => new Dictionary<string, int>()).ToArray();
int samples = 0;
var frameNames = new List<string>();
foreach (var e in log.Events)
{
    if (e.ProviderName != "Microsoft-DotNETCore-SampleProfiler")
        continue;
    if (!allThreads && e.ThreadID != gameThread)
        continue;
    int tick = Find(e.TimeStampRelativeMSec);
    if (tick < 0)
        continue;
    var stack = e.CallStack();
    if (stack == null)
        continue;
    frameNames.Clear();
    for (var s = stack; s != null; s = s.Caller)
        frameNames.Add(Name(s.CodeAddress));
    if (root != null)
    {
        int at = frameNames.FindIndex(n => n.Contains(root));
        if (at < 0)
            continue;
        frameNames.RemoveRange(at + 1, frameNames.Count - at - 1);
    }
    samples++;
    foreach (var name in frameNames.Distinct())
        inclusive[name] = inclusive.GetValueOrDefault(name) + 1;
    exclusive[frameNames[0]] = exclusive.GetValueOrDefault(frameNames[0]) + 1;
    perTick[tick][frameNames[0]] = perTick[tick].GetValueOrDefault(frameNames[0]) + 1;
    var path = string.Join(" <- ", frameNames.Take(4));
    paths[path] = paths.GetValueOrDefault(path) + 1;
}

string Name(TraceCodeAddress address)
{
    var method = address.FullMethodName;
    if (string.IsNullOrEmpty(method))
        return $"?{address.ModuleName}";
    return method.Length > 160 ? method[..160] : method;
}

Console.WriteLine($"{samples} game thread samples in the selected ticks");
Console.WriteLine("\n## Inclusive (ms)");
foreach (var (name, n) in inclusive.OrderByDescending(p => p.Value).Take(top * 2))
    Console.WriteLine($"{n, 7} {name}");
Console.WriteLine("\n## Exclusive (ms)");
foreach (var (name, n) in exclusive.OrderByDescending(p => p.Value).Take(top))
    Console.WriteLine($"{n, 7} {name}");
Console.WriteLine("\n## Leaf paths (ms)");
foreach (var (name, n) in paths.OrderByDescending(p => p.Value).Take(top))
    Console.WriteLine($"{n, 7} {name}");
Console.WriteLine("\n## Ticks");
for (int i = 0; i < selected.Count; i++)
{
    var hot = string.Join(
        "; ",
        perTick[i].OrderByDescending(p => p.Value).Take(3).Select(p => $"{p.Value} {p.Key}")
    );
    Console.WriteLine($"frame {selected[i].Frame} {selected[i].IntervalMs:F1} ms: {hot}");
}
return 0;

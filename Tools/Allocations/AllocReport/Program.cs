// Ranks the allocation sites of a dotnet-trace gc-verbose recording (GCAllocationTick events,
// one sample per ~100 KB allocated on a thread) and sums the GCs and their pause time.
//
//   dotnet run -c Release --project Tools/Allocations/AllocReport -- <trace.nettrace> [--tid N] [--top 40]
//
// --tid N splits the samples into the game thread (OS thread id N, printed by the probe) and the
// rest. A site is the allocated type with the first frame outside the runtime libraries (System.*,
// Microsoft.*) and that frame's caller, so List<T> growth shows up at the code that adds.
// --stacks TEXT prints the deepest stacks of the samples whose type contains TEXT, by bytes.
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;

var path = args[0];
var tid = -1;
var top = 40;
string stacksOf = null;
for (var i = 1; i < args.Length; i++)
{
    if (args[i] == "--tid")
        tid = int.Parse(args[++i]);
    else if (args[i] == "--top")
        top = int.Parse(args[++i]);
    else if (args[i] == "--stacks")
        stacksOf = args[++i];
}

var etlx = TraceLog.CreateFromEventPipeDataFile(path);
using var log = new TraceLog(etlx);
var source = log.Events.GetSource();

var byType = new Dictionary<string, long>();
var bySite = new Dictionary<string, long>();
var byThread = new Dictionary<string, long>();
var byStack = new Dictionary<string, long>();
long total = 0;
var gcs = new int[3];
double pauseMs = 0;
double suspendStart = -1;
double first = double.MaxValue,
    last = 0;

static bool Library(string name) =>
    name.StartsWith("System.", StringComparison.Ordinal)
    || name.StartsWith("Microsoft.", StringComparison.Ordinal)
    || name.StartsWith("Interop", StringComparison.Ordinal)
    || name.Length == 0
    || name == "?";

source.Clr.GCAllocationTick += data =>
{
    first = Math.Min(first, data.TimeStampRelativeMSec);
    last = Math.Max(last, data.TimeStampRelativeMSec);
    var bytes = data.AllocationAmount64;
    total += bytes;
    var thread =
        tid < 0 ? "all"
        : data.ThreadID == tid ? "game"
        : "other";
    byThread[thread] = byThread.GetValueOrDefault(thread) + bytes;
    var type = data.TypeName ?? "?";
    byType[type] = byType.GetValueOrDefault(type) + bytes;

    var frames = new List<string>();
    for (var frame = data.CallStack(); frame != null && frames.Count < 64; frame = frame.Caller)
        frames.Add(frame.CodeAddress.FullMethodName ?? "?");
    var at = frames.FindIndex(f => !Library(f));
    var site =
        at < 0
            ? string.Join(" <- ", frames.Take(3))
            : frames[at] + (at + 1 < frames.Count ? " <- " + frames[at + 1] : "");
    var via = at > 0 ? $" (via {frames[at - 1]})" : "";
    var key = $"{thread}\t{type}\t{site}{via}";
    bySite[key] = bySite.GetValueOrDefault(key) + bytes;
    if (stacksOf != null && type.Contains(stacksOf, StringComparison.Ordinal))
    {
        var stack = $"{type}\n    " + string.Join("\n    ", frames.Take(16));
        byStack[stack] = byStack.GetValueOrDefault(stack) + bytes;
    }
};
source.Clr.GCStart += data =>
{
    if (data.Depth is >= 0 and <= 2)
        gcs[data.Depth]++;
};
source.Clr.GCSuspendEEStart += data => suspendStart = data.TimeStampRelativeMSec;
source.Clr.GCRestartEEStop += data =>
{
    if (suspendStart >= 0)
        pauseMs += data.TimeStampRelativeMSec - suspendStart;
    suspendStart = -1;
};
source.Process();

var seconds = Math.Max(0.001, (last - first) / 1000);
Console.WriteLine(
    $"trace: {seconds:0.0} s of allocation samples, {total / 1e6:0.0} MB sampled, {total / 1e6 / seconds:0.0} MB/s"
);
Console.WriteLine(
    $"GCs: gen0 {gcs[0]}, gen1 {gcs[1]}, gen2 {gcs[2]}; pause {pauseMs:0.0} ms in total"
);
foreach (var (thread, bytes) in byThread.OrderByDescending(x => x.Value))
    Console.WriteLine($"thread {thread}: {bytes / 1e6:0.0} MB ({100.0 * bytes / total:0.0}%)");

Console.WriteLine($"\n# Top {top} types\nMB\t%\ttype");
foreach (var (type, bytes) in byType.OrderByDescending(x => x.Value).Take(top))
    Console.WriteLine($"{bytes / 1e6:0.0}\t{100.0 * bytes / total:0.0}\t{type}");

Console.WriteLine($"\n# Top {top} sites\nMB\t%\tthread\ttype\tsite");
foreach (var (key, bytes) in bySite.OrderByDescending(x => x.Value).Take(top))
    Console.WriteLine($"{bytes / 1e6:0.0}\t{100.0 * bytes / total:0.0}\t{key}");

foreach (var (stack, bytes) in byStack.OrderByDescending(x => x.Value).Take(5))
    Console.WriteLine($"\n{bytes / 1e6:0.0} MB\t{stack}");

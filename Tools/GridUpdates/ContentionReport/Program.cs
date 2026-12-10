// SE-2595: which lock a thread waits on, from the runtime's own contention events, without
// patching (and so un-inlining) the game's code. Reads a .nettrace taken with dotnet-trace's
// default cpu-sampling profile, which has both the contention events and the CPU samples.
//
//   dotnet run -c Release -- <trace.nettrace> [frame filter] [top]
//
// For every contention whose waiting stack contains the filter (default MyCubeGrid.Update), it
// adds the wait to the waiter's stack, and to what the lock's owner thread was running at that
// moment: the owner's CPU sample nearest to the start of the wait.
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

static class Program
{
    static int Main(string[] args)
    {
        var path = args[0];
        var filter = args.Length > 1 ? args[1] : "MyCubeGrid.Update";
        var top = args.Length > 2 ? int.Parse(args[2]) : 15;

        var etlx = TraceLog.CreateFromEventPipeDataFile(path);
        using var log = new TraceLog(etlx);
        var source = log.Events.GetSource();

        // Per thread: the CPU samples' times and stacks, to look up what an owner was doing
        var samples = new Dictionary<int, List<(double ms, string stack)>>();
        var starts = new Dictionary<int, (double ms, string waiter, int owner, ulong lockId)>();
        var byWaiter = new Dictionary<string, (double ms, int n)>();
        var byOwnerFrame = new List<(int owner, double at, double ms, string waiter)>();
        double total = 0;
        int count = 0;

        source.Dynamic.All += e =>
        {
            if (e.ProviderName == "Microsoft-DotNETCore-SampleProfiler" && e.CallStack() != null)
            {
                if (!samples.TryGetValue(e.ThreadID, out var list))
                    samples[e.ThreadID] = list = new();
                list.Add((e.TimeStampRelativeMSec, Stack(e.CallStack(), 12)));
            }
        };
        source.Clr.ContentionStart += (ContentionStartTraceData e) =>
        {
            var stack = e.CallStack() == null ? "" : Stack(e.CallStack(), 40);
            if (!stack.Contains(filter))
                return;
            starts[e.ThreadID] = (
                e.TimeStampRelativeMSec,
                Stack(e.CallStack(), 6),
                (int)e.LockOwnerThreadID,
                e.LockID
            );
        };
        source.Clr.ContentionStop += (ContentionStopTraceData e) =>
        {
            if (!starts.Remove(e.ThreadID, out var start))
                return;
            var ms = e.DurationNs > 0 ? e.DurationNs / 1e6 : e.TimeStampRelativeMSec - start.ms;
            total += ms;
            count++;
            byWaiter[start.waiter] = byWaiter.TryGetValue(start.waiter, out var w)
                ? (w.ms + ms, w.n + 1)
                : (ms, 1);
            byOwnerFrame.Add((start.owner, start.ms, ms, start.waiter));
        };
        source.Process();

        var byOwner = new Dictionary<string, (double ms, int n)>();
        foreach (var (owner, at, ms, _) in byOwnerFrame)
        {
            var stack = "owner thread unknown";
            if (owner != 0 && samples.TryGetValue(owner, out var list))
            {
                var i = list.BinarySearch(
                    (at, null),
                    Comparer<(double ms, string stack)>.Create((a, b) => a.ms.CompareTo(b.ms))
                );
                if (i < 0)
                    i = ~i;
                var best = Enumerable
                    .Range(Math.Max(0, i - 1), 2)
                    .Where(j => j < list.Count)
                    .OrderBy(j => Math.Abs(list[j].ms - at))
                    .FirstOrDefault(-1);
                if (best >= 0)
                    stack =
                        $"(sample {Math.Abs(list[best].ms - at):F1} ms away)\n{list[best].stack}";
            }
            byOwner[stack] = byOwner.TryGetValue(stack, out var o) ? (o.ms + ms, o.n + 1) : (ms, 1);
        }

        Console.WriteLine(
            $"contentions with '{filter}' on the waiting stack: {count}, {total:F1} ms waited"
        );
        Console.WriteLine("\n== waiting stacks (leaf first)");
        foreach (var p in byWaiter.OrderByDescending(p => p.Value.ms).Take(top))
            Console.WriteLine($"--- {p.Value.ms:F1} ms in {p.Value.n} waits\n{p.Key}");
        Console.WriteLine("\n== what the lock owner was running (leaf first)");
        foreach (var p in byOwner.OrderByDescending(p => p.Value.ms).Take(top))
            Console.WriteLine($"--- {p.Value.ms:F1} ms in {p.Value.n} waits {p.Key}");
        return 0;
    }

    static string Stack(TraceCallStack stack, int depth)
    {
        var frames = new List<string>();
        for (var s = stack; s != null && frames.Count < depth; s = s.Caller)
        {
            var name = s.CodeAddress.FullMethodName;
            if (string.IsNullOrEmpty(name))
                name = $"{s.CodeAddress.ModuleName}!?";
            frames.Add("    " + name);
        }
        return string.Join("\n", frames);
    }
}

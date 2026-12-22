using System;
using System.Linq;

namespace Shared.Config;

// Benchmark option for SE-3031: how many workers the game's task scheduler
// (ParallelTasks.PrioritizedScheduler) starts in its Highest, Normal and Lowest group.
// See Shared.Patches.SchedulerWorkersPatch.
public static class SchedulerWorkers
{
    // Three counts, like 8,8,16. Unset or empty leaves the game's own sizing alone.
    public const string Variable = "PERFORMANCE_SCHEDULER_WORKERS";

    // Every worker registers with Havok, which is reported to have room for 64 threads. The
    // main thread, the grid builder thread and the game's entity creation thread need a place
    // too. WaitHandle.WaitAll, which PrioritizedScheduler.WaitForTasksToFinish calls with one
    // handle per worker, takes 64 handles at most.
    public const int MaxTotal = 56;

    // Returns null when the option is not set, throws FormatException on a value that breaks a limit
    public static int[] Parse(string text, int processorCount, bool dedicated)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var counts = text.Split(',')
            .Select(part => int.TryParse(part.Trim(), out var count) ? count : 0)
            .ToArray();
        if (counts.Length != 3 || counts.Any(count => count < 1))
            throw new FormatException(
                $"{Variable}={text}: expected three positive counts, like 8,8,16"
            );

        if (counts.Sum(count => (long)count) > MaxTotal)
            throw new FormatException($"{Variable}={text}: more than {MaxTotal} workers in total");

        // MyStreamedTextureBase.m_usageCount has one element per processor. Every thread that ever
        // ran an actor update takes an element for good: the Highest group and the render thread.
        if (!dedicated && counts[0] > processorCount - 2)
            throw new FormatException(
                $"{Variable}={text}: more than {processorCount - 2} workers in the Highest group"
            );

        return counts;
    }
}

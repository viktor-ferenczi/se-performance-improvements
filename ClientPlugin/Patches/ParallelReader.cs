using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;

namespace ClientPlugin.Patches;

internal static class ParallelReader
{
    // Keeps the order of the files. An exception comes out as it was thrown, not wrapped into an
    // AggregateException, because the mod loader tells its failures apart by type.
    public static T[] Read<T>(IEnumerable<string> files, Func<string, T> read)
    {
        try
        {
            return files.ToArray().AsParallel().AsOrdered().Select(read).ToArray();
        }
        catch (AggregateException e)
        {
            ExceptionDispatchInfo.Capture(e.Flatten().InnerExceptions[0]).Throw();
            throw;
        }
    }
}

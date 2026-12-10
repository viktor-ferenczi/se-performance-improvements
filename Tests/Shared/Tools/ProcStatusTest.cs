using System;
using System.Diagnostics;
using System.Text;
using Shared.Tools;
using Xunit;

namespace Tests.Shared.Tools;

public class ProcStatusTest
{
    [Fact]
    public void ParsesVmData()
    {
        var status = Encoding.ASCII.GetBytes(
            "Name:\ttest\nVmData:\t  123456 kB\nVmStk:\t 132 kB\n"
        );
        Assert.Equal(123456L * 1024, ProcStatus.ParseVmData(status));
        Assert.Equal(-1, ProcStatus.ParseVmData(Encoding.ASCII.GetBytes("Name:\ttest\n")));
    }

    // The same value as Process.PrivateMemorySize64. Other tests run in parallel and grow the
    // heap, so the read is bracketed by two reads of the reference, with some slack.
    [Fact]
    public void MatchesProcessOnLinux()
    {
        if (!OperatingSystem.IsLinux())
            return;

        const long slack = 16 * 1024 * 1024;
        var before = Process.GetCurrentProcess().PrivateMemorySize64;
        var actual = ProcStatus.PrivateMemorySize();
        var after = Process.GetCurrentProcess().PrivateMemorySize64;
        Assert.InRange(actual, Math.Min(before, after) - slack, Math.Max(before, after) + slack);
    }

    [Fact]
    public void ReadsWithoutGarbageBeyondTheFileHandle()
    {
        if (!OperatingSystem.IsLinux())
            return;

        ProcStatus.PrivateMemorySize();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
            ProcStatus.PrivateMemorySize();
        var perCall = (GC.GetAllocatedBytesForCurrentThread() - before) / 100;

        // Process.PrivateMemorySize64 allocates tens of kilobytes per call
        Assert.True(perCall < 512, $"{perCall} bytes per call");
    }
}

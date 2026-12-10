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

    // The same value as Process.PrivateMemorySize64, give or take what moved in between
    [Fact]
    public void MatchesProcessOnLinux()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var expected = Process.GetCurrentProcess().PrivateMemorySize64;
        var actual = ProcStatus.PrivateMemorySize();
        Assert.InRange(actual, expected - 16 * 1024 * 1024, expected + 16 * 1024 * 1024);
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

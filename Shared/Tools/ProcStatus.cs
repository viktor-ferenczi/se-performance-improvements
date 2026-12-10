using System;
#if NETCOREAPP
using System.IO;
#endif

namespace Shared.Tools;

// Reads the process' private memory size on Linux the way .NET's Process.PrivateMemorySize64
// does there (VmData of /proc/self/status), without the Process object and the parsing of every
// thread's status it brings along. Returns -1 where it can't, so callers fall back.
public static class ProcStatus
{
#if NETCOREAPP
    private static readonly byte[] Key = "VmData:"u8.ToArray();
#endif

    public static long PrivateMemorySize()
    {
#if NETCOREAPP
        if (!OperatingSystem.IsLinux())
            return -1;

        try
        {
            Span<byte> buffer = stackalloc byte[4096];
            int length;
            using (var handle = File.OpenHandle("/proc/self/status"))
                length = RandomAccess.Read(handle, buffer, 0);
            return ParseVmData(buffer[..length]);
        }
        catch (Exception)
        {
            return -1;
        }
#else
        return -1;
#endif
    }

#if NETCOREAPP
    // "VmData:\t  123456 kB" in bytes, or -1
    public static long ParseVmData(ReadOnlySpan<byte> status)
    {
        var at = status.IndexOf(Key);
        if (at < 0)
            return -1;

        long kb = 0;
        var digits = false;
        for (var i = at + Key.Length; i < status.Length; i++)
        {
            var c = status[i];
            if (c >= '0' && c <= '9')
            {
                kb = kb * 10 + (c - '0');
                digits = true;
            }
            else if (digits || c == '\n')
            {
                break;
            }
        }

        return digits ? kb * 1024 : -1;
    }
#endif
}

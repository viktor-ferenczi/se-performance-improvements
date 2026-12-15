using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Cpu = ServerPlugin.Physics.HavokPlacement.Cpu;

namespace ServerPlugin.Physics;

internal static class WindowsCpu
{
    [DllImport("kernel32")]
    internal static extern int GetCurrentThreadId();

    [DllImport("kernel32", SetLastError = true)]
    private static extern SafeFileHandle OpenThread(uint access, bool inherit, int id);

    [DllImport("kernel32")]
    private static extern int GetThreadDescription(SafeFileHandle thread, out IntPtr text);

    [DllImport("kernel32", SetLastError = true)]
    private static extern UIntPtr SetThreadAffinityMask(SafeFileHandle thread, UIntPtr mask);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetSystemCpuSetInformation(
        [Out] byte[] buffer,
        int length,
        out int used,
        IntPtr process,
        uint flags
    );

    internal static IEnumerable<int> Workers()
    {
        using var process = Process.GetCurrentProcess();
        foreach (ProcessThread t in process.Threads)
        {
            using var handle = OpenThread(0x0800, false, t.Id);
            if (handle.IsInvalid || GetThreadDescription(handle, out var text) < 0)
                continue;
            string name;
            try
            {
                name = Marshal.PtrToStringUni(text);
            }
            finally
            {
                Marshal.FreeHGlobal(text);
            }
            if (name != null && name.StartsWith("HkThread_", StringComparison.Ordinal))
                yield return t.Id;
        }
    }

    internal static ulong Set(int id, ulong mask)
    {
        using var handle = OpenThread(0x0060, false, id);
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        var previous = SetThreadAffinityMask(handle, (UIntPtr)mask);
        if (previous == UIntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return previous.ToUInt64();
    }

    internal static List<Cpu> Read()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return new List<Cpu>();
        using var process = Process.GetCurrentProcess();
        ulong mask = unchecked((ulong)process.ProcessorAffinity.ToInt64());
        GetSystemCpuSetInformation(null, 0, out int size, process.Handle, 0);
        var buffer = new byte[size];
        if (!GetSystemCpuSetInformation(buffer, size, out int used, process.Handle, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        var result = new List<Cpu>();
        for (int pos = 0; pos < used; pos += size)
        {
            size = BitConverter.ToInt32(buffer, pos);
            if (size < 20 || size > used - pos)
                throw new InvalidOperationException("Invalid CPU set record");
            if (BitConverter.ToInt32(buffer, pos + 4) != 0)
                continue;
            // SYSTEM_CPU_SET_INFORMATION.CpuSet. A single mask cannot address multiple processor groups.
            if (BitConverter.ToUInt16(buffer, pos + 12) != 0)
                return new List<Cpu>();
            int id = buffer[pos + 14];
            if ((mask & (1UL << id)) == 0 || (buffer[pos + 19] & 6) == 2)
                continue;
            result.Add(
                new Cpu(
                    id,
                    buffer[pos + 15].ToString(),
                    buffer[pos + 16].ToString(),
                    buffer[pos + 18]
                )
            );
        }
        return result;
    }
}

namespace Shared.Config;

internal static class ClusterPadding
{
    internal const int Minimum = 500;
    internal const int Default = 10_000;

    // Performance physics padding v1. The ModAPI channel is shared with mods.
    internal const ushort Channel = 57161;
    internal static readonly byte[] Request = { (byte)'P', (byte)'C', (byte)'P', 1 };

    internal static int LocalValue(bool enabled, int configured) =>
        enabled && IsValid(configured) ? configured : Default;

    internal static bool IsRequest(byte[] data) =>
        data?.Length == Request.Length && HasHeader(data);

    internal static byte[] Reply(int padding) =>
        new byte[]
        {
            Request[0],
            Request[1],
            Request[2],
            Request[3],
            (byte)padding,
            (byte)(padding >> 8),
        };

    internal static bool TryReadReply(byte[] data, out int padding)
    {
        padding = 0;
        if (data?.Length != Request.Length + 2 || !HasHeader(data))
            return false;
        padding = data[4] | data[5] << 8;
        return IsValid(padding);
    }

    private static bool IsValid(int padding) => padding >= Minimum && padding <= Default;

    private static bool HasHeader(byte[] data) =>
        data[0] == Request[0]
        && data[1] == Request[1]
        && data[2] == Request[2]
        && data[3] == Request[3];
}

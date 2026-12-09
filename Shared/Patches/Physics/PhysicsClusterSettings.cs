using System.Diagnostics;
using Sandbox.Engine.Multiplayer;
using Sandbox.Engine.Physics;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using Shared.Config;
using Shared.Plugin;
using VRage;
using VRage.Game.ModAPI;
using VRageMath;
using VRageMath.Spatial;

namespace Shared.Patches;

internal static class PhysicsClusterSettings
{
    private static MySession session;
    private static MyMultiplayerBase connection;
    private static IMyMultiplayer multiplayer;
    private static ulong serverId;
    private static int? serverPadding;
    private static long nextRequest;
    private static long expires;
    private static int appliedPadding = ClusterPadding.Default;
    private static bool appliedFromServer;

    internal static void ApplyLocal() => Apply(LocalPadding, fromServer: false);

    private static int LocalPadding =>
        ClusterPadding.LocalValue(Common.Config.Enabled, Common.Config.PhysicsClusterPadding);

    internal static void Update()
    {
        var currentSession = MySession.Static;
        var currentConnection = MyMultiplayer.Static;
        var currentApi =
            currentSession?.Ready == true && currentConnection != null
                ? MyAPIGateway.Multiplayer
                : null;
        ulong currentServerId = currentApi?.ServerId ?? 0;
        if (
            session != currentSession
            || connection != currentConnection
            || multiplayer != currentApi
            || serverId != currentServerId
        )
        {
            Detach();
            session = currentSession;
            connection = currentConnection;
            multiplayer = currentApi;
            serverId = currentServerId;
            multiplayer?.RegisterSecureMessageHandler(ClusterPadding.Channel, Receive);
        }

        if (multiplayer is { IsServer: false } && Common.Config.Enabled)
        {
            // A cluster can change backend without disconnecting the game client. Refresh the
            // value so that the new backend can answer and an old override eventually expires.
            long now = Stopwatch.GetTimestamp();
            if (now >= expires)
                serverPadding = null;
            if (now >= nextRequest)
            {
                nextRequest = now + 5 * Stopwatch.Frequency;
                multiplayer.SendMessageToServer(
                    ClusterPadding.Channel,
                    ClusterPadding.Request,
                    true
                );
            }
        }
        else
        {
            serverPadding = null;
            nextRequest = 0;
        }

        ApplyEffective();
    }

    private static void Receive(ushort channel, byte[] data, ulong sender, bool fromServer)
    {
        if (
            multiplayer == null
            || connection != MyMultiplayer.Static
            || session != MySession.Static
            || serverId != multiplayer.ServerId
        )
            return;

        if (multiplayer.IsServer)
        {
            if (!fromServer && ClusterPadding.IsRequest(data))
                multiplayer.SendMessageTo(
                    ClusterPadding.Channel,
                    ClusterPadding.Reply(LocalPadding),
                    sender,
                    true
                );
            return;
        }

        if (fromServer && Common.Config.Enabled && ClusterPadding.TryReadReply(data, out int value))
        {
            serverPadding = value;
            expires = Stopwatch.GetTimestamp() + 15 * Stopwatch.Frequency;
            ApplyEffective();
        }
    }

    private static void ApplyEffective()
    {
        if (serverPadding.HasValue)
            Apply(serverPadding.Value, fromServer: true);
        else
            ApplyLocal();
    }

    private static void Apply(int padding, bool fromServer)
    {
        if (appliedPadding == padding && appliedFromServer == fromServer)
            return;

        // ReorderClusters uses half the ideal size as its padding. Keep the matching stock
        // border and split ratios. The game's implicit teleport cutoff and maximum world
        // size are separate limits and retain their original values.
        var ideal = new Vector3(2f * padding);
        using (MyPhysics.Clusters?.m_clustersLock.AcquireExclusiveUsing())
        {
            MyClusterTree.IdealClusterSize = ideal;
            MyClusterTree.MinimumDistanceFromBorder = ideal / 100f;
            MyClusterTree.MaximumForSplit = 2f * ideal;
        }
        appliedPadding = padding;
        appliedFromServer = fromServer;
        Common.Logger.Info(
            $"Physics cluster padding: {padding} m ({(fromServer ? "server" : "local")})"
        );
    }

    internal static void Dispose()
    {
        Apply(ClusterPadding.Default, fromServer: false);
        Detach();
        session = null;
        connection = null;
        serverId = 0;
    }

    private static void Detach()
    {
        multiplayer?.UnregisterSecureMessageHandler(ClusterPadding.Channel, Receive);
        multiplayer = null;
        serverPadding = null;
        nextRequest = 0;
        expires = 0;
    }
}

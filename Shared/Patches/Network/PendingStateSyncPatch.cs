using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage;
using VRage.Network;
using VRage.Replication;
using Parked = Shared.Patches.ParkedStateGroups<
    VRage.Network.IMyReplicable,
    VRage.Replication.MyReplicableClientData,
    VRage.Network.MyStateDataEntry
>;

namespace Shared.Patches
{
    // State sync of objects a client is still loading (SE-2602)
    //
    // The server keeps a queue of dirty state groups for each client, ordered by when each is
    // due next. MyReplicationServer.FilterStateSync takes the due entries off the queue every
    // tick and sends them, but skips the ones whose object the client has not finished
    // creating yet (MyReplicableClientData.IsPending). It puts those back into the queue,
    // due again after 1 to 2 send intervals, as long as they are dirty.
    //
    // A client that comes into range of a large base gets thousands of new objects at once,
    // blocks with inventories and terminal properties, and takes 10-20 seconds to confirm them.
    // Meanwhile their state groups go round the queue again and again without being sent: about
    // 13 thousand of them for a 20 thousand block base, which made FilterStateSync take 4 to 9
    // ms per tick with 6 clients arriving, compared to 1.3 ms once they had the base.
    //
    // This sets those entries aside per client and object instead, and queues them again when
    // the client confirms the object (ReplicableReady), scheduled the same way the game
    // reschedules an entry. So the dirty entries of every object the client has are in its
    // queue, as without the patch. Each FilterStateSync also queues the entries of objects
    // confirmed some other way, by a plugin that clears IsPending itself. The rest of
    // FilterStateSync is the game's code, except that it reuses one list instead of taking a new
    // one from the pool on every call without returning it.
    //
    // Only the server runs this: dedicated servers, and hosted multiplayer games.
    [HarmonyPatch(typeof(MyReplicationServer))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class PendingStateSyncPatch
    {
        private static IPluginConfig Config => Common.Config;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(PendingStateSyncPatch),
            () => Config.FixPendingStateSync
        );

        private static bool Prepare() => Optional.Prepare();

        public static void Update()
        {
            // Turned off: hand the entries set aside back to the game's queue first
            if (!Config.FixPendingStateSync)
                ReleaseAll();

            Optional.Update();
        }

        // Per client, accessed from the game's update thread only, like the queues themselves
        private static readonly Dictionary<MyClient, Parked> ParkedByClient =
            new Dictionary<MyClient, Parked>();

        private static readonly List<MyStateDataEntry> Taken = new List<MyStateDataEntry>();

        // Entries let go of, to queue again
        private static readonly List<MyStateDataEntry> Released = new List<MyStateDataEntry>();

        // Runs after every other prefix, and sends nothing when one of them already cancelled the
        // game's FilterStateSync, like the cluster plugin does for a client in a handover. The
        // hash guards the copy below: a game update that changes FilterStateSync turns this off.
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(nameof(MyReplicationServer.FilterStateSync))]
        [EnsureCode("fd5fb3a1")]
        private static bool FilterStateSyncPrefix(
            MyReplicationServer __instance,
            MyClient client,
            bool __runOriginal
        )
        {
            if (__runOriginal)
                FilterStateSync(__instance, client);
            return false;
        }

        // The game's FilterStateSync, apart from the parking and the reused list
        private static void FilterStateSync(MyReplicationServer server, MyClient client)
        {
            if (!client.IsAckAvailable())
                return;

            server.ApplyDirtyGroups();

            // Objects the client has by now without a ReplicableReady
            ParkedByClient.TryGetValue(client, out var parked);
            if (parked != null && parked.Count != 0)
            {
                parked.TakeReady(Released);
                ScheduleReleased(server, client);
            }

            var sent = 0;
            MyPacketDataBitStreamBase data = null;
            var list = Taken;
            list.Clear();
            var mtuSize = server.m_callback.GetMTUSize();
            var count = client.DirtyQueue.Count;
            var packets = 7;
            MyStateDataEntry streamingEntry = null;
            while (
                count-- > 0
                && packets > 0
                && client.DirtyQueue.First.Priority < server.SyncFrameCounter
            )
            {
                var entry = client.DirtyQueue.Dequeue();
                if (
                    entry.Owner != null
                    && !entry.Group.IsStreaming
                    && (
                        !client.Replicables.TryGetValue(entry.Owner, out var clientData)
                        || !clientData.HasActiveStateSync
                    )
                )
                {
                    if (clientData != null)
                    {
                        // The client is still creating the object
                        if (parked == null)
                        {
                            parked = new Parked(
                                data => data.IsPending,
                                InstanceComparer<IMyReplicable>.Default
                            );
                            ParkedByClient[client] = parked;
                        }
                        parked.Park(entry.Owner, clientData, entry);
                        continue;
                    }

                    list.Add(entry);
                    continue;
                }

                list.Add(entry);
                if (entry.Group.IsStreaming)
                {
                    if (
                        streamingEntry == null
                        && entry.Group.IsProcessingForClient(client.State.EndpointId)
                            != MyStreamProcessingState.Processing
                    )
                        streamingEntry = entry;
                    continue;
                }

                if (!client.SendStateSync(entry, mtuSize, ref data, server.m_serverTimeStamp))
                    break;

                sent++;
                if (data == null)
                    packets--;
            }

            if (data != null)
            {
                data.Stream.Terminate();
                server.m_callback.SendStateSync(data, client.State.EndpointId, reliable: false);
            }

            if (streamingEntry != null)
                server.SendStreamingEntry(client, streamingEntry);

            var syncFrameCounter = server.SyncFrameCounter;
            foreach (var entry in list)
            {
                if (
                    client.StateGroups.ContainsKey(entry.Group)
                    && entry.Group.IsStillDirty(client.State.EndpointId)
                )
                    server.ScheduleStateGroupSync(client, entry, syncFrameCounter);
            }

            list.Clear();
        }

        // The client confirms an object: its entries go back into the queue at once, so they are
        // there like without the patch even while FilterStateSync does not run for the client
        // (it waits for acks while the client is busy loading). The prefix reads the object's id
        // ahead of the game and puts the packet back where it was.
        [HarmonyPrefix]
        [HarmonyPatch(nameof(MyReplicationServer.ReplicableReady))]
        private static void ReplicableReadyPrefix(
            MyReplicationServer __instance,
            MyPacket packet,
            out ReadyObject __state
        )
        {
            __state = default;
            if (ParkedByClient.Count == 0)
                return;
            if (
                !__instance.m_clientStates.TryGetValue(packet.Sender, out var client)
                || !ParkedByClient.ContainsKey(client)
            )
                return;

            var stream = packet.BitStream;
            var position = stream.BitPosition;
            try
            {
                var id = stream.ReadNetworkId();
                if (__instance.GetObjectByNetworkId(id) is IMyReplicable replicable)
                    __state = new ReadyObject(client, replicable);
            }
            catch
            {
                // A broken packet: the game's own read reports it
            }
            finally
            {
                stream.SetBitPositionRead(position);
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(nameof(MyReplicationServer.ReplicableReady))]
        private static void ReplicableReadyPostfix(
            MyReplicationServer __instance,
            ReadyObject __state
        )
        {
            if (
                __state.Client != null
                && ParkedByClient.TryGetValue(__state.Client, out var parked)
                && parked.TakeIfReady(__state.Replicable, Released)
            )
                ScheduleReleased(__instance, __state.Client);
        }

        private readonly struct ReadyObject
        {
            public readonly MyClient Client;
            public readonly IMyReplicable Replicable;

            public ReadyObject(MyClient client, IMyReplicable replicable)
            {
                Client = client;
                Replicable = replicable;
            }
        }

        // Queues the released entries again. Queueing may remove objects for the client (ones out
        // of its range), whose entries are then skipped, and their parked entries dropped.
        private static void ScheduleReleased(MyReplicationServer server, MyClient client)
        {
            try
            {
                foreach (var entry in Released)
                    Schedule(server, client, entry);
            }
            finally
            {
                Released.Clear();
            }
        }

        // Queued again the way the game requeues a taken entry: if the client still has the group
        // and it is still dirty for the client
        private static void Schedule(
            MyReplicationServer server,
            MyClient client,
            MyStateDataEntry entry
        )
        {
            if (
                client.StateGroups.TryGetValue(entry.Group, out var current)
                && current == entry
                && entry.Group.IsStillDirty(client.State.EndpointId)
            )
                server.ScheduleStateGroupSync(client, entry, server.SyncFrameCounter);
        }

        // The object is gone for the client, and so are its state groups
        [HarmonyPostfix]
        [HarmonyPatch(nameof(MyReplicationServer.RemoveClientReplicable))]
        private static void RemoveClientReplicablePostfix(IMyReplicable replicable, MyClient client)
        {
            if (ParkedByClient.TryGetValue(client, out var parked))
                parked.Remove(replicable);
        }

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MyReplicationServer.RemoveClient))]
        private static void RemoveClientPrefix(MyReplicationServer __instance, Endpoint endpoint)
        {
            if (__instance.m_clientStates.TryGetValue(endpoint, out var client))
                ParkedByClient.Remove(client);
        }

        // Puts every entry set aside back into the game's queue, for when the option is turned off
        private static void ReleaseAll()
        {
            if (ParkedByClient.Count == 0)
                return;

            if (MyMultiplayer.Static?.ReplicationLayer is MyReplicationServer server)
            {
                foreach (var pair in ParkedByClient)
                {
                    pair.Value.TakeAll(Released);
                    ScheduleReleased(server, pair.Key);
                }
            }

            ParkedByClient.Clear();
        }
    }
}

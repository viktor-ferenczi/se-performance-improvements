using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.Gui;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using Shared.Config;
using Shared.Logging;
using Shared.Plugin;
using VRage;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.ObjectBuilders.ComponentSystem;
using VRage.Serialization;
using VRage.Utils;
using VRageMath;

namespace Shared.Patches
{
    // Ore detectors list the positions of the ores they found as GPS lines (DIS-0151)
    //
    // Each ore detector gets an "Ore GPS lines" property, 0 to 100, 0 by default. With N above 0
    // the server queries the voxels in the detector's range every 10 seconds, give or take one,
    // and keeps the N latest unique ore positions as GPS lines in the block's custom info, the
    // second half of its detailed info. A script reads them from CustomInfo; a player copies
    // them with the "Copy ore GPS" button and pastes them into the GPS list. With the option
    // off, the slider and the button are hidden and setting the property changes nothing.
    //
    // Vanilla detects ores only for the grid the local player controls, so a dedicated server
    // never queries. This does it on the server, wherever the game is the server, for every
    // detector with N above 0, whether anybody sits in the grid or not. It needs the detector
    // working. The query is the one of OreQuery, within the sphere while FixOreDetector is on.
    //
    // The custom info is not synced, every game builds its own. The server sends N and the lines
    // to the clients running this plugin, which show them and send their slider changes back.
    // Vanilla clients see neither the slider nor the lines; their players can still read the
    // lines with a script. N is saved in the block's mod storage.
    [HarmonyPatch]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class OreGps
    {
        private static IPluginConfig Config => Common.Config;
        private static IPluginLogger Log => Common.Logger;

        public const string PropertyId = "OreGpsLines";

        // Key of N in the block's mod storage
        private static readonly Guid StorageKey = new Guid("6f1c2a5e-0b1d-4a57-9d47-3e1607d15151");

        private const ushort Channel = 57163;

        private enum Message : byte
        {
            // Client to server: send me the state
            Hello = 1,

            // Client to server: set N of a detector
            Set = 2,

            // Server to client: whether the feature is on
            Enabled = 3,

            // Server to client: N and the lines of a detector
            State = 4,
        }

        private const double QuerySeconds = 10.0;
        private const double QueryJitterSeconds = 1.0;

        private sealed class Detector
        {
            public int Count;
            public string Text = "";

            // Server only
            public OreGpsList List;
            public double NextQuery;
            public int Pending;
            public bool Changed;
        }

        private static readonly Dictionary<long, Detector> Detectors =
            new Dictionary<long, Detector>();

        private static readonly Random Random = new Random();
        private static readonly List<MyVoxelBase> VoxelMaps = new List<MyVoxelBase>();
        private static MySession session;
        private static bool serverEnabled;
        private static bool sentEnabled;
        private static int generation;

        private static bool IsServer => Sync.IsServer;

        static OreGps()
        {
            // Before the blocks of the next world are created, which may be before the next
            // Update sees the session change
            // Through reflection: the publicized game assembly has both the event and its field
            typeof(MySession).GetEvent("OnUnloading").AddEventHandler(null, (Action)OnUnloading);
        }

        private static void OnUnloading()
        {
            Detectors.Clear();
            generation++;
        }

        // Whether the slider and the lines show here
        private static bool Available =>
            IsServer ? Config.Enabled && Config.OreDetectorGps : serverEnabled;

        #region Patches

        // Adds the slider once, after the game created the ore detector's own controls
        [HarmonyPostfix]
        [HarmonyPatch(typeof(MyOreDetector), "CreateTerminalControls")]
        private static void CreateTerminalControlsPostfix()
        {
            if (controlCreated || !MyTerminalControlFactory.AreControlsCreated<MyOreDetector>())
                return;

            controlCreated = true;
            var slider = new MyTerminalControlSlider<MyOreDetector>(
                PropertyId,
                MyStringId.GetOrCompute("Ore GPS lines"),
                MyStringId.GetOrCompute(
                    "Lists the positions of the ores found as GPS lines in the detailed info, the latest this many. Updated every 10 seconds. 0 turns it off."
                )
            );
            slider.SetLimits(0f, OreGpsList.MaxCapacity);
            slider.DefaultValue = 0f;
            slider.Getter = block => GetCount(block);
            slider.Setter = (block, value) => SetCount(block, (int)Math.Round(value));
            slider.Writer = (block, text) => text.Append(GetCount(block));
            slider.Visible = _ => Available;
            MyTerminalControlFactory.AddControl(slider);

            var copy = new MyTerminalControlButton<MyOreDetector>(
                CopyId,
                MyStringId.GetOrCompute("Copy ore GPS"),
                MyStringId.GetOrCompute(
                    "Copies the ore GPS lines to the clipboard. \"From clipboard\" in the GPS screen adds them all."
                ),
                Copy
            );
            copy.Visible = _ => Available;
            copy.Enabled = block => Text(block).Length != 0;
            MyTerminalControlFactory.AddControl(copy);
        }

        public const string CopyId = "CopyOreGps";

        private static string Text(MyOreDetector block) =>
            Detectors.TryGetValue(block.EntityId, out var detector) ? detector.Text : "";

        // As the GPS screen's own copy button does (MyGps.ToClipboard)
        private static void Copy(MyOreDetector block)
        {
            var text = Text(block);
            if (Available && text.Length != 0)
                MyVRage.Platform.System.Clipboard = text;
        }

        private static bool controlCreated;

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MyOreDetector), nameof(MyOreDetector.Init))]
        private static void InitPostfix(MyOreDetector __instance)
        {
            if (__instance.CubeGrid?.IsPreview == true)
                return;

            ((IMyTerminalBlock)__instance).AppendingCustomInfo += AppendCustomInfo;
            __instance.OnClose += OnClose;

            var count = ReadCount(__instance);
            if (count > 0)
                Track(__instance.EntityId, count);
        }

        // MyModStorageComponent saves only the keys of the mod storage definitions, and logs a
        // warning for the others. The key of N is taken out before and put back after.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(MyModStorageComponent), nameof(MyModStorageComponent.Serialize))]
        private static void SerializePrefix(MyModStorageComponent __instance, out string __state)
        {
            if (__instance.TryGetValue(StorageKey, out __state))
                __instance.RemoveValue(StorageKey);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MyModStorageComponent), nameof(MyModStorageComponent.Serialize))]
        private static void SerializePostfix(
            MyModStorageComponent __instance,
            string __state,
            ref MyObjectBuilder_ComponentBase __result
        )
        {
            if (__state == null)
                return;

            __instance.SetValue(StorageKey, __state);
            if (__result == null)
            {
                __result = MyComponentFactory.Static.CreateObjectBuilder(__instance);
                if (__result == null)
                    return;

                ((MyObjectBuilder_ModStorageComponent)__result).Storage =
                    new SerializableDictionary<Guid, string>();
            }

            ((MyObjectBuilder_ModStorageComponent)__result).Storage[StorageKey] = __state;
        }

        #endregion

        #region Property

        private static int GetCount(MyOreDetector block) =>
            Detectors.TryGetValue(block.EntityId, out var detector) ? detector.Count : 0;

        private static void SetCount(MyOreDetector block, int count)
        {
            // With the option off nothing changes, not even the saved N
            if (!Available)
                return;

            count = OreGpsList.Clamp(count);
            if (count == GetCount(block))
                return;

            if (IsServer)
            {
                Apply(block, count);
                return;
            }

            // The server's State message confirms it
            Track(block.EntityId, count);
            Send(
                Message.Set,
                writer =>
                {
                    writer.Write(block.EntityId);
                    writer.Write(count);
                }
            );
        }

        // Server only
        private static void Apply(MyOreDetector block, int count)
        {
            WriteCount(block, count);
            if (count == 0)
            {
                Detectors.Remove(block.EntityId);
                Changed(block.EntityId, block, null);
                return;
            }

            var detector = Track(block.EntityId, count);
            if (detector.List.SetCapacity(count))
                detector.Text = detector.List.Text();

            Changed(block.EntityId, block, detector);
        }

        private static Detector Track(long entityId, int count)
        {
            if (!Detectors.TryGetValue(entityId, out var detector))
            {
                detector = new Detector();
                Detectors[entityId] = detector;
            }

            detector.Count = count;
            if (IsServer && detector.List == null)
            {
                detector.List = new OreGpsList(count);
                detector.NextQuery = 0;
            }

            return detector;
        }

        private static int ReadCount(MyOreDetector block)
        {
            if (
                block.Storage == null
                || !block.Storage.TryGetValue(StorageKey, out var value)
                || !int.TryParse(value, out var count)
            )
                return 0;

            return OreGpsList.Clamp(count);
        }

        private static void WriteCount(MyOreDetector block, int count)
        {
            if (count == 0)
            {
                block.Storage?.RemoveValue(StorageKey);
                return;
            }

            if (block.Storage == null)
                block.Storage = new MyModStorageComponent();

            block.Storage.SetValue(StorageKey, count.ToString());
        }

        private static void AppendCustomInfo(IMyTerminalBlock block, StringBuilder text)
        {
            if (
                Available
                && Detectors.TryGetValue(block.EntityId, out var detector)
                && detector.Text.Length != 0
            )
                text.Append("Ore GPS:\n").Append(detector.Text);
        }

        private static void OnClose(MyEntity entity)
        {
            Detectors.Remove(entity.EntityId);
        }

        // Shows the new state here and sends it to the clients
        private static void Changed(long entityId, MyOreDetector block, Detector detector)
        {
            Refresh(block);
            if (!Sync.MultiplayerActive)
                return;

            Send(Message.State, writer => WriteState(writer, entityId, detector));
        }

        private static void Refresh(MyOreDetector block)
        {
            if (block == null || block.Closed)
                return;

            block.RefreshCustomInfo();
            block.SetDetailedInfoDirty();
        }

        #endregion

        #region Queries

        // Called on every update from the main thread, between simulation steps
        public static void Update()
        {
            var current = MySession.Static;
            if (current != session)
            {
                Stop();
                if (current?.Ready != true)
                    return;

                Start(current);
            }

            if (session == null)
                return;

            if (IsServer)
            {
                var enabled = Config.Enabled && Config.OreDetectorGps;
                if (enabled != sentEnabled)
                    SendAll(enabled, 0);

                sentEnabled = enabled;
                if (enabled && Common.Plugin.Tick % 10 == 0)
                    Query();
            }
        }

        private static void Start(MySession current)
        {
            session = current;
            generation++;
            serverEnabled = false;
            sentEnabled = false;
            MyAPIGateway.Multiplayer?.RegisterSecureMessageHandler(Channel, OnMessage);
            if (!IsServer)
                Send(Message.Hello, _ => { });
        }

        private static void Stop()
        {
            if (session == null)
                return;

            MyAPIGateway.Multiplayer?.UnregisterSecureMessageHandler(Channel, OnMessage);
            session = null;
        }

        private static void Query()
        {
            var now = session.ElapsedGameTime.TotalSeconds;
            List<long> gone = null;
            foreach (var pair in Detectors)
            {
                var detector = pair.Value;
                if (detector.Count == 0 || detector.Pending != 0 || now < detector.NextQuery)
                    continue;

                detector.NextQuery =
                    now + QuerySeconds + (Random.NextDouble() * 2.0 - 1.0) * QueryJitterSeconds;

                if (!(MyEntities.GetEntityById(pair.Key) is MyOreDetector block))
                {
                    (gone ?? (gone = new List<long>())).Add(pair.Key);
                    continue;
                }

                if (block.IsWorking)
                    Query(block, detector);
            }

            if (gone != null)
                foreach (var entityId in gone)
                    Detectors.Remove(entityId);
        }

        private static void Query(MyOreDetector block, Detector detector)
        {
            var radius = block.m_oreDetectorComponent.DetectionRadius;
            if (radius < 1f)
                return;

            var worldSphere = new BoundingSphereD(block.PositionComp.GetPosition(), radius);
            VoxelMaps.Clear();
            MyGamePruningStructure.GetAllVoxelMapsInSphere(ref worldSphere, VoxelMaps);
            var entityId = block.EntityId;
            var queryGeneration = generation;
            foreach (var voxelMap in VoxelMaps)
            {
                // The same voxel maps as MyOreDetectorComponent: not the physics shapes of a planet
                if (
                    voxelMap is MyVoxelPhysics
                    || voxelMap.GetTopMostParent() is MyVoxelPhysics
                    || voxelMap.Storage == null
                    || voxelMap.MarkedForClose
                )
                    continue;

                OreQuery.Cells(
                    voxelMap,
                    ref worldSphere,
                    out var sphere,
                    out var minCell,
                    out var maxCell
                );
                detector.Pending += OreQuery.StartQuarters(
                    voxelMap,
                    sphere,
                    minCell,
                    maxCell,
                    entityId,
                    (deposits, _) => OnQueryComplete(entityId, queryGeneration, deposits)
                );
            }

            VoxelMaps.Clear();
        }

        // Called on the main thread once per finished query job
        private static void OnQueryComplete(
            long entityId,
            int queryGeneration,
            List<MyEntityOreDeposit> deposits
        )
        {
            if (
                queryGeneration != generation
                || !Detectors.TryGetValue(entityId, out var detector)
                || detector.List == null
            )
                return;

            detector.Pending--;
            if (deposits != null)
            {
                foreach (var deposit in deposits)
                {
                    var voxelMap = deposit.VoxelMap;
                    if (voxelMap == null || voxelMap.Closed)
                        continue;

                    foreach (var data in deposit.Materials)
                    {
                        var material = data.Material;
                        data.ComputeWorldPosition(voxelMap, out var position);
                        var key = new OreKey(
                            voxelMap.EntityId,
                            deposit.CellCoord.X,
                            deposit.CellCoord.Y,
                            deposit.CellCoord.Z,
                            material.Index
                        );
                        if (
                            detector.List.Add(
                                key,
                                material.MinedOre,
                                position.X,
                                position.Y,
                                position.Z
                            )
                        )
                            detector.Changed = true;
                    }
                }
            }

            if (detector.Pending != 0 || !detector.Changed)
                return;

            detector.Changed = false;
            detector.Text = detector.List.Text();
            Changed(entityId, MyEntities.GetEntityById(entityId) as MyOreDetector, detector);
        }

        #endregion

        #region Messages

        private static void Send(Message type, Action<BinaryWriter> write, ulong recipient = 0)
        {
            var multiplayer = MyAPIGateway.Multiplayer;
            if (multiplayer == null || !Sync.MultiplayerActive)
                return;

            byte[] message;
            using (var stream = new MemoryStream())
            {
                using (var writer = new BinaryWriter(stream, Encoding.UTF8))
                {
                    writer.Write((byte)type);
                    write(writer);
                }

                message = stream.ToArray();
            }

            if (!IsServer)
                multiplayer.SendMessageToServer(Channel, message);
            else if (recipient != 0)
                multiplayer.SendMessageTo(Channel, message, recipient);
            else
                multiplayer.SendMessageToOthers(Channel, message);
        }

        // Whether the feature is on and, if it is, the state of every detector with lines. To
        // every client when recipient is 0.
        private static void SendAll(bool enabled, ulong recipient)
        {
            Send(Message.Enabled, writer => writer.Write(enabled), recipient);
            if (!enabled)
                return;

            foreach (var pair in Detectors)
                Send(Message.State, writer => WriteState(writer, pair.Key, pair.Value), recipient);
        }

        private static void WriteState(BinaryWriter writer, long entityId, Detector detector)
        {
            writer.Write(entityId);
            writer.Write(detector?.Count ?? 0);
            writer.Write(detector?.Text ?? "");
        }

        private static void OnMessage(ushort channel, byte[] message, ulong sender, bool fromServer)
        {
            try
            {
                using (var reader = new BinaryReader(new MemoryStream(message), Encoding.UTF8))
                {
                    var type = (Message)reader.ReadByte();
                    if (IsServer)
                        OnServerMessage(type, reader, sender);
                    else if (fromServer)
                        OnClientMessage(type, reader);
                }
            }
            catch (Exception e)
            {
                Log.Warning(e, $"Ore GPS: invalid message from {sender}");
            }
        }

        private static void OnServerMessage(Message type, BinaryReader reader, ulong sender)
        {
            if (!(Config.Enabled && Config.OreDetectorGps))
                return;

            switch (type)
            {
                case Message.Hello:
                    SendAll(true, sender);
                    break;

                case Message.Set:
                    var entityId = reader.ReadInt64();
                    var count = OreGpsList.Clamp(reader.ReadInt32());
                    var identityId = MySession.Static.Players.TryGetIdentityId(sender);
                    if (
                        MyEntities.GetEntityById(entityId) is MyOreDetector block
                        && block.HasPlayerAccess(identityId)
                    )
                    {
                        if (count != GetCount(block))
                            Apply(block, count);
                    }
                    else
                    {
                        // Puts the client's slider back
                        Detectors.TryGetValue(entityId, out var detector);
                        Send(
                            Message.State,
                            writer => WriteState(writer, entityId, detector),
                            sender
                        );
                    }

                    break;
            }
        }

        private static void OnClientMessage(Message type, BinaryReader reader)
        {
            switch (type)
            {
                case Message.Enabled:
                    serverEnabled = reader.ReadBoolean();
                    break;

                case Message.State:
                    var entityId = reader.ReadInt64();
                    var count = reader.ReadInt32();
                    var text = reader.ReadString();
                    if (count == 0)
                        Detectors.Remove(entityId);
                    else
                        Track(entityId, count).Text = text;

                    Refresh(MyEntities.GetEntityById(entityId) as MyOreDetector);
                    break;
            }
        }

        #endregion
    }
}

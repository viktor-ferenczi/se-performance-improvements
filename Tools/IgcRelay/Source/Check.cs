using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using Sandbox.Game.GameSystems.IntergridCommunication;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using Sandbox.ModAPI.Ingame;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ObjectBuilders;
using VRageMath;

namespace IgcRelay;

/// <summary>Compares every answer the game gets with a relay walk of its own, while the world changes.</summary>
[HarmonyPatch(
    typeof(MyAntennaSystem),
    nameof(MyAntennaSystem.CheckConnection),
    typeof(MyEntity),
    typeof(MyDataBroadcaster),
    typeof(long),
    typeof(bool)
)]
public static class Check
{
    internal static long asked,
        heard,
        heardElsewhere,
        wrong,
        wrongInCallback,
        inCallback,
        changed;
    static readonly Dictionary<(long, long, long), (int Frame, bool Answer)> last = new();
    static readonly Random random = new(3473);
    static readonly SortedDictionary<string, int> actions = new();
    internal static readonly List<Drone> drones = new();
    static readonly List<MyEntityBox> proxies = new();
    static readonly Dictionary<long, (MyCubeGrid, MyCubeGrid)> links = new();
    static MyFaction[] factions;
    static long nextLink = 777000;
    static bool inside;

    sealed record MyEntityBox(VRage.Game.Entity.MyEntity Entity);

    [HarmonyPriority(Priority.Last)]
    static void Postfix(
        MyEntity receivingEntity,
        MyDataBroadcaster broadcaster,
        long playerIdentityId,
        bool mutual,
        bool __result
    )
    {
        if (!Plugin.Checking || mutual || receivingEntity is not MyProgrammableBlock listener)
            return;
        var antenna = broadcaster;
        long identity = playerIdentityId;
        bool expected = Fix.Walk(listener, antenna, identity);
        bool answer = __result;
        asked++;
        if (expected)
            heard++;
        if (expected && (antenna?.Entity as MyCubeBlock)?.CubeGrid != listener.CubeGrid)
            heardElsewhere++;
        if (inside)
            inCallback++;
        // Shows that the changes below matter: the answer differs from the one a frame before
        int frame = MySession.Static.GameplayFrameCounter;
        var key = (listener.EntityId, antenna?.AntennaEntityId ?? 0, identity);
        if (
            last.TryGetValue(key, out var before)
            && before.Frame < frame
            && before.Answer != expected
        )
            changed++;
        last[key] = (frame, expected);
        if (answer != expected && inside)
            wrongInCallback++;
        if (answer != expected && wrong++ < 20)
            Plugin.Log(
                $"WRONG frame={frame} listener={listener.CubeGrid.DisplayName} antenna={antenna?.Entity?.DisplayName} expected={expected} callback={inside}"
            );
    }

    // Stands in for a script that a message callback runs: it switches its antenna, then asks for others
    [HarmonyPatch(
        typeof(MyIntergridCommunicationContext),
        nameof(MyIntergridCommunicationContext.InvokeSinglePendingCallback)
    )]
    static class CallbackPatch
    {
        static void Postfix(MyIntergridCommunicationContext __instance)
        {
            if (!Plugin.Checking || __instance.ProgrammableBlock == null)
                return;
            var me = drones.FirstOrDefault(d => d.Block == __instance.ProgrammableBlock);
            if (me == null)
                return;
            inside = true;
            try
            {
                me.Antennas[0].Enabled = !me.Antennas[0].Enabled;
                foreach (var other in drones)
                    if (other != me)
                        MyIGCSystemSessionComponent.Static.ConnectionProvider(
                            other.Block,
                            me.Antennas[0].Components.Get<MyDataBroadcaster>(),
                            me.Block.OwnerId
                        );
            }
            finally
            {
                inside = false;
            }
        }
    }

    static Vector3D Place() =>
        new(random.Next(-3000, 3000), random.Next(-3000, 3000), random.Next(-3000, 3000));

    static void Add(int i)
    {
        var drone = new Drone(
            "check " + i,
            Place(),
            factions[i % factions.Length].FounderId,
            antennas: 2,
            radius: random.Next(500, 3000),
            laser: true
        );
        // Callback without a script: the postfix above does the work
        if (i % 6 == 0)
            drone.Listener.SetMessageCallback("x");
        drones.Add(drone);
    }

    static T Any<T>(IReadOnlyList<T> from) => from[random.Next(from.Count)];

    static long AnyOwner() => Any(factions).FounderId;

    static void Change()
    {
        var d = Any(drones);
        int kind = random.Next(14);
        string name;
        switch (kind)
        {
            case 0:
                name = "antenna switched";
                var a = Any(d.Antennas);
                a.Enabled = !a.Enabled;
                break;
            case 1:
                name = "broadcast switched";
                IMyRadioAntenna b = Any(d.Antennas);
                b.EnableBroadcasting = !b.EnableBroadcasting;
                break;
            case 2:
                name = "radius";
                ((IMyRadioAntenna)Any(d.Antennas)).Radius = random.Next(200, 5000);
                break;
            case 3:
            case 4:
                name = "grid moved";
                d.Grid.PositionComp.SetPosition(Place());
                break;
            case 5:
                name = "programmable block owner";
                d.Block.ChangeOwner(AnyOwner(), MyOwnershipShareModeEnum.Faction);
                break;
            case 6:
                name = "antenna owner and share";
                Any(d.Antennas)
                    .ChangeOwner(
                        AnyOwner(),
                        Any(
                            new[]
                            {
                                MyOwnershipShareModeEnum.None,
                                MyOwnershipShareModeEnum.Faction,
                                MyOwnershipShareModeEnum.All,
                            }
                        )
                    );
                break;
            case 7:
                name = "faction relation";
                var one = Any(factions);
                var two = Any(factions);
                if (one == two)
                    return;
                MySession.Static.Factions.ChangeFactionRelation(
                    one.FactionId,
                    two.FactionId,
                    random.Next(2) == 0
                        ? MyRelationsBetweenFactions.Enemies
                        : MyRelationsBetweenFactions.Friends
                );
                break;
            case 8:
                name = "laser connect";
                var other = Any(drones);
                if (other == d)
                    return;
                d.Laser.Enabled = other.Laser.Enabled = true;
                d.Laser.ConnectToRec(other.Laser.EntityId);
                break;
            case 9:
                if (random.Next(4) != 0)
                    return;
                name = "laser switched";
                d.Laser.Enabled = !d.Laser.Enabled;
                break;
            case 10:
                name = "grids docked";
                var to = Any(drones);
                if (to == d || links.Count > 5)
                    return;
                links[++nextLink] = (d.Grid, to.Grid);
                MyCubeGridGroups.Static.CreateLink(
                    GridLinkTypeEnum.Logical,
                    nextLink,
                    d.Grid,
                    to.Grid
                );
                break;
            case 11:
                name = "grids undocked";
                if (links.Count == 0)
                    return;
                Undock(links.Keys.First());
                break;
            case 12:
                name = "proxy antenna added or removed";
                if (proxies.Count > 8)
                {
                    proxies[0].Entity.Close();
                    proxies.RemoveAt(0);
                }
                else
                    AddProxy();
                break;
            default:
                name = "grid closed and a new one";
                foreach (
                    var link in links
                        .Where(l => l.Value.Item1 == d.Grid || l.Value.Item2 == d.Grid)
                        .ToArray()
                )
                    Undock(link.Key);
                d.Grid.Close();
                drones.Remove(d);
                Add(random.Next(1000));
                break;
        }
        actions[name] = actions.GetValueOrDefault(name) + 1;
    }

    static void Undock(long id)
    {
        var (a, b) = links[id];
        links.Remove(id);
        MyCubeGridGroups.Static.BreakLink(GridLinkTypeEnum.Logical, id, a, b);
    }

    // What a cluster node makes for an antenna on a grid of another node
    static void AddProxy()
    {
        var builder = MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_ProxyAntenna>();
        builder.AntennaEntityId = VRage.MyEntityIdentifier.AllocateId();
        builder.InfoEntityId = VRage.MyEntityIdentifier.AllocateId();
        builder.InfoName = "remote grid";
        builder.HasReceiver = true;
        builder.Position = Place();
        builder.BroadcastRadius = random.Next(1000, 5000);
        builder.Owner = AnyOwner();
        builder.Share = MyOwnershipShareModeEnum.Faction;
        builder.HudParams = new List<MyObjectBuilder_HudEntityParams>();
        builder.PersistentFlags =
            MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.Enabled;
        proxies.Add(new MyEntityBox(MyEntities.CreateFromObjectBuilderAndAdd(builder, false)));
    }

    static int connectedLasers,
        usedProxies;

    public static bool Step(int frame)
    {
        if (frame == 1)
        {
            factions = Plugin.Factions(4);
            for (int i = 0; i < 24; i++)
                Add(i);
            for (int i = 0; i < 6; i++)
                AddProxy();
            return false;
        }
        if (frame < 120)
            return false;
        if (frame % 3 == 0)
            Change();
        foreach (var d in drones)
        {
            d.Drain();
            d.Igc.SendBroadcastMessage("relay", frame, TransmissionDistance.AntennaRelay);
        }
        if (frame % 60 == 0)
        {
            connectedLasers += drones.Count(d =>
                d.Laser.State == MyLaserAntenna.StateEnum.connected
            );
            usedProxies += proxies.Count(p => ((MyProxyAntenna)p.Entity).Active);
        }
        if (frame % 2000 != 0)
            return false;
        Plugin.Log(
            $"check frame={frame} asked={asked} heard={heard} changedSinceLastFrame={changed} inCallback={inCallback} wrong={wrong} walks={Fix.Walks} applied={Fix.Applied} connectedLasers={connectedLasers} activeProxies={usedProxies}"
        );
        if (frame < 10000)
            return false;
        // The callbacks' questions are walks of their own, so count the rest
        if (Fix.Applied && Fix.Walks - inCallback > (asked - inCallback) / 2)
            throw new Exception("Applied, but the walks are not shared");
        if (Plugin.Unguarded && (wrongInCallback == 0 || wrongInCallback != wrong))
            throw new Exception("The check missed the callbacks' stale answers, or found others");
        if ((wrong > 0 && !Plugin.Unguarded) || heard == 0 || changed == 0 || inCallback == 0)
            throw new Exception("Wrong answers, or the check did not cover everything");
        foreach (var (name, count) in actions)
            Plugin.Log($"action {name}: {count}");
        return true;
    }
}

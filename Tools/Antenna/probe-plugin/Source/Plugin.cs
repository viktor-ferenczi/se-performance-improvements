using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using Sandbox.Engine.Utils;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using Sandbox.Game.World;
using VRage.Game.Entity;
using VRage.Plugins;
using VRage.Utils;
using VRageMath;

namespace AntennaProbe;

// Regression probe for the antenna refresh fix (FixAntennaRefresh) of the Performance plugin, on
// the dedicated server or an offline client.
//
// After every MyRadioAntenna.UpdateAfterSimulation10 it computes the antenna's broadcaster and
// receiver sets the way the game does and compares them with the sets the antenna has. Without
// the fix the game has just computed them, so they must match; with the fix they must match too,
// whether it refreshed the antenna or skipped it. It also checks the state the found/lost events
// leave behind: after an update no remembered broadcaster may have lost its entity, and every
// broadcaster in the set must be remembered.
//
// Every 10 seconds it writes one "AntennaProbe:" line into the game log. Environment:
//   ANTENNA_PROBE_CHECK=0   time the antenna updates only, without the comparison
//   ANTENNA_PROBE_STIR=N    about every 2 s give N ships with antennas a new velocity (or
//                           move N static grids with antennas up to 300 m) and change the
//                           radius, broadcasting or power of N antennas; about every 30 s
//                           delete one grid with an antenna
//
// The "why" field counts the fix's refreshes since the start by reason: forced (once a second),
// epoch (group, radio system or component change), own (the antenna changed) and log (a
// broadcaster crossed one of its spheres).
public class Plugin : IPlugin
{
    public void Init(object gameInstance)
    {
        new Harmony("AntennaProbe").PatchAll(typeof(Plugin).Assembly);
        Probe.Log($"loaded check={Probe.Check} stir={Probe.Stir}");
    }

    public void Update() => Probe.Tick();

    public void Dispose() { }
}

public static class Probe
{
    private const int PeriodFrames = 600;

    public static readonly bool Check =
        Environment.GetEnvironmentVariable("ANTENNA_PROBE_CHECK") != "0";
    public static readonly int Stir = int.TryParse(
        Environment.GetEnvironmentVariable("ANTENNA_PROBE_STIR"),
        out var n
    )
        ? n
        : 0;

    private delegate void ContactingDelegate(
        MyDataReceiver receiver,
        ref HashSet<MyDataBroadcaster> output
    );

    private static readonly ContactingDelegate Contacting =
        AccessTools.MethodDelegate<ContactingDelegate>(
            AccessTools.Method(typeof(MyDataReceiver), "GetBroadcastersContactingMe"),
            virtualCall: true
        );

    private static readonly AccessTools.FieldRef<
        MyDataReceiver,
        List<MyDataBroadcaster>
    > Remembered = AccessTools.FieldRefAccess<MyDataReceiver, List<MyDataBroadcaster>>(
        "m_lastBroadcastersInRange"
    );

    private static readonly Type FixType = AccessTools.TypeByName(
        "Shared.Patches.MyRadioAntennaPatch"
    );

    private static readonly HashSet<MyDataBroadcaster> ExpectedBroadcasters =
        new HashSet<MyDataBroadcaster>();
    private static readonly HashSet<MyDataReceiver> ExpectedReceivers =
        new HashSet<MyDataReceiver>();
    private static readonly List<MyDataBroadcaster> Found = new List<MyDataBroadcaster>();
    private static readonly HashSet<long> RememberedIds = new HashSet<long>();
    private static readonly Random Random = new Random(2597);

    private static int frames;
    private static long updates,
        @checked,
        setMismatches,
        eventMismatches,
        updateTicks;
    private static long sessionTicks,
        sessionFrames;
    private static long moved,
        changed,
        closed;
    private static long lastRefreshes,
        lastSkips;
    private static int logged;

    public static void Log(string message) =>
        MyLog.Default.WriteLineAndConsole($"AntennaProbe: {message}");

    public static void Timed(long ticks)
    {
        updates++;
        updateTicks += ticks;
    }

    public static void Session(long ticks)
    {
        sessionFrames++;
        sessionTicks += ticks;
    }

    private static long FixCounter(string name)
    {
        if (FixType == null)
            return 0;
        var field = AccessTools.Field(FixType, name);
        var value =
            field != null
                ? field.GetValue(null)
                : AccessTools.Property(FixType, name)?.GetValue(null);
        return value == null ? 0 : Convert.ToInt64(value);
    }

    private static string FixState()
    {
        var info = Harmony.GetPatchInfo(
            AccessTools.Method(
                typeof(MyRadioAntenna),
                nameof(MyRadioAntenna.UpdateAfterSimulation10)
            )
        );
        return
            info != null
            && info.Transpilers.Any(p => p.PatchMethod.DeclaringType?.Name == "MyRadioAntennaPatch")
            ? "on"
            : "off";
    }

    public static void Compare(MyRadioAntenna antenna)
    {
        if (!Check || !MyFakes.ENABLE_RADIO_HUD)
            return;
        var receiver = antenna.Components.Get<MyDataReceiver>();
        if (receiver == null)
            return;
        var broadcaster = receiver.Broadcaster;
        @checked++;

        // MyDataReceiver.UpdateBroadcastersInRange and MyRadioBroadcaster.UpdateReceiversInRange,
        // into separate sets
        ExpectedBroadcasters.Clear();
        ExpectedReceivers.Clear();
        if (receiver.Enabled)
        {
            var output = ExpectedBroadcasters;
            Contacting(receiver, ref output);
            if (broadcaster != null)
                ExpectedBroadcasters.Add(broadcaster);

            if (broadcaster is MyRadioBroadcaster radio && radio.Enabled)
            {
                Found.Clear();
                MyRadioBroadcasters.GetAllBroadcastersInSphere(
                    new BoundingSphereD(antenna.PositionComp.GetPosition(), radio.BroadcastRadius),
                    Found
                );
                foreach (var other in Found)
                    if (other.Receiver != null)
                        ExpectedReceivers.Add(other.Receiver);
                if (radio.Receiver != null)
                    ExpectedReceivers.Add(radio.Receiver);
                var receivers = ExpectedReceivers;
                MyAntennaSystem.Static.GetEntityReceivers(antenna, ref receivers);
            }
        }

        var actualReceivers = broadcaster?.ReceiversInRange;
        var receiversMatch =
            actualReceivers == null
                ? ExpectedReceivers.Count == 0
                : actualReceivers.SetEquals(ExpectedReceivers);
        if (!receiver.BroadcastersInRange.SetEquals(ExpectedBroadcasters) || !receiversMatch)
        {
            setMismatches++;
            if (logged++ < 20)
                Log(
                    $"set mismatch antenna={antenna.EntityId} grid={antenna.CubeGrid.DisplayName}"
                        + $" broadcasters={receiver.BroadcastersInRange.Count}/{ExpectedBroadcasters.Count}"
                        + $" missing={string.Join(",", ExpectedBroadcasters.Except(receiver.BroadcastersInRange).Select(b => b.AntennaEntityId))}"
                        + $" extra={string.Join(",", receiver.BroadcastersInRange.Except(ExpectedBroadcasters).Select(b => b.AntennaEntityId))}"
                        + $" receivers={actualReceivers?.Count ?? 0}/{ExpectedReceivers.Count}"
                );
        }

        // What the events leave behind: the remembered list after the game's refresh
        // (a disabled receiver's refresh returns before it, so its list stays as it is)
        if (!receiver.Enabled)
            return;
        var remembered = Remembered(receiver);
        RememberedIds.Clear();
        var stale = false;
        foreach (var b in remembered)
        {
            if (b.Entity == null)
                stale = true;
            else
                RememberedIds.Add(b.AntennaEntityId);
        }

        var unannounced = receiver.BroadcastersInRange.Any(b =>
            b.Entity != null && !RememberedIds.Contains(b.AntennaEntityId)
        );
        if (stale || unannounced)
        {
            eventMismatches++;
            if (logged++ < 20)
                Log(
                    $"event mismatch antenna={antenna.EntityId} stale={stale} unannounced={unannounced}"
                );
        }
    }

    public static void Tick()
    {
        if (MySession.Static == null || !MySession.Static.Ready)
        {
            frames = 0;
            return;
        }

        // 127 frames, so the changes do not always land on the fix's once a second refresh
        if (Stir > 0 && MySession.Static.GameplayFrameCounter % 127 == 0)
            DoStir(MySession.Static.GameplayFrameCounter % (127 * 14) == 0);

        if (++frames < PeriodFrames)
            return;
        frames = 0;

        var all = MyEntities
            .GetEntities()
            .OfType<MyCubeGrid>()
            .SelectMany(g => g.GetFatBlocks<MyRadioAntenna>())
            .ToList();
        var antennas = all.Count;
        var receiving = 0;
        var broadcasting = 0;
        long inRange = 0;
        double radii = 0;
        foreach (var antenna in all)
        {
            var r = antenna.Components.Get<MyDataReceiver>();
            var b = antenna.Components.Get<MyDataBroadcaster>() as MyRadioBroadcaster;
            if (r != null && r.Enabled)
                receiving++;
            if (b != null && b.Enabled)
            {
                broadcasting++;
                radii += b.BroadcastRadius;
            }
            inRange += (r?.BroadcastersInRange.Count ?? 0) + (b?.ReceiversInRange.Count ?? 0);
        }
        var refreshes = FixCounter("Refreshes");
        var skips = FixCounter("Skips");
        var tick = PeriodFrames;
        Log(
            $"fix={FixState()} antennas={antennas} updates={updates} checked={@checked}"
                + $" setMismatch={setMismatches} eventMismatch={eventMismatches}"
                + $" refreshes={refreshes - lastRefreshes} skips={skips - lastSkips}"
                + $" antennaUs={updateTicks * 1e6 / Stopwatch.Frequency / tick:0.0}"
                + $" sessionMs={(sessionFrames == 0 ? 0 : sessionTicks * 1e3 / Stopwatch.Frequency / sessionFrames):0.000}"
                + $" moved={moved} changed={changed} closed={closed}"
                + $" receiving={receiving} broadcasting={broadcasting} inRange={inRange} radii={radii:0}"
                + $" why={FixCounter("ForcedRefreshes")}/{FixCounter("EpochRefreshes")}/{FixCounter("OwnRefreshes")}/{FixCounter("LogRefreshes")}"
        );
        lastRefreshes = refreshes;
        lastSkips = skips;
        updates = @checked = setMismatches = eventMismatches = updateTicks = 0;
        sessionTicks = sessionFrames = 0;
        moved = changed = closed = 0;
    }

    private static void DoStir(bool close)
    {
        var antennas = MyEntities
            .GetEntities()
            .OfType<MyCubeGrid>()
            .Where(g => !g.MarkedForClose && g.Physics != null)
            .SelectMany(g => g.GetFatBlocks<MyRadioAntenna>())
            .ToList();
        if (antennas.Count == 0)
            return;

        for (var i = 0; i < Stir; i++)
        {
            var grid = antennas[Random.Next(antennas.Count)].CubeGrid;
            var offset = new Vector3D(
                Random.Next(-300, 301),
                Random.Next(-300, 301),
                Random.Next(-300, 301)
            );
            if (grid.IsStatic)
            {
                // A relay station jumping a few hundred meters
                var matrix = grid.WorldMatrix;
                matrix.Translation += offset;
                grid.Teleport(matrix);
            }
            else
            {
                grid.Physics.LinearVelocity = (Vector3)(offset / 10);
            }

            moved++;
        }

        for (var i = 0; i < Stir; i++)
        {
            var antenna = antennas[Random.Next(antennas.Count)];
            Sandbox.ModAPI.Ingame.IMyRadioAntenna api = antenna;
            switch (Random.Next(3))
            {
                case 0:
                    api.Radius = (float)(Random.NextDouble() * 50000);
                    break;
                case 1:
                    api.EnableBroadcasting = !api.EnableBroadcasting;
                    break;
                default:
                    antenna.Enabled = !antenna.Enabled;
                    break;
            }

            changed++;
        }

        if (close)
        {
            antennas[Random.Next(antennas.Count)].CubeGrid.Close();
            closed++;
        }
    }
}

[HarmonyPatch(typeof(MyRadioAntenna), nameof(MyRadioAntenna.UpdateAfterSimulation10))]
public static class UpdatePatch
{
    [HarmonyPriority(Priority.First)]
    public static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    // Runs first among the postfixes: the time covers the update, not the comparison
    [HarmonyPriority(Priority.First)]
    public static void Postfix(long __state) => Probe.Timed(Stopwatch.GetTimestamp() - __state);
}

[HarmonyPatch(typeof(MyRadioAntenna), nameof(MyRadioAntenna.UpdateAfterSimulation10))]
public static class ComparePatch
{
    [HarmonyPriority(Priority.Last)]
    public static void Postfix(MyRadioAntenna __instance) => Probe.Compare(__instance);
}

[HarmonyPatch(typeof(MySession), nameof(MySession.Update))]
public static class SessionPatch
{
    public static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    public static void Postfix(long __state) => Probe.Session(Stopwatch.GetTimestamp() - __state);
}

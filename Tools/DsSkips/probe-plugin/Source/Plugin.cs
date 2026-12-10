using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage.Collections;
using VRage.Game.Entity;
using VRage.Plugins;

namespace DsSkipsProbe;

// Test plugin for FixSafeZoneLoop and FixDsSoundEmitters (SE-2600). Writes into DSSKIPS_PROBE_DIR:
//
// ticks.log  every 10 s: tick rate, the main thread's busy time per tick (MySession.Update),
//            the time per tick spent in MySafeZone.UpdateBeforeSimulation (all zones) and in
//            MyEntity3DSoundEmitter.Update (all emitters), with call counts
// zones.log  every DSSKIPS_PROBE_ZONES_TICKS ticks (default 1800): what each safe zone contains,
//            by physics state and IsSafe
// check.log  with DSSKIPS_PROBE_CHECK=N: every N ticks, the entities each zone's loop acts on
//            (pushes, destroys, closes), computed the vanilla way and by FixSafeZoneLoop's
//            cache; any difference is logged as MISMATCH. "done" after DSSKIPS_PROBE_CHECKS passes
// actions.log every 10 s: how many entities the zone loops acted on, by kind (counted in
//            the methods the loop calls), so off and on runs can be compared
//
// DSSKIPS_PROBE_STIR=N: every N ticks after the warm-up, change the world in ways the loop's cache
// has to follow (see Stir): blacklist a contained grid so it gets pushed, convert it to static
// and back, turn the zone off and on.
public class Plugin : IPlugin
{
    private static readonly string Dir = Environment.GetEnvironmentVariable("DSSKIPS_PROBE_DIR");
    private static readonly int Warmup = Env("DSSKIPS_PROBE_WARMUP", 1200);
    private static readonly int ZonesTicks = Env("DSSKIPS_PROBE_ZONES_TICKS", 1800);
    private static readonly int CheckTicks = Env("DSSKIPS_PROBE_CHECK", 0);
    private static readonly int Checks = Env("DSSKIPS_PROBE_CHECKS", 0);
    private static readonly int StirTicks = Env("DSSKIPS_PROBE_STIR", 0);

    private static readonly AccessTools.FieldRef<MySafeZone, MyConcurrentHashSet<long>> Contained =
        AccessTools.FieldRefAccess<MySafeZone, MyConcurrentHashSet<long>>("m_containedEntities");

    private static readonly MethodInfo IsSafeMethod = AccessTools.Method(
        typeof(MySafeZone),
        "IsSafe"
    );

    private readonly Stopwatch window = new();
    private long last;
    private int tick;
    private int checksDone;
    private int mismatches;
    private readonly Random random = new(2600);

    // Main thread time in MySession.Update per tick, in Stopwatch ticks
    internal static readonly List<long> Busy = new(1024);
    internal static long ZoneTime,
        ZoneCalls,
        EmitterTime,
        EmitterCalls;
    internal static readonly Dictionary<string, int> Actions = new();

    private static int Env(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : fallback;

    public void Init(object gameInstance)
    {
        if (Dir == null)
            return;
        Directory.CreateDirectory(Dir);
        new Harmony("DsSkipsProbe").PatchAll(typeof(Plugin).Assembly);
    }

    public void Dispose() { }

    public void Update()
    {
        if (Dir == null || MySession.Static?.Ready != true)
            return;

        tick++;
        Ticks();

        if (tick < Warmup)
            return;
        var t = tick - Warmup;

        if (ZonesTicks > 0 && t % ZonesTicks == 0)
            Try("zones.log", Zones);

        if (StirTicks > 0 && t > 0 && t % StirTicks == 0)
            Try("stir.log", Stir);

        if (CheckTicks > 0 && checksDone < Checks && t % CheckTicks == 0)
        {
            checksDone++;
            Try("check.log", Check);
            if (checksDone == Checks)
                Write("check.log", $"done passes={checksDone} mismatches={mismatches}\n");
        }
    }

    private static void Try(string file, Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Write(file, $"failed: {e}\n");
        }
    }

    internal static void Write(string file, string text) =>
        File.AppendAllText(Path.Combine(Dir, file), text);

    private static IEnumerable<MySafeZone> SafeZones() =>
        MyEntities.GetEntities().OfType<MySafeZone>().ToList();

    private static object PerformanceConfig()
    {
        var common = AppDomain
            .CurrentDomain.GetAssemblies()
            .Select(a => a.GetType("Shared.Plugin.Common", false))
            .FirstOrDefault(x => x != null);
        return common
            ?.GetProperty("Config", BindingFlags.Public | BindingFlags.Static)
            ?.GetValue(null);
    }

    private static string Option(string name)
    {
        var config = PerformanceConfig();
        return config?.GetType().GetProperty(name)?.GetValue(config)?.ToString() ?? "n/a";
    }

    private void Ticks()
    {
        var now = Stopwatch.GetTimestamp();
        last = now;
        if (!window.IsRunning)
        {
            window.Restart();
            Busy.Clear();
            ZoneTime = ZoneCalls = EmitterTime = EmitterCalls = 0;
            return;
        }
        if (window.Elapsed.TotalSeconds < 10)
            return;

        var secs = window.Elapsed.TotalSeconds;
        var busy = Busy.Select(b => b * 1000.0 / Stopwatch.Frequency).OrderBy(b => b).ToList();
        var n = busy.Count;
        double B(double q) => n == 0 ? 0 : busy[Math.Min(n - 1, (int)(q * n))];
        double PerTick(long t) => n == 0 ? 0 : t * 1e6 / Stopwatch.Frequency / n;
        Write(
            "ticks.log",
            string.Format(
                CultureInfo.InvariantCulture,
                "{0:O} tick={1} ticks={2} ups={3:F2} busy_mean_ms={4:F3} busy_p50_ms={5:F3} busy_p99_ms={6:F2} busy_max_ms={7:F2} "
                    + "zone_us={8:F2} zone_calls={9:F1} emitter_us={10:F2} emitter_calls={11:F1} FixSafeZoneLoop={12} FixDsSoundEmitters={13}\n",
                DateTime.UtcNow,
                tick,
                n,
                n / secs,
                n == 0 ? 0 : busy.Sum() / n,
                B(0.5),
                B(0.99),
                n == 0 ? 0 : busy[n - 1],
                PerTick(ZoneTime),
                n == 0 ? 0 : (double)ZoneCalls / n,
                PerTick(EmitterTime),
                n == 0 ? 0 : (double)EmitterCalls / n,
                Option("FixSafeZoneLoop"),
                Option("FixDsSoundEmitters")
            )
        );
        lock (Actions)
        {
            if (Actions.Count > 0)
            {
                Write(
                    "actions.log",
                    $"{DateTime.UtcNow:O} tick={tick} "
                        + string.Join(
                            " ",
                            Actions.OrderBy(a => a.Key).Select(a => $"{a.Key}={a.Value}")
                        )
                        + "\n"
                );
                Actions.Clear();
            }
        }
        Busy.Clear();
        ZoneTime = ZoneCalls = EmitterTime = EmitterCalls = 0;
        window.Restart();
    }

    private static bool IsSafe(MySafeZone zone, MyEntity entity) =>
        (bool)IsSafeMethod.Invoke(zone, new object[] { entity });

    private void Zones()
    {
        var sb = new StringBuilder();
        foreach (var zone in SafeZones())
        {
            int ids = 0,
                missing = 0,
                noPhysics = 0,
                statics = 0,
                kinematic = 0,
                dynamic = 0,
                unsafeDynamic = 0;
            var types = new Dictionary<string, int>();
            foreach (var id in Contained(zone).ToList())
            {
                ids++;
                if (!MyEntities.TryGetEntityById(id, out var entity))
                {
                    missing++;
                    continue;
                }
                var type = entity.GetType().Name;
                types[type] = types.TryGetValue(type, out var c) ? c + 1 : 1;
                if (entity.Physics == null)
                    noPhysics++;
                else if (entity.Physics.IsKinematic)
                    kinematic++;
                else if (entity.Physics.IsStatic)
                    statics++;
                else
                {
                    dynamic++;
                    if (!IsSafe(zone, entity))
                        unsafeDynamic++;
                }
            }
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "{0:O} tick={1} zone={2} enabled={3} needs_update={4} ids={5} missing={6} no_physics={7} static={8} kinematic={9} dynamic={10} unsafe_dynamic={11} types={12}\n",
                DateTime.UtcNow,
                tick,
                zone.EntityId,
                zone.Enabled,
                zone.NeedsUpdate,
                ids,
                missing,
                noPhysics,
                statics,
                kinematic,
                dynamic,
                unsafeDynamic,
                string.Join(
                    ",",
                    types.OrderByDescending(x => x.Value).Select(x => $"{x.Key}:{x.Value}")
                )
            );
        }
        Write("zones.log", sb.ToString());
    }

    // The entities vanilla's loop would act on this tick
    private static List<MyEntity> VanillaTargets(MySafeZone zone)
    {
        var result = new List<MyEntity>();
        if (!zone.Enabled)
            return result;
        foreach (var id in Contained(zone).ToList())
        {
            if (!MyEntities.TryGetEntityById(id, out var entity))
                continue;
            if (
                (entity.Physics != null && (entity.Physics.IsKinematic || entity.Physics.IsStatic))
                || IsSafe(zone, entity)
            )
                continue;
            result.Add(entity);
        }
        return result;
    }

    // The entities FixSafeZoneLoop's cache would act on this tick (its public test hook)
    private static List<MyEntity> FixTargets(MySafeZone zone)
    {
        var patch = AppDomain
            .CurrentDomain.GetAssemblies()
            .Select(a => a.GetType("Shared.Patches.SafeZoneLoopPatch", false))
            .FirstOrDefault(x => x != null);
        var method = patch?.GetMethod("CollectTargets", BindingFlags.Public | BindingFlags.Static);
        if (method == null)
            return null;
        var result = new List<MyEntity>();
        method.Invoke(null, new object[] { zone, result });
        return result;
    }

    private void Check()
    {
        var sb = new StringBuilder();
        int zones = 0,
            targets = 0;
        foreach (var zone in SafeZones())
        {
            zones++;
            var vanilla = VanillaTargets(zone).Select(e => e.EntityId).OrderBy(x => x).ToList();
            var fix = FixTargets(zone)?.Select(e => e.EntityId).OrderBy(x => x).ToList();
            targets += vanilla.Count;
            if (fix == null)
            {
                sb.Append($"tick={tick} zone={zone.EntityId} no fix hook\n");
                continue;
            }
            if (!vanilla.SequenceEqual(fix))
            {
                mismatches++;
                sb.Append(
                    $"MISMATCH tick={tick} zone={zone.EntityId} vanilla=[{string.Join(",", vanilla)}] fix=[{string.Join(",", fix)}]\n"
                );
            }
        }
        sb.Append(
            $"pass {checksDone} tick={tick} zones={zones} targets={targets} mismatches={mismatches}\n"
        );
        Write("check.log", sb.ToString());
    }

    // Changes the cache has to follow, one per stir, in a cycle on the zone with the most
    // entities: a dynamic contained grid loses its owner (the world owner may ignore safe zones
    // as an admin) and is blacklisted, so it becomes a target and gets pushed and its motors
    // locked; it is converted to static and back; the zone is turned off and on and its settings
    // are restored. The stir interval has to be longer than Performance's IsSafe cache (about
    // 2 s) for the settings to show. Meteors are not stirred: entering a zone that does not allow
    // shooting closes them before they are added to it.
    private int stirs;
    private MyCubeGrid stirGrid;
    private MySafeZone stirZone;
    private Sandbox.Common.ObjectBuilders.MySafeZoneAccess savedAccess;
    private VRage.Game.ObjectBuilders.Components.MySafeZoneAction savedActions;

    private void Stir()
    {
        var step = stirs++ % 5;
        if (step == 0)
        {
            stirZone = SafeZones().OrderByDescending(z => Contained(z).Count).FirstOrDefault();
            var grids =
                stirZone == null
                    ? new List<MyCubeGrid>()
                    : Contained(stirZone)
                        .ToList()
                        .Select(id =>
                            MyEntities.TryGetEntityById(id, out var e) ? e as MyCubeGrid : null
                        )
                        .Where(g => g != null && g.Physics != null && !g.IsStatic)
                        .ToList();
            stirGrid = grids.Count == 0 ? null : grids[random.Next(grids.Count)];
        }
        var zone = stirZone;
        if (zone == null || stirGrid == null)
            return;

        string what;
        switch (step)
        {
            case 0:
                savedAccess = zone.AccessTypeGrids;
                savedActions = zone.AllowedActions;
                stirGrid.ChangeGridOwnership(0, VRage.Game.MyOwnershipShareModeEnum.None);
                zone.AccessTypeGrids = Sandbox.Common.ObjectBuilders.MySafeZoneAccess.Blacklist;
                zone.Entities.Add(stirGrid.EntityId);
                zone.AllowedActions &= ~VRage
                    .Game
                    .ObjectBuilders
                    .Components
                    .MySafeZoneAction
                    .Shooting;
                what = "blacklist";
                break;
            case 1:
                stirGrid.Physics?.ClearSpeed();
                stirGrid.ConvertToStatic();
                what = "to_static";
                break;
            case 2:
                stirGrid.OnConvertToDynamic();
                what = "to_dynamic";
                break;
            case 3:
                zone.Enabled = false;
                what = "disable";
                break;
            default:
                zone.Enabled = true;
                zone.Entities.Remove(stirGrid.EntityId);
                zone.AccessTypeGrids = savedAccess;
                zone.AllowedActions = savedActions;
                what = "enable_restore";
                break;
        }
        var contained = Contained(zone).Contains(stirGrid.EntityId);
        var safe = !stirGrid.Closed && IsSafe(zone, stirGrid);
        Write(
            "stir.log",
            $"{DateTime.UtcNow:O} tick={tick} {what} zone={zone.EntityId} grid={stirGrid.EntityId} contained={contained} static={stirGrid.IsStatic} safe={safe} locked={stirGrid.ForceLockMotors.Value} ids={Contained(zone).Count}\n"
        );
    }
}

[HarmonyPatch(typeof(MySession), nameof(MySession.Update))]
internal static class SessionUpdateTiming
{
    private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void Postfix(long __state) =>
        Plugin.Busy.Add(Stopwatch.GetTimestamp() - __state);
}

[HarmonyPatch(typeof(MySafeZone), nameof(MySafeZone.UpdateBeforeSimulation))]
internal static class SafeZoneTiming
{
    [HarmonyPriority(Priority.First)]
    private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    [HarmonyPriority(Priority.Last)]
    private static void Postfix(long __state)
    {
        Plugin.ZoneTime += Stopwatch.GetTimestamp() - __state;
        Plugin.ZoneCalls++;
    }
}

[HarmonyPatch(typeof(MyEntity3DSoundEmitter), nameof(MyEntity3DSoundEmitter.Update))]
internal static class EmitterTiming
{
    [HarmonyPriority(Priority.First)]
    private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    [HarmonyPriority(Priority.Last)]
    private static void Postfix(long __state)
    {
        Plugin.EmitterTime += Stopwatch.GetTimestamp() - __state;
        Plugin.EmitterCalls++;
    }
}

// What the zone loops did: counted where the loop's actions land, only while a zone loop runs
internal static class InZoneLoop
{
    [ThreadStatic]
    internal static bool Active;

    internal static void Count(string kind)
    {
        if (!Active)
            return;
        lock (Plugin.Actions)
            Plugin.Actions[kind] = Plugin.Actions.TryGetValue(kind, out var c) ? c + 1 : 1;
    }
}

[HarmonyPatch(typeof(MySafeZone), nameof(MySafeZone.UpdateBeforeSimulation))]
internal static class SafeZoneLoopScope
{
    [HarmonyPriority(Priority.First + 1)]
    private static void Prefix() => InZoneLoop.Active = true;

    [HarmonyPriority(Priority.Last - 1)]
    private static void Postfix() => InZoneLoop.Active = false;
}

[HarmonyPatch]
internal static class ActionCounters
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(Sandbox.Game.Weapons.MyAmmoBase), "MarkForDestroy");
        yield return AccessTools.Method(typeof(Sandbox.Game.Weapons.MyMissile), "MarkForDestroy");
        yield return AccessTools.Method(typeof(MyMeteor.MyMeteorGameLogic), "MarkForClose");
        yield return AccessTools.Method(
            typeof(Sandbox.Engine.Physics.MyPhysicsBody),
            "AddForce",
            new[]
            {
                typeof(VRage.Game.Components.MyPhysicsForceType),
                typeof(VRageMath.Vector3?),
                typeof(VRageMath.Vector3D?),
                typeof(VRageMath.Vector3?),
                typeof(float?),
                typeof(bool),
                typeof(bool),
            }
        );
        yield return AccessTools.Method(typeof(MySafeZone), "ForceLockGridMotors");
    }

    private static void Prefix(MethodBase __originalMethod) =>
        InZoneLoop.Count(__originalMethod.Name);
}

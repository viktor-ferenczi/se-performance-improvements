using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using HarmonyLib;
using Havok;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using Sandbox.Game.World;
using Sandbox.RenderDirect.ActorComponents;
using VRage.FileSystem;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.Game.ModAPI.Interfaces;
using VRage.Plugins;
using VRage.Utils;
using VRageMath;

namespace FlameProbe;

// Regression probe for SE-2603 (Performance: thruster flame damage casts only when something is
// in range), client (Pulsar) and dedicated server (Magnetar). Writes into FLAME_PROBE_DIR:
//   probe.log  progress, "world ready", "window open", violations, the summary and DONE
//   stats.tsv  one line per 600 frames: flames, casts, hits, skips, checks, times
//   damage.tsv every damage thruster flames dealt in the window: frame, target, amount
//   hits.tsv   what the flames' queries found that could take damage, other than their own grid
//
// Shadow check (FLAME_PROBE_VERIFY=1, the default): before every flame cast the probe runs the
// game's Havok query itself and works out, the way ThrustDamageDealDamage does, whether it
// would damage anything. Every flame that Performance skips (fix on), or would skip (fix off,
// asked through MyThrustDamagePatch.NothingToDamage), must come out as no damage: else a violation.
//
// FLAME_PROBE_DISABLE=1 skips ThrustDamageAsync altogether: the most any fix could save.
// FLAME_PROBE_REPLICATE=1 (DS) marks every grid as replicated to a player, so its thrusters
// run the damage timer every 100 frames as they do near a connected player.
public class Plugin : IPlugin
{
    public void Init(object gameInstance)
    {
        new Harmony("FlameProbe").PatchAll(typeof(Plugin).Assembly);
        Probe.Log($"loaded, fix check: {(Probe.NothingToDamage != null ? "found" : "missing")}");
    }

    public void Update() { }

    public void Dispose() { }
}

public static class Probe
{
    private static readonly string Dir =
        Environment.GetEnvironmentVariable("FLAME_PROBE_DIR")
        ?? Path.Combine(MyFileSystem.UserDataPath, "flame-probe");
    public static string OutDir => Dir;
    private static readonly int Warmup = Env("FLAME_PROBE_WARMUP", 1200);
    private static readonly int Frames = Env("FLAME_PROBE_FRAMES", 3600);
    private static readonly bool Verify = Env("FLAME_PROBE_VERIFY", 1) != 0;
    public static readonly bool Disable = Env("FLAME_PROBE_DISABLE", 0) != 0;
    private static readonly bool Replicate = Env("FLAME_PROBE_REPLICATE", 0) != 0;
    private static readonly bool Scenario = Env("FLAME_PROBE_SCENARIO", 0) != 0;
    private static readonly double TickMs = 1000.0 / Stopwatch.Frequency;

    public static readonly Func<
        MyThrust,
        MyThrustFlameAnimator.FlameInfo,
        LineD,
        bool
    > NothingToDamage = FindNothingToDamage();

    private static readonly Func<MyThrust, float> FlameDamage = t => t.BlockDefinition.FlameDamage;

    private static int frame = -1;
    private static bool done;
    public static bool Measuring => frame >= Warmup && !done;

    private sealed class Counters
    {
        public long Calls,
            Casts,
            Hits,
            Foreign,
            Damaging,
            Skipped,
            Predicted,
            Checked,
            Violations;
        public long SessionTicks,
            DamageTicks,
            CastTicks,
            Frames;

        public void Add(Counters c)
        {
            Calls += c.Calls;
            Casts += c.Casts;
            Hits += c.Hits;
            Foreign += c.Foreign;
            Damaging += c.Damaging;
            Skipped += c.Skipped;
            Predicted += c.Predicted;
            Checked += c.Checked;
            Violations += c.Violations;
            SessionTicks += c.SessionTicks;
            DamageTicks += c.DamageTicks;
            CastTicks += c.CastTicks;
            Frames += c.Frames;
        }
    }

    private static Counters interval = new();
    private static readonly Counters Window = new();
    private static readonly List<string> DamageLines = new();
    private static readonly List<string> HitLines = new();
    private static readonly Dictionary<string, long> ForeignTypes = new();
    private static readonly List<HkBodyCollision> Shadow = new();
    private static HashSet<HkShape> shapeSet = new();
    private static readonly List<MySlimBlock> Blocks = new();
    private static int thrusters,
        flames;

    private static int Env(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : fallback;

    private static Func<
        MyThrust,
        MyThrustFlameAnimator.FlameInfo,
        LineD,
        bool
    > FindNothingToDamage()
    {
        var type = AccessTools.TypeByName("Shared.Patches.MyThrustDamagePatch");
        var method = type == null ? null : AccessTools.Method(type, "NothingToDamage");
        return method == null
            ? null
            : AccessTools.MethodDelegate<
                Func<MyThrust, MyThrustFlameAnimator.FlameInfo, LineD, bool>
            >(method);
    }

    public static void Log(string message)
    {
        Directory.CreateDirectory(Dir);
        File.AppendAllText(
            Path.Combine(Dir, "probe.log"),
            $"{DateTime.UtcNow:HH:mm:ss.fff} {message}{Environment.NewLine}"
        );
        MyLog.Default.WriteLine("FlameProbe: " + message);
    }

    public static void BeginFrame()
    {
        if (done || MySession.Static?.Ready != true)
            return;
        frame++;
        if (frame == 0)
        {
            Count();
            Log(
                $"world ready, {thrusters} thrusters, {flames} damaging flames, warmup {Warmup} frames, measuring {Frames}"
                    + (Disable ? ", damage disabled" : "")
            );
        }
        if (Replicate && frame % 600 == 0)
            ReplicateAll();
        if (Scenario)
            FlameScenario.Update(frame);
        if (frame == Warmup)
            Log("window open");
    }

    public static void EndFrame(long sessionTicks)
    {
        if (done || frame < 0 || !Measuring)
            return;
        interval.SessionTicks += sessionTicks;
        interval.Frames++;
        if ((frame - Warmup + 1) % 600 == 0)
            Flush();
        if (frame + 1 >= Warmup + Frames)
            Finish();
    }

    public static int Frame => frame;

    private static void Count()
    {
        thrusters = flames = 0;
        foreach (var grid in MyEntities.GetEntities().OfType<MyCubeGrid>())
        {
            foreach (var thrust in grid.GetFatBlocks<MyThrust>())
            {
                thrusters++;
                foreach (var flame in thrust.Flames)
                    if (flame.HasDamage)
                        flames++;
            }
        }
    }

    // What a connected player does to the grids in its sync range: the thrusters' timers go
    // back to the 100 frame interval (MyTieredUpdateSystem.ReplicationStarted)
    private static void ReplicateAll()
    {
        var count = 0;
        foreach (var grid in MyEntities.GetEntities().OfType<MyCubeGrid>())
        {
            if (grid.PlayerPresenceTier == MyUpdateTiersPlayerPresence.Normal)
                continue;
            grid.ReplicationStarted?.Invoke();
            count++;
        }
        if (count > 0)
            Log($"replicate: {count} grids back to the normal tier");
    }

    // How many distinct (frame, grid) pairs the damage calls come in: the most a per-grid
    // answer could be shared within a frame
    private static readonly HashSet<(int, long)> GridFrames = new();

    public static void CountGridFrame(MyThrust thrust)
    {
        if (Measuring)
            GridFrames.Add((frame, thrust.CubeGrid.EntityId));
    }

    public static void AddDamageTicks(long ticks)
    {
        if (Measuring)
        {
            interval.DamageTicks += ticks;
            interval.Calls++;
        }
    }

    // Before the cast: the prediction of the fix and the shadow query
    public static (bool predicted, bool damaging) BeforeCast(
        MyThrust thrust,
        LineD line,
        MyThrustFlameAnimator.FlameInfo flame
    )
    {
        if (!Measuring || !Verify)
            return (false, false);
        var predicted = NothingToDamage != null && NothingToDamage(thrust, flame, line);
        var radius = flame.Radius * thrust.BlockDefinition.FlameDamageLengthScale;
        HkShape shape =
            line.Length == 0.0
                ? new HkSphereShape(radius)
                : new HkCapsuleShape(Vector3.Zero, line.To - line.From, radius);
        Shadow.Clear();
        MyPhysics.GetPenetrationsShape(shape, ref line.From, ref Quaternion.Identity, Shadow, 15);
        shape.RemoveReference();
        var damaging = WouldDamage(thrust, flame, line, Shadow);
        return (predicted, damaging);
    }

    // After the cast: the list the game will deal damage from, empty if the fix skipped it
    public static void AfterCast(
        MyThrust thrust,
        List<HkBodyCollision> collisions,
        (bool predicted, bool damaging) before,
        long castTicks,
        bool skipped
    )
    {
        if (!Measuring)
            return;
        var c = interval;
        c.Casts++;
        c.CastTicks += castTicks;
        if (skipped)
            c.Skipped++;
        if (collisions.Count > 0)
        {
            c.Hits++;
            var foreign = collisions.FirstOrDefault(h => !IsOwn(thrust, h));
            if (foreign.Body != null)
            {
                c.Foreign++;
                var type = foreign.GetCollisionEntity()?.GetType().Name ?? "null";
                ForeignTypes[type] = ForeignTypes.GetValueOrDefault(type) + 1;
            }
        }
        if (!skipped)
            TraceHits(thrust, collisions);
        if (!Verify)
            return;
        if (before.damaging)
            c.Damaging++;
        if (before.predicted)
            c.Predicted++;
        if (skipped || before.predicted)
        {
            c.Checked++;
            if (before.damaging)
            {
                c.Violations++;
                if (c.Violations <= 20)
                    Log(
                        $"VIOLATION frame {frame}: thruster {thrust.EntityId} on {thrust.CubeGrid.DisplayName} skipped a flame that damages: "
                            + string.Join(
                                ", ",
                                Shadow.Select(h => h.GetCollisionEntity()?.GetType().Name)
                            )
                    );
            }
        }
    }

    // Every entity a flame's query found that the game could damage, other than the flame's own
    // grid: other grids and destroyable entities (characters, floating objects, ...). The same
    // with and without the fix. Safe zones, voxels and debris take no flame damage.
    private static readonly HashSet<long> TracedIds = new();

    private static void TraceHits(MyThrust thrust, List<HkBodyCollision> collisions)
    {
        TracedIds.Clear();
        foreach (var hit in collisions)
        {
            var entity = hit.GetCollisionEntity() as MyEntity;
            if (entity == null || IsOwn(thrust, hit))
                continue;
            if (!(entity is MyCharacter))
                entity = entity.GetTopMostParent();
            if (!(entity is MyCubeGrid || entity is IMyDestroyableObject))
                continue;
            if (TracedIds.Add(entity.EntityId))
                HitLines.Add(
                    $"{frame}\t{thrust.EntityId}\t{entity.GetType().Name} {entity.EntityId}"
                );
        }
    }

    private static bool IsOwn(MyThrust thrust, HkBodyCollision hit)
    {
        var entity = hit.GetCollisionEntity();
        return entity != null
            && !(entity is MyCharacter)
            && entity.GetTopMostParent() == thrust.CubeGrid;
    }

    // ThrustDamageDealDamage without dealing the damage: true if it would damage anything
    private static bool WouldDamage(
        MyThrust thrust,
        MyThrustFlameAnimator.FlameInfo flame,
        LineD line,
        List<HkBodyCollision> collisions
    )
    {
        shapeSet.Clear();
        foreach (var hit in collisions)
            if (hit.GetCollisionEntity() is MyCubeGrid grid)
                shapeSet.Add(
                    grid.Physics.RigidBody.GetShape().GetContainer().GetShape(hit.ShapeKey)
                );
        foreach (var hit in collisions)
        {
            var entity = hit.GetCollisionEntity();
            if (entity == null || entity.Equals(thrust))
                continue;
            if (!(entity is MyCharacter))
                entity = entity.GetTopMostParent();
            if (entity is IMyDestroyableObject)
                return true;
            if (
                entity is MyCubeGrid grid
                && grid.BlocksDestructionEnabled
                && !grid.IsPreview
                && DamagesBlocks(thrust, flame, line, grid)
            )
                return true;
        }
        return false;
    }

    // MyThrust.DamageGrid without the damage
    private static bool DamagesBlocks(
        MyThrust thrust,
        MyThrustFlameAnimator.FlameInfo flame,
        LineD line,
        MyCubeGrid grid
    )
    {
        var radius = flame.Radius * thrust.BlockDefinition.FlameDamageLengthScale;
        var half = new Vector3(radius, radius, line.Length * 0.5);
        var transform = thrust.WorldMatrix;
        transform.Translation = (line.To - line.From) * 0.5 + line.From;
        var box = new BoundingBoxD(-half, half);
        Blocks.Clear();
        grid.GetBlocksIntersectingOBB(in box, in transform, Blocks);
        foreach (var block in Blocks)
        {
            if (
                block == null
                || block == thrust.SlimBlock
                || (
                    thrust.CubeGrid.GridSizeEnum != MyCubeSize.Large
                    && !(block.BlockDefinition.DeformationRatio > 0.25)
                )
            )
                continue;
            var shapes = block.CubeGrid.GetShapesFromPosition(block.Min);
            if (shapes != null && shapes.Any(shapeSet.Contains))
                return true;
        }
        return false;
    }

    public static void Damaged(object target, float damage, MyStringHash type, long attacker)
    {
        if (!Measuring || type != MyDamageType.Thruster)
            return;
        var name = target switch
        {
            MySlimBlock block => $"block {block.CubeGrid.EntityId}/{block.Position}",
            MyEntity entity => $"{entity.GetType().Name} {entity.EntityId}",
            _ => target?.GetType().Name ?? "null",
        };
        DamageLines.Add($"{frame}\t{name}\t{damage:F3}\t{attacker}");
    }

    private static void Flush()
    {
        var c = interval;
        interval = new Counters();
        Window.Add(c);
        var stats = Path.Combine(Dir, "stats.tsv");
        if (!File.Exists(stats))
            File.WriteAllText(
                stats,
                "frame\tcalls\tcasts\thits\tforeign\tdamaging\tskipped\tpredicted\tchecked\tviolations\tsession_ms\tdamage_ms\tcast_ms\n"
            );
        double PerFrame(long ticks) => c.Frames == 0 ? 0 : ticks * TickMs / c.Frames;
        File.AppendAllText(
            stats,
            $"{frame}\t{c.Calls}\t{c.Casts}\t{c.Hits}\t{c.Foreign}\t{c.Damaging}\t{c.Skipped}\t{c.Predicted}\t{c.Checked}\t{c.Violations}\t"
                + $"{PerFrame(c.SessionTicks):F3}\t{PerFrame(c.DamageTicks):F3}\t{PerFrame(c.CastTicks):F3}\n"
        );
        File.AppendAllLines(Path.Combine(Dir, "damage.tsv"), DamageLines);
        DamageLines.Clear();
        File.AppendAllLines(Path.Combine(Dir, "hits.tsv"), HitLines);
        HitLines.Clear();
    }

    private static void Finish()
    {
        if (interval.Frames > 0)
            Flush();
        done = true;
        var w = Window;
        double PerFrame(long ticks) => w.Frames == 0 ? 0 : ticks * TickMs / w.Frames;
        Log(
            $"SUMMARY frames={w.Frames} thrusters={thrusters} flames={flames} calls={w.Calls} grid_frames={GridFrames.Count} casts={w.Casts} hits={w.Hits} foreign={w.Foreign} "
                + $"damaging={w.Damaging} skipped={w.Skipped} predicted={w.Predicted} checked={w.Checked} violations={w.Violations} "
                + $"session_ms={PerFrame(w.SessionTicks):F3} damage_ms={PerFrame(w.DamageTicks):F3} cast_ms={PerFrame(w.CastTicks):F3}"
        );
        Log(
            "foreign hits by type: "
                + string.Join(
                    ", ",
                    ForeignTypes.OrderByDescending(p => p.Value).Select(p => $"{p.Key} {p.Value}")
                )
        );
        Log("DONE");
    }
}

[HarmonyPatch(typeof(MySession), nameof(MySession.Update))]
public static class SessionUpdatePatch
{
    public static void Prefix(out long __state)
    {
        Probe.BeginFrame();
        __state = Stopwatch.GetTimestamp();
    }

    public static void Postfix(long __state) => Probe.EndFrame(Stopwatch.GetTimestamp() - __state);
}

[HarmonyPatch(typeof(MyThrust), "ThrustDamageAsync")]
public static class ThrustDamageAsyncPatch
{
    [HarmonyPriority(Priority.First)]
    public static bool Prefix(MyThrust __instance, out long __state)
    {
        Probe.CountGridFrame(__instance);
        __state = Stopwatch.GetTimestamp();
        return !Probe.Disable;
    }

    [HarmonyPriority(Priority.Last)]
    public static void Postfix(long __state) =>
        Probe.AddDamageTicks(Stopwatch.GetTimestamp() - __state);
}

[HarmonyPatch(typeof(MyThrust), "ThrustDamageShapeCast")]
public static class ThrustDamageShapeCastPatch
{
    // Before Performance's prefix, after it on the way out
    [HarmonyPriority(Priority.First)]
    public static void Prefix(
        MyThrust __instance,
        LineD damageLine,
        MyThrustFlameAnimator.FlameInfo flameInfo,
        out ((bool predicted, bool damaging) before, long start) __state
    ) => __state = (Probe.BeforeCast(__instance, damageLine, flameInfo), Stopwatch.GetTimestamp());

    // A skipped cast leaves the list empty and creates no shape: the fix counts skips itself,
    // so the probe asks the same question it answered
    [HarmonyPriority(Priority.Last)]
    public static void Postfix(
        MyThrust __instance,
        LineD damageLine,
        MyThrustFlameAnimator.FlameInfo flameInfo,
        List<HkBodyCollision> outFlameCollisionsList,
        ((bool predicted, bool damaging) before, long start) __state,
        bool __runOriginal
    ) =>
        Probe.AfterCast(
            __instance,
            outFlameCollisionsList,
            __state.before,
            Stopwatch.GetTimestamp() - __state.start,
            !__runOriginal
        );
}

// Every damage dealt with the Thruster damage type, before the target applies it
[HarmonyPatch(typeof(MyDamageSystem), nameof(MyDamageSystem.RaiseBeforeDamageApplied))]
public static class DamagePatch
{
    public static void Prefix(object target, ref MyDamageInformation info) =>
        Probe.Damaged(target, info.Amount, info.Type, info.AttackerId);
}

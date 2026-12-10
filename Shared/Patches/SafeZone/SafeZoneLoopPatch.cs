using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Weapons;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage;
using VRage.Collections;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRageMath;

namespace Shared.Patches
{
    // Every tick, on the server, each enabled safe zone walks the ids of the entities it contains,
    // looks each one up in the entity registry, and pushes out, destroys or closes the ones that
    // are dynamic and not safe. With hundreds of grids parked in a zone the lookups (a thread
    // static and a dictionary probe per id) and the locked hash set walk cost 0.06 ms per tick
    // for 600 grids, although almost every entity is safe (SE-2600).
    //
    // The patch replaces that loop. Each zone keeps its contained ids and the entities they
    // resolved to in two arrays, rebuilt only when the zone's id set changes (its HashSet
    // version or count, see HashSetVersion). An entity is looked up again when it is closed or
    // its id changed, or when its id did not resolve the last time, which is when vanilla's
    // lookup would give a different answer. The physics, IsSafe and action code is vanilla's,
    // in vanilla's order, so the same ammo, meteors and grids are destroyed, closed and pushed
    // on the same tick.
    [HarmonyPatch(typeof(MySafeZone))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    public static class SafeZoneLoopPatch
    {
        private static IPluginConfig Config => Common.Config;

        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(SafeZoneLoopPatch),
            () => Config.Enabled && Config.FixSafeZoneLoop
        );

        private static bool Prepare() => Optional.Prepare();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Update() => Optional.Update();

        // VRage.Library is not publicized
        private static readonly AccessTools.FieldRef<
            MyConcurrentHashSet<long>,
            HashSet<long>
        > InnerSet = AccessTools.FieldRefAccess<MyConcurrentHashSet<long>, HashSet<long>>("m_set");

        private sealed class State
        {
            public HashSet<long> Set;
            public int Version;
            public long[] Ids = Array.Empty<long>();
            public MyEntity[] Entities = Array.Empty<MyEntity>();
            public int Count;
        }

        private static readonly ConditionalWeakTable<MySafeZone, State> States =
            new ConditionalWeakTable<MySafeZone, State>();

        // Jumps from the start of the foreach over m_containedEntities to Loop. The rest of the
        // method (animation, the empty zone check on dedicated servers, the Enabled check) runs
        // as before, and the old loop stays in the body as unreachable code.
        [HarmonyTranspiler]
        [HarmonyPatch(nameof(MySafeZone.UpdateBeforeSimulation))]
        [EnsureCode("b975cd9d")]
        private static IEnumerable<CodeInstruction> UpdateBeforeSimulationTranspiler(
            IEnumerable<CodeInstruction> instructions
        )
        {
            var code = new List<CodeInstruction>(instructions);
            var contained = AccessTools.Field(typeof(MySafeZone), "m_containedEntities");
            var getEnumerator = AccessTools.Method(
                typeof(MyConcurrentHashSet<long>),
                nameof(MyConcurrentHashSet<long>.GetEnumerator)
            );
            var loop = AccessTools.DeclaredMethod(typeof(SafeZoneLoopPatch), nameof(Loop));

            for (var i = 1; i + 1 < code.Count; i++)
            {
                if (
                    code[i - 1].opcode != OpCodes.Ldarg_0
                    || !code[i].LoadsField(contained)
                    || !code[i + 1].Calls(getEnumerator)
                )
                    continue;

                var start = code[i - 1];
                var jump = new[]
                {
                    new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(start),
                    new CodeInstruction(OpCodes.Call, loop),
                    new CodeInstruction(OpCodes.Ret),
                };
                code.InsertRange(i - 1, jump);
                return code;
            }

            throw new Exception(
                "SafeZoneLoopPatch: the foreach over m_containedEntities was not found in MySafeZone.UpdateBeforeSimulation"
            );
        }

        // Called by the patched UpdateBeforeSimulation where vanilla's foreach starts: on the
        // server, with the zone enabled
        public static void Loop(MySafeZone zone) => Run(zone, null);

        // The entities the loop would act on now, without acting. For the regression probe.
        public static void CollectTargets(MySafeZone zone, List<MyEntity> targets)
        {
            if (zone.Enabled)
                Run(zone, targets);
        }

        private static void Run(MySafeZone zone, List<MyEntity> collect)
        {
            var state = States.GetValue(zone, _ => new State());
            var set = zone.m_containedEntities;
            var inner = InnerSet(set);
            if (
                !ReferenceEquals(state.Set, inner)
                || HashSetVersion<long>.Changed(inner, state.Version, state.Count)
            )
                Rebuild(state, set, inner);

            var ids = state.Ids;
            var entities = state.Entities;
            var count = state.Count;
            for (var i = 0; i < count; i++)
            {
                // Vanilla: MyEntities.TryGetEntityById(id, out entity), which fails for an
                // entity whose top-most parent is closed. An entity leaves the registry only
                // by closing or by changing its id, so the cached one is still what the lookup
                // would return unless one of those happened.
                var id = ids[i];
                var entity = entities[i];
                if (entity == null || entity.EntityId != id || entity.GetTopMostParent().Closed)
                {
                    if (!MyEntities.TryGetEntityById(id, out entity))
                    {
                        entities[i] = null;
                        continue;
                    }
                    entities[i] = entity;
                }

                MyDebug.AssertRelease(entity.Physics != null);
                if (
                    (
                        entity.Physics != null
                        && (entity.Physics.IsKinematic || entity.Physics.IsStatic)
                    ) || zone.IsSafe(entity)
                )
                    continue;

                if (collect != null)
                {
                    collect.Add(entity);
                    continue;
                }

                Act(zone, entity);
            }
        }

        // Vanilla's action on a dynamic entity that is not safe
        private static void Act(MySafeZone zone, MyEntity entity)
        {
            if (entity is MyAmmoBase ammo)
            {
                ammo.MarkForDestroy();
            }
            else if (entity is MyMeteor meteor)
            {
                MyDebug.AssertRelease(meteor.GameLogic != null);
                meteor.GameLogic.MarkForClose();
            }
            else
            {
                MyDebug.AssertRelease(entity.PositionComp != null);
                MyDebug.AssertRelease(zone.PositionComp != null);
                var direction = entity.PositionComp.GetPosition() - zone.PositionComp.GetPosition();
                if (direction.LengthSquared() > 0.10000000149011612)
                    direction.Normalize();
                else
                    direction = Vector3.Up;
                Vector3 force = direction * entity.Physics.Mass * 1000.0;
                MyDebug.AssertRelease(entity.Physics != null);
                entity.Physics.AddForce(MyPhysicsForceType.APPLY_WORLD_FORCE, force, null, null);
            }

            if (entity is MyCubeGrid grid && !grid.ForceLockMotors)
                zone.ForceLockGridMotors(grid, locked: true);
        }

        private static void Rebuild(State state, MyConcurrentHashSet<long> set, HashSet<long> inner)
        {
            // The enumerator holds the set's lock, so the version and the ids match
            using (var e = set.GetEnumerator())
            {
                var version = HashSetVersion<long>.Of(inner);
                var count = inner.Count;

                // Keep the entities already resolved, so a few ids entering or leaving do not
                // make the zone look all of them up again
                var known = new Dictionary<long, MyEntity>(state.Count);
                for (var i = 0; i < state.Count; i++)
                    if (state.Entities[i] != null)
                        known[state.Ids[i]] = state.Entities[i];

                var ids = state.Ids.Length >= count ? state.Ids : new long[count];
                var entities =
                    state.Entities.Length >= count ? state.Entities : new MyEntity[count];
                Array.Clear(entities, 0, entities.Length);

                var n = 0;
                while (e.MoveNext())
                {
                    var id = e.Current;
                    ids[n] = id;
                    entities[n] = known.TryGetValue(id, out var entity) ? entity : null;
                    n++;
                }

                state.Set = inner;
                state.Version = version;
                state.Ids = ids;
                state.Entities = entities;
                state.Count = n;
            }
        }
    }
}

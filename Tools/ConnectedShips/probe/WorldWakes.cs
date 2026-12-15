using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using HarmonyLib;
using Havok;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Physics;
using Sandbox.Engine.Voxels;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using VRage.Game;
using VRage.Voxels;
using VRageMath;
using VRageMath.Spatial;

[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("VRage.Math")]

namespace DockProbe;

public partial class Probe
{
    // Any terrain edit invalidates all older worlds. A sleeping grid can lose its
    // support without changing bounds or membership. Let the next reorder rebuild it.
    private static readonly ConditionalWeakTable<MyClusterTree.MyCluster, object> clean = new();

    private static void Remember(MyClusterTree.MyCluster __result) =>
        clean.Add(__result, new object());

    private static readonly bool Retention =
        Environment.GetEnvironmentVariable("CS_KEEP_WORLDS") == "1";
    private static readonly bool Detail =
        Environment.GetEnvironmentVariable("CS_WAKE_DETAIL") == "1";
    private static readonly ConcurrentQueue<BoundingBoxD> planetEdits = new();
    private static readonly ConcurrentDictionary<long, byte> touching = new();
    private static readonly List<MyCubeGrid> sleeping = new();

    private static void Edited(
        MyVoxelBase __instance,
        Vector3I voxelRangeMin,
        Vector3I voxelRangeMax,
        MyStorageDataTypeFlags changedData
    )
    {
        clean.Clear();
        if (
            !Detail
            || __instance is not MyPlanet planet
            || (changedData & MyStorageDataTypeFlags.Content) == 0
        )
            return;

        // MyVoxelPhysicsBody.InvalidateRange pads by -2/+1 voxels. Round out to
        // whole 16 m LOD1 cells to cover both 8 and 16 m collision meshes.
        var min = ((voxelRangeMin - 2) >> 4) << 4;
        var max = (((voxelRangeMax + 1) >> 4) + 1) << 4;
        var corner = planet.PositionLeftBottomCorner;
        planetEdits.Enqueue(new BoundingBoxD(corner + (Vector3D)min, corner + (Vector3D)max));
    }

    private static void TraceIslands()
    {
        // Snapshot each grid while the old islands still exist. Island handles
        // cannot be used to identify a group across a world change.
        var cells = new List<BoundingBoxD>();
        while (planetEdits.TryDequeue(out var cell))
        {
            cells.Add(cell);
            trace.AppendLine($"{frame} edit cells={cell}");
        }
        sleeping.Clear();
        var groups = MyEntities
            .GetEntities()
            .OfType<MyCubeGrid>()
            .Where(g => !g.IsStatic && g.Physics?.RigidBody != null)
            .GroupBy(g => g.Physics.RigidBody.GetSimulationIsland());
        foreach (var group in groups)
        {
            if (!group.Key.IsValid)
                continue;
            int awake = 0,
                callbacks = 0;
            double distance = double.PositiveInfinity;
            foreach (var grid in group)
            {
                if (grid.Physics.IsActive)
                    awake++;
                else
                    sleeping.Add(grid);
                if (touching.ContainsKey(grid.EntityId))
                    callbacks++;
                var bounds = grid.PositionComp.WorldAABB;
                foreach (var cell in cells)
                    distance = Math.Min(distance, cell.Distance(ref bounds));
            }
            trace.AppendLine(
                $"{frame} island awake={awake} contacted={callbacks} nearest={F(distance)} grids={string.Join(",", group.Select(g => g.EntityId))}"
            );
        }
    }

    private static StringBuilder trace;
    private static int frame,
        contacts;
    private static readonly Dictionary<object, int> batch = new();
    private static readonly Stopwatch stepTimer = new Stopwatch();
    private static readonly Harmony wakeHooks = new Harmony("DockProbe.WorldWakes");

    private IEnumerator WorldWakes(int frames, int interval, Vector3D? approach = null)
    {
        void Hook(Type type, string method, string prefix, string postfix) =>
            wakeHooks.Patch(
                AccessTools.Method(type, method),
                prefix == null ? null : new HarmonyMethod(typeof(Probe), prefix),
                postfix == null ? null : new HarmonyMethod(typeof(Probe), postfix)
            );

        trace = reply;
        frame = 0;
        try
        {
            if (Retention)
                wakeHooks.Patch(
                    AccessTools.Method(typeof(MyClusterTree), "ReorderClusters"),
                    transpiler: new HarmonyMethod(typeof(Probe), nameof(KeepWorlds))
                );
            Hook(typeof(MyClusterTree), "ReorderClusters", nameof(Reordering), nameof(Reordered));
            Hook(typeof(MyClusterTree), "CreateCluster", null, nameof(Created));
            Hook(typeof(MyPhysicsBody), "ActivateBatch", nameof(Activating), null);
            Hook(typeof(MyPhysics), "OnFinishBatch", null, nameof(Finished));
            Hook(typeof(MyGridPhysics), "RigidBody_ContactPointCallback", nameof(Contact), null);
            Hook(typeof(MyPhysics), "StepWorldsInternal", nameof(BeginStep), nameof(EndStep));
            for (int i = 0; i < frames; i++)
            {
                if (approach.HasValue && i == 300)
                {
                    var pos = approach.Value;
                    trace.AppendLine($"{frame} approach position={pos}");
                    Spawn("Arrival", false, 5, 0, 0, false, pos);
                    Kick("Arrival", new Vector3D(-95, 0, 0), Vector3D.Zero);
                    trace.AppendLine($"{frame} arrival entity={Named("Arrival").EntityId}");
                }
                if (approach.HasValue && i > 300 && (i % 60 == 0 || i == frames - 1))
                {
                    var arrival = Named("Arrival");
                    var current = MyPhysics
                        .Clusters.GetClusters()
                        .First(c =>
                            c.Objects.Any(id =>
                                MyPhysics.Clusters.m_objectsData[id].EntityId == arrival.EntityId
                            )
                        );
                    trace.AppendLine(
                        $"{frame} motion world={current.ClusterId} objects={current.Objects.Count} x={F(arrival.PositionComp.GetPosition().X)}"
                    );
                }
                if (interval > 0 && i > 0 && i % interval == 0)
                {
                    var tree = MyPhysics.Clusters;
                    var largest = tree.GetClusters()
                        .OrderByDescending(c => c.Objects.Count)
                        .First();
                    var body = largest
                        .Objects.Select(id => tree.m_objectsData[id])
                        .First(o =>
                            o.ActivationHandler is MyPhysicsBody b && b.Entity is MyCubeGrid
                        );
                    trace.AppendLine($"{frame} request {body.EntityId}");
                    tree.ReorderClusters(body.AABB, body.Id);
                }
                yield return 1;
            }
        }
        finally
        {
            wakeHooks.UnpatchAll(wakeHooks.Id);
            batch.Clear();
            touching.Clear();
            sleeping.Clear();
            trace = null;
        }
    }

    private static int Awake() =>
        MyEntities
            .GetEntities()
            .OfType<MyCubeGrid>()
            .Count(g => !g.IsStatic && g.Physics?.IsActive == true);

    private static void Reordering(MyClusterTree __instance, ulong objectId)
    {
        __instance.m_objectsData.TryGetValue(objectId, out var item);
        batch.Clear();
        if (Detail)
            TraceIslands();
        // EnsureClusterSpace reorders a temporary object. Match its swept bounds
        // against the same calculation in MyPhysics before calling it a grid.
        var candidates =
            item != null && item.ActivationHandler == null
                ? string.Join(
                    ",",
                    MyEntities
                        .GetEntities()
                        .OfType<MyCubeGrid>()
                        .Where(g =>
                            g.Physics != null
                            && MyClusterTree.AdjustAABBByVelocity(
                                g.PositionComp.WorldAABB,
                                g.Physics.LinearVelocity
                            ) == item.AABB
                        )
                        .Select(g => g.EntityId)
                )
                : "";
        var caller = new StackTrace().GetFrames().Skip(2).Take(4).Select(f => f.GetMethod().Name);
        trace.AppendLine(
            $"{frame} reorder object={objectId} entity={item?.EntityId} type={(item?.ActivationHandler as MyPhysicsBody)?.Entity?.GetType().Name} candidates={candidates} via={string.Join("/", caller)} awake={Awake()}"
        );
    }

    private static void Reordered()
    {
        if (Detail)
        {
            var woken = sleeping.Where(g => g.Physics?.IsActive == true).Select(g => g.EntityId);
            trace.AppendLine($"{frame} woken grids={string.Join(",", woken)}");
        }
        trace.AppendLine($"{frame} done awake={Awake()}");
        batch.Clear();
    }

    private static void Created(MyClusterTree.MyCluster __result) =>
        trace.AppendLine($"{frame} create world={__result.ClusterId} bounds={__result.AABB}");

    private static void Activating(MyPhysicsBody __instance, object world)
    {
        if (__instance.Entity is MyCubeGrid)
        {
            batch.TryGetValue(world, out var grids);
            batch[world] = grids + 1;
        }
    }

    private static int TraceWorldId(object world)
    {
        var cluster = MyPhysics
            .Clusters.GetClusters()
            .FirstOrDefault(c => ReferenceEquals(c.UserData, world));
        return cluster?.ClusterId ?? -1;
    }

    private static void Finished(object world)
    {
        if (batch.Remove(world, out var grids))
            trace.AppendLine(
                $"{frame} finish world={TraceWorldId(world)} grids={grids} awake={Awake()}"
            );
    }

    private static void Contact(MyGridPhysics __instance)
    {
        Interlocked.Increment(ref contacts);
        if (Detail && __instance.Entity != null)
            touching.TryAdd(__instance.Entity.EntityId, 0);
    }

    private static void BeginStep()
    {
        contacts = 0;
        if (Detail)
            touching.Clear();
        stepTimer.Restart();
    }

    private static void EndStep()
    {
        stepTimer.Stop();
        if (Detail && sleeping.Count > 0)
        {
            var contacted = sleeping
                .Where(g => touching.ContainsKey(g.EntityId))
                .Select(g => g.EntityId);
            trace.AppendLine($"{frame} contactedAfter grids={string.Join(",", contacted)}");
            sleeping.Clear();
        }
        var counts = new Dictionary<HkSimulationIslandRef, int>();
        foreach (var grid in MyEntities.GetEntities().OfType<MyCubeGrid>())
        {
            var body = grid.Physics?.RigidBody;
            if (body == null || grid.IsStatic || !body.IsActive)
                continue;
            var island = body.GetSimulationIsland();
            if (island.IsValid)
            {
                counts.TryGetValue(island, out var count);
                counts[island] = count + 1;
            }
        }
        trace.AppendLine(
            FormattableString.Invariant(
                $"{frame} step ms={stepTimer.Elapsed.TotalMilliseconds:F4} callbacks={contacts} awake={counts.Values.Sum()} islands={string.Join(",", counts.Values.OrderByDescending(x => x))}"
            )
        );
        frame++;
    }

    private static IEnumerable<CodeInstruction> KeepWorlds(
        IEnumerable<CodeInstruction> instructions,
        MethodBase __originalMethod
    )
    {
        var index = __originalMethod
            .GetMethodBody()
            .LocalVariables.Single(v =>
                v.LocalType == typeof(List<MyClusterTree.MyClusterDescription>)
            )
            .LocalIndex;
        var il = instructions.ToList();
        // Stock ReorderClusters now has the complete split plan. Intervene before it
        // collects the old and new worlds for batch removal and activation.
        var i = il.FindIndex(op =>
            op.opcode == OpCodes.Newobj
            && op.operand is ConstructorInfo ctor
            && ctor.DeclaringType == typeof(HashSet<MyClusterTree.MyCluster>)
        );
        if (i < 0)
            throw new InvalidOperationException("ReorderClusters batch setup not found");
        il.Insert(i, new CodeInstruction(OpCodes.Ldloc, index).MoveLabelsFrom(il[i]));
        il.Insert(
            i + 1,
            new CodeInstruction(
                OpCodes.Call,
                AccessTools.Method(typeof(Probe), nameof(KeepUnchanged))
            )
        );
        return il;
    }

    private static void KeepUnchanged(List<MyClusterTree.MyClusterDescription> plans)
    {
        for (int i = plans.Count - 1; i >= 0; i--)
        {
            var plan = plans[i];
            // Static bodies have a separate teardown list. Leave every plan involving them alone.
            if (plan.DynamicObjects.Count == 0)
                continue;
            var old = plan.DynamicObjects[0].Cluster;
            if (old == null)
            {
                trace.AppendLine($"{frame} rebuild new=true");
                continue;
            }
            bool bounds = old.AABB == plan.AABB;
            bool members =
                old.Objects.Count == plan.DynamicObjects.Count
                && plan.DynamicObjects.All(o => o.Cluster == old && old.Objects.Contains(o.Id));
            bool terrain = !clean.TryGetValue(old, out _);
            if (plan.StaticObjects.Count != 0 || !bounds || !members || terrain)
            {
                trace.AppendLine(
                    $"{frame} rebuild world={old.ClusterId} static={plan.StaticObjects.Count} boundsMatch={bounds} membersMatch={members} terrain={terrain}"
                );
                continue;
            }
            trace.AppendLine($"{frame} kept world={old.ClusterId} objects={old.Objects.Count}");
            plans.RemoveAt(i);
        }
    }

    private IEnumerator WorldCheck()
    {
        if (TraceWorldId(new object()) != -1)
            throw new Exception("Expected world=-1 for a batch outside the cluster tree");
        var target = Named("Target");
        var before = target.PositionComp.GetPosition();
        var ship = Named("Ship");
        var rotor = Named("Rotor").GetFatBlocks().OfType<MyMotorStator>().Single();
        bool docked = Connectors(ship).Any(c => c.Connected);
        bool linked = rotor.TopGrid != null;
        for (int i = 0; target.Physics.IsActive && i < 90; i++)
            yield return 1;
        bool asleep = !target.Physics.IsActive;
        var start = ship.PositionComp.GetPosition();
        Fly("Ship", true);
        for (int tick = 0; tick < 30; tick++)
        {
            Input("Ship", new Vector3D(0, 0, -1), Vector3D.Zero);
            yield return 1;
        }
        bool control =
            ship.GridSystems.ControlSystem.GetShipController()?.ControllableEntity is MyCockpit;
        bool thrust =
            ship.Physics.IsActive
            && Vector3D.Distance(ship.PositionComp.GetPosition(), start) > 0.01;
        Kick("Striker", new Vector3D(10, 0, 0), Vector3D.Zero);
        for (int i = 1; i <= 180; i++)
        {
            yield return 1;
            var striker = Named("Striker");
            if (target.Physics.IsActive)
            {
                yield return 12;
                Say(
                    $"docked={docked} linked={linked} asleep={asleep} control={control} thrust={thrust} displacement={F(Vector3D.Distance(ship.PositionComp.GetPosition(), start))} impact={i} moved={target.Physics.LinearVelocity.Length() > 0} ordered={striker.PositionComp.GetPosition().X < target.PositionComp.GetPosition().X} distance={Vector3D.Distance(before, target.PositionComp.GetPosition())}"
                );
                yield break;
            }
        }
        throw new Exception("Striker passed without waking target");
    }

    private IEnumerator TerrainCheck()
    {
        var maps = Sandbox.ModAPI.MyAPIGateway.Session.VoxelMaps;
        var moon = (MyPlanet)maps.SpawnPlanet("Moon", 19000, 770, new Vector3D(90000, 0, 0));
        yield return 30;
        var center = moon.PositionComp.WorldAABB.Center;
        var surface = moon.GetClosestSurfacePointGlobal(center + Vector3D.Up * 15000);
        var cube = Grid("Resting", false, surface + Vector3D.Up * 3);
        cube.CubeBlocks.Add(Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", 0, 0, 0));
        MyEntities.CreateFromObjectBuilderAndAdd(cube, false);
        yield return 120;
        var grid = Named("Resting");
        for (int i = 0; i < 2; i++)
        {
            for (int j = 0; j < 480 && grid.Physics.IsActive; j++)
                yield return 1;
            if (grid.Physics.IsActive)
                throw new Exception("Grid never settled");
            var run = WorldWakes(3, 2);
            while (run.MoveNext())
                yield return run.Current;
        }
        for (int j = 0; j < 180 && grid.Physics.IsActive; j++)
            yield return 1;
        if (grid.Physics.IsActive)
            throw new Exception("Grid still awake before terrain edit");
        var from = grid.PositionComp.GetPosition();
        var sphere = maps.GetSphereVoxelHand();
        sphere.Center = from;
        sphere.Radius = 6;
        MyVoxelGenerator.CutOutShape(moon, (MyShape)sphere);
        yield return 30;
        var beforeReorder = grid.Physics.IsActive;
        var edited = WorldWakes(3, 2);
        while (edited.MoveNext())
            yield return edited.Current;
        int wake = 0;
        while (!grid.Physics.IsActive && wake < 100)
        {
            yield return 1;
            wake++;
        }
        yield return 240;
        Say(
            $"awakeBeforeReorder={beforeReorder} wake={wake} gravity={F(grid.Physics.Gravity.Length())} changed={moon.ContentChanged} static={grid.IsStatic} from={from} drop={F(Vector3D.Dot(from - grid.PositionComp.GetPosition(), Vector3D.Up))}"
        );
    }
}

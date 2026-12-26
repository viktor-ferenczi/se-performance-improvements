using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.Game.ObjectBuilders.ComponentSystem;
using VRage.Groups;
using VRage.ObjectBuilders;
using VRageMath;

namespace JitProbe;

// Grid add hitches (SE-2835). Two parts, both off unless their environment variable is set.
//
// JIT_PROBE_PHASES=1 times the steps of adding a grid with Harmony prefix/finalizer pairs: the
// main-thread add (OnEntityInitialized, OnAddedToScene of the grid, its blocks and components,
// physics activation, render objects, the grid groups, the entity add event), the work the next
// ticks do because of it (UpdateOnceBeforeFrame, physics step) and the worker-thread init
// (MyCubeGrid.Init, the block adds, the physics shape). A timer counts only its outermost call on
// a thread, so recursion and base calls are not counted twice. phases.tsv gets one line per tick
// and timer with any time in it: game thread and other threads apart. Frame -1 is the world load.
//
// JIT_PROBE_CLONE=N adds copies of the N largest mechanical groups of the loaded world (by blocks)
// again, each JIT_PROBE_CLONE_REPEAT times (default 3), one every JIT_PROBE_SPAWN_EVERY seconds
// from JIT_PROBE_SPAWN_START seconds after the world is ready (as for the prefab arrivals), with
// new entity ids, far out in space or, with JIT_PROBE_SPAWN_NEAR_PLAYER=1, above the first
// player. JIT_PROBE_CLONE_PATH=parallel (default) adds through
// MyEntities.CreateFromObjectBuilderParallel, as a paste does; sync through
// MyEntities.CreateFromObjectBuilderAndAdd on the game thread, as scripts and some mods do.
// Each copy is closed half way to the next add, so every add meets the same world.
// The adds go into arrivals.tsv like the prefab arrivals; gridadd.py reads both files.
public static class Phases
{
    public static readonly bool Enabled =
        Environment.GetEnvironmentVariable("JIT_PROBE_PHASES") == "1";

    public static int GameThread = -1;

    private static readonly List<string> Names = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        MethodBase,
        int[]
    > Ids = new();
    private static long[] gameTicks = new long[0];
    private static int[] gameCalls = new int[0];
    private static long[] otherTicks = new long[0];
    private static int[] otherCalls = new int[0];

    [ThreadStatic]
    private static int[] depth;

    private static readonly StringBuilder Lines = new();

    // Timer name, then the methods it times. "Type.Method" is one method (every overload),
    // "Type.Method+" adds every override of it in the loaded game assemblies.
    private static readonly (string Name, string[] Methods)[] Timers =
    {
        (
            "add.OnEntityInitialized",
            new[] { "Sandbox.Game.Entities.MyEntities+InitEntityData.OnEntityInitialized" }
        ),
        ("add.MyEntities.Add", new[] { "Sandbox.Game.Entities.MyEntities.Add" }),
        ("add.OnAddedToScene", new[] { "VRage.Game.Entity.MyEntity.OnAddedToScene+" }),
        (
            "add.grid.OnAddedToScene.own",
            new[] { "Sandbox.Game.Entities.MyCubeGrid.OnAddedToScene" }
        ),
        (
            "add.blocks.OnAddedToScene",
            new[] { "Sandbox.Game.Entities.MyCubeBlock.OnAddedToScene+" }
        ),
        (
            "add.components.OnAddedToScene",
            new[] { "VRage.Game.Components.MyComponentContainer.OnAddedToScene" }
        ),
        (
            "add.render.AddRenderObjects",
            new[] { "VRage.Game.Components.MyRenderComponentBase.AddRenderObjects+" }
        ),
        (
            "add.physics.Activate",
            new[] { "VRage.Game.Components.MyPhysicsComponentBase.Activate+" }
        ),
        ("add.pruning", new[] { "VRage.Game.Entity.MyEntity.AddToGamePruningStructure" }),
        ("add.gridGroups.AddNode", new[] { "Sandbox.Game.Entities.MyCubeGridGroups.AddNode" }),
        (
            "add.physicalHierarchy.AddNode",
            new[] { "Sandbox.Engine.Physics.MyGridPhysicalHierarchy.AddNode" }
        ),
        ("add.RaiseEntityAdd", new[] { "Sandbox.Game.Entities.MyEntities.RaiseEntityAdd" }),
        // Performance's BackgroundGridInit (SE-2835): the game thread's wait for the grid builder
        ("add.initGate.Close", new[] { "Shared.Patches.Entities.InitGate.Close" }),
        (
            "tick.UpdateOnceBeforeFrame",
            new[] { "Sandbox.Game.Entities.MyEntities.UpdateOnceBeforeFrame" }
        ),
        ("tick.physics.StepWorlds", new[] { "Sandbox.Engine.Physics.MyPhysics.StepWorlds" }),
        (
            "init.CallInitEntity",
            new[] { "Sandbox.Game.Entities.MyEntities+InitEntityData.CallInitEntity" }
        ),
        ("init.grid.Init", new[] { "Sandbox.Game.Entities.MyCubeGrid.Init" }),
        ("init.grid.AddBlock", new[] { "Sandbox.Game.Entities.MyCubeGrid.AddBlock" }),
        ("init.grid.RebuildGrid", new[] { "Sandbox.Game.Entities.MyCubeGrid.RebuildGrid" }),
        (
            "init.CreateFromObjectBuilderNoinit",
            new[] { "Sandbox.Game.Entities.MyEntities.CreateFromObjectBuilderNoinit" }
        ),
    };

    private static Harmony harmony;
    private static readonly List<(int Id, string Spec)> Missing = new();

    public static void Patch(Harmony harmony)
    {
        if (!Enabled)
            return;
        Phases.harmony = harmony;
        var stopwatch = Stopwatch.StartNew();
        var assemblies = AppDomain
            .CurrentDomain.GetAssemblies()
            .Where(a =>
                a.GetName().Name
                    is "Sandbox.Game"
                        or "SpaceEngineers.Game"
                        or "VRage.Game"
                        or "Sandbox.Common"
                        or "SpaceEngineers.ObjectBuilders"
            )
            .ToArray();
        var types = assemblies.SelectMany(SafeTypes).ToArray();
        var prefix = new HarmonyMethod(typeof(Phases), nameof(Prefix));
        var finalizer = new HarmonyMethod(typeof(Phases), nameof(Finalizer));
        var patched = 0;
        foreach (var (name, methods) in Timers)
        {
            var id = Names.Count;
            Names.Add(name);
            foreach (var spec in methods)
            {
                var overrides = spec.EndsWith("+");
                var path = overrides ? spec.Substring(0, spec.Length - 1) : spec;
                var dot = path.LastIndexOf('.');
                var type = AccessTools.TypeByName(path.Substring(0, dot));
                var method = path.Substring(dot + 1);
                if (type == null)
                {
                    // A plugin loaded after the probe: tried again when the world is ready
                    Missing.Add((id, spec));
                    continue;
                }
                var targets = Declared(type, method).ToList();
                if (overrides)
                    targets.AddRange(
                        types
                            .Where(t => t != type && type.IsAssignableFrom(t))
                            .SelectMany(t => Declared(t, method))
                    );
                if (targets.Count == 0)
                    Probe.Log($"phases: no method for {spec}");
                foreach (var target in targets)
                {
                    if (target.IsAbstract)
                        continue;
                    if (Ids.TryGetValue(target, out var ids))
                    {
                        if (!ids.Contains(id))
                            Ids[target] = ids.Append(id).ToArray();
                        continue;
                    }
                    try
                    {
                        Ids[target] = new[] { id };
                        harmony.Patch(target, prefix: prefix, finalizer: finalizer);
                        patched++;
                    }
                    catch (Exception e)
                    {
                        Ids.TryRemove(target, out _);
                        Probe.Log(
                            $"phases: {target.DeclaringType}.{target.Name} not patched: {e.Message}"
                        );
                    }
                }
            }
        }
        gameTicks = new long[Names.Count];
        gameCalls = new int[Names.Count];
        otherTicks = new long[Names.Count];
        otherCalls = new int[Names.Count];
        Lines.Append("frame\tt_s\tthread\tphase\tms\tcalls\n");
        Probe.Log(
            $"phases: {patched} methods in {Names.Count} timers patched in {stopwatch.ElapsedMilliseconds} ms"
        );
    }

    private static IEnumerable<Type> SafeTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            return e.Types.Where(t => t != null);
        }
    }

    private static IEnumerable<MethodBase> Declared(Type type, string name) =>
        type.GetMethods(
                BindingFlags.Instance
                    | BindingFlags.Static
                    | BindingFlags.Public
                    | BindingFlags.NonPublic
                    | BindingFlags.DeclaredOnly
            )
            .Where(m =>
                m.Name == name && m.GetMethodBody() != null && !m.ContainsGenericParameters
            );

    // The start of every call is kept; a timer takes it when its depth returns to zero, which
    // is the end of its outermost call
    public static void Prefix(MethodBase __originalMethod, out long __state)
    {
        __state = Stopwatch.GetTimestamp();
        if (!Ids.TryGetValue(__originalMethod, out var ids))
            return;
        depth ??= new int[Names.Count];
        foreach (var id in ids)
            depth[id]++;
    }

    public static void Finalizer(MethodBase __originalMethod, long __state)
    {
        if (!Ids.TryGetValue(__originalMethod, out var ids) || depth == null)
            return;
        var game = Thread.CurrentThread.ManagedThreadId == GameThread;
        foreach (var id in ids)
        {
            if (--depth[id] != 0)
                continue;
            var elapsed = Stopwatch.GetTimestamp() - __state;
            if (game)
            {
                gameTicks[id] += elapsed;
                gameCalls[id]++;
            }
            else
            {
                Interlocked.Add(ref otherTicks[id], elapsed);
                Interlocked.Increment(ref otherCalls[id]);
            }
        }
    }

    private static void PatchMissing()
    {
        var prefix = new HarmonyMethod(typeof(Phases), nameof(Prefix));
        var finalizer = new HarmonyMethod(typeof(Phases), nameof(Finalizer));
        foreach (var (id, spec) in Missing)
        {
            var dot = spec.LastIndexOf('.');
            var type = AccessTools.TypeByName(spec.Substring(0, dot));
            var targets =
                type == null
                    ? new List<MethodBase>()
                    : Declared(type, spec.Substring(dot + 1)).ToList();
            if (targets.Count == 0)
                Probe.Log($"phases: no method for {spec}");
            foreach (var target in targets)
            {
                Ids[target] = new[] { id };
                harmony.Patch(target, prefix: prefix, finalizer: finalizer);
                Probe.Log($"phases: patched {spec} late");
            }
        }
        Missing.Clear();
    }

    // After each MySession.Update, and once for the load at world ready (frame -1)
    public static void EndTick(int frame, double t)
    {
        if (!Enabled || gameTicks.Length == 0)
            return;
        if (frame == -1)
            PatchMissing();
        var toMs = 1000.0 / Stopwatch.Frequency;
        for (var i = 0; i < Names.Count; i++)
        {
            if (gameCalls[i] != 0)
                Lines.Append(
                    FormattableString.Invariant(
                        $"{frame}\t{t:F3}\tgame\t{Names[i]}\t{gameTicks[i] * toMs:F3}\t{gameCalls[i]}\n"
                    )
                );
            var other = Interlocked.Exchange(ref otherTicks[i], 0);
            var calls = Interlocked.Exchange(ref otherCalls[i], 0);
            if (calls != 0)
                Lines.Append(
                    FormattableString.Invariant(
                        $"{frame}\t{t:F3}\tother\t{Names[i]}\t{other * toMs:F3}\t{calls}\n"
                    )
                );
            gameTicks[i] = 0;
            gameCalls[i] = 0;
        }
        if (Lines.Length > 1 << 16 || frame % 600 == 0)
            Flush();
    }

    public static void Flush()
    {
        if (Lines.Length == 0)
            return;
        Directory.CreateDirectory(Probe.Dir);
        File.AppendAllText(Path.Combine(Probe.Dir, "phases.tsv"), Lines.ToString());
        Lines.Clear();
    }
}

public static class Clones
{
    private static readonly int Count = int.TryParse(
        Environment.GetEnvironmentVariable("JIT_PROBE_CLONE"),
        out var count
    )
        ? count
        : 0;
    private static readonly int Repeat = int.TryParse(
        Environment.GetEnvironmentVariable("JIT_PROBE_CLONE_REPEAT"),
        out var repeat
    )
        ? repeat
        : 3;
    private static readonly bool Sync =
        Environment.GetEnvironmentVariable("JIT_PROBE_CLONE_PATH") == "sync";
    private static readonly double Start = Seconds("JIT_PROBE_SPAWN_START", 60);
    private static readonly double Every = Seconds("JIT_PROBE_SPAWN_EVERY", 20);
    private static readonly bool NearPlayer =
        Environment.GetEnvironmentVariable("JIT_PROBE_SPAWN_NEAR_PLAYER") == "1";

    private static List<(string Name, int Blocks, List<MyObjectBuilder_CubeGrid> Grids)> picks;
    private static double origin = double.NaN;
    private static Vector3D center;
    private static int next;
    private static readonly List<MyCubeGrid> Live = new();
    private static double closeAt = double.PositiveInfinity;

    private static double Seconds(string name, double fallback) =>
        double.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : fallback;

    public static void Update(int frame, double t)
    {
        if (Count <= 0)
            return;
        if (double.IsNaN(origin))
        {
            if (!NearPlayer)
                origin = 0;
            else if (!FindPlayer(t))
                return;
        }
        var since = t - origin;
        if (picks == null)
        {
            if (since < Start - 15)
                return;
            Pick();
        }
        if (since >= closeAt)
        {
            closeAt = double.PositiveInfinity;
            foreach (var grid in Live)
                if (!grid.Closed)
                    grid.Close();
            Live.Clear();
        }
        var total = picks.Count * Repeat;
        if (next >= total || since < Start + next * Every)
            return;

        // Round robin over the picks, so repeats of one grid are apart
        var index = next++;
        var (name, blocks, builders) = picks[index % picks.Count];
        var position = NearPlayer ? center : new Vector3D(150000 + 5000 * index, 150000, 150000);
        var spawnFrame = frame;
        var path = Sync ? "clone-sync" : "clone";
        var grids = builders.Select(b => (MyObjectBuilder_EntityBase)b.Clone()).ToList();
        MyEntities.RemapObjectBuilderCollection(grids);
        // Pirate bases carry a trigger that despawns the copy right away,
        // which would put its removal into the add frames
        foreach (var grid in grids)
            grid.ComponentContainer?.Components.RemoveAll(c =>
                c.Component is MyObjectBuilder_UpdateTrigger
            );
        var first = grids[0].PositionAndOrientation?.Position ?? Vector3D.Zero;
        foreach (var grid in grids)
        {
            var at = grid.PositionAndOrientation ?? new MyPositionAndOrientation(MatrixD.Identity);
            at.Position = position + ((Vector3D)at.Position - (Vector3D)first);
            grid.PositionAndOrientation = at;
        }
        var remaining = grids.Count;
        void Done(MyEntity entity)
        {
            if (entity is MyCubeGrid added)
                Live.Add(added);
            if (--remaining == 0)
                Write(
                    FormattableString.Invariant(
                        $"{index}\t{name}\t{path}\t0\t{blocks}\t{spawnFrame}\t{t:F3}\t{Probe.Frame}\n"
                    )
                );
        }
        closeAt = since + Every / 2;
        try
        {
            foreach (var grid in grids)
            {
                if (Sync)
                    Done(MyEntities.CreateFromObjectBuilderAndAdd(grid, false));
                else
                    MyEntities.CreateFromObjectBuilderParallel(
                        grid,
                        addToScene: true,
                        completionCallback: Done
                    );
            }
        }
        catch (Exception e)
        {
            Probe.Log($"clone {index} {name} failed: {e}");
        }
    }

    private static bool FindPlayer(double t)
    {
        var player = MySession
            .Static.Players.GetOnlinePlayers()
            .FirstOrDefault(p => p.Character != null && !p.Character.IsDead);
        if (player == null)
            return false;
        var position = player.Character.PositionComp.GetPosition();
        var gravity =
            Sandbox.Game.GameSystems.MyGravityProviderSystem.CalculateNaturalGravityInPoint(
                position
            );
        var up = gravity.LengthSquared() > 0.01f ? -Vector3D.Normalize(gravity) : Vector3D.Up;
        center = position + 1500 * up;
        origin = t;
        Probe.Log(
            FormattableString.Invariant(
                $"clones: player {player.DisplayName} at {position.X:F0} {position.Y:F0} {position.Z:F0}, adding at {center.X:F0} {center.Y:F0} {center.Z:F0} from {t + Start:F0} s"
            )
        );
        return true;
    }

    private static void Pick()
    {
        var stopwatch = Stopwatch.StartNew();
        var seen = new HashSet<MyCubeGrid>();
        var groups = new List<(string, int, List<MyObjectBuilder_CubeGrid>, List<MyCubeGrid>)>();
        foreach (var entity in MyEntities.GetEntities())
        {
            if (entity is not MyCubeGrid grid || grid.Closed || seen.Contains(grid))
                continue;
            var members = MyCubeGridGroups
                .Static.GetGroups(GridLinkTypeEnum.Mechanical)
                .GetGroupNodes(grid);
            seen.UnionWith(members);
            var largest = members.OrderByDescending(g => g.BlocksCount).First();
            groups.Add((largest.DisplayName, members.Sum(g => g.BlocksCount), null, members));
        }
        picks = groups
            .OrderByDescending(g => g.Item2)
            .Take(Count)
            .Select(g =>
                (
                    g.Item1,
                    g.Item2,
                    g.Item4.OrderByDescending(m => m.BlocksCount)
                        .Select(m => (MyObjectBuilder_CubeGrid)m.GetObjectBuilder(true))
                        .ToList()
                )
            )
            .ToList();
        Probe.Log(
            $"clones: picked {picks.Count} groups in {stopwatch.ElapsedMilliseconds} ms: "
                + string.Join(
                    ", ",
                    picks.Select(p => $"{p.Name} ({p.Grids.Count} grids, {p.Blocks} blocks)")
                )
        );
        Write("index\tprefab\tpath\tnew_types\tblocks\tspawn_frame\tspawn_t_s\tdone_frame\n");
    }

    private static void Write(string line)
    {
        Probe.Flush();
        File.AppendAllText(Path.Combine(Probe.Dir, "arrivals.tsv"), line);
    }
}

// JIT_PROBE_GROUP=1 (rig.py --group) adds one group of grids through
// MyEntities.CreateFromObjectBuilderParallel, all requested in the same tick: a station with
// rotor bases, a large grid that takes many ticks to build, then the rotor heads. Every base must
// hold its head afterwards (SE-3213): a base that enters the world before its head forgets it.
public static class GroupLinks
{
    private const int Rotors = 10;
    private const int LargeBlocks = 6000;
    private static readonly bool Enabled =
        Environment.GetEnvironmentVariable("JIT_PROBE_GROUP") == "1";

    private static readonly HashSet<int> Frames = new();
    private static List<long> bases;
    private static double checkAt;

    public static void Update(int frame, double t)
    {
        if (!Enabled || t < 5)
            return;
        if (bases == null)
        {
            Spawn();
            checkAt = t + 15;
        }
        else if (t >= checkAt)
        {
            checkAt = double.PositiveInfinity;
            var attached = bases.Count(id =>
                MyEntities.TryGetEntityById(id, out MyMechanicalConnectionBlockBase b)
                && b.TopBlock != null
            );
            var result = attached == Rotors && Frames.Count == 1 ? "PASS" : "FAIL";
            Probe.Log(
                $"group: {result}, {attached} of {Rotors} heads attached, grids entered in {Frames.Count} ticks"
            );
        }
    }

    private static void Spawn()
    {
        var station = Grid(new Vector3D(150000, 150000, 150000));
        var large = Grid(new Vector3D(150000, 150300, 150000));
        for (var i = 0; i < LargeBlocks; i++)
            large.CubeBlocks.Add(
                Block<MyObjectBuilder_CubeBlock>(
                    "LargeBlockArmorSlope",
                    new Vector3I(i % 20, i / 20 % 20, i / 400)
                )
            );
        var grids = new List<MyObjectBuilder_EntityBase> { station, large };
        for (var i = 0; i < Rotors; i++)
        {
            station.CubeBlocks.Add(
                Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", new Vector3I(i, 0, 0))
            );
            var head = Block<MyObjectBuilder_MotorRotor>("LargeRotor", Vector3I.Zero);
            // A rotor base is two cells tall, its head sits on top
            var stator = Block<MyObjectBuilder_MotorStator>("LargeStator", new Vector3I(i, 1, 0));
            stator.TopBlockId = head.EntityId;
            station.CubeBlocks.Add(stator);
            var top = Grid(new Vector3D(150000 + 2.5 * i, 150000 + 2.5 * 3, 150000));
            top.IsStatic = false;
            top.CubeBlocks.Add(head);
            grids.Add(top);
        }
        bases = station
            .CubeBlocks.OfType<MyObjectBuilder_MotorStator>()
            .Select(b => b.EntityId)
            .ToList();
        foreach (var grid in grids)
            MyEntities.CreateFromObjectBuilderParallel(
                grid,
                addToScene: true,
                completionCallback: _ => Frames.Add(Probe.Frame)
            );
    }

    private static MyObjectBuilder_CubeGrid Grid(Vector3D position)
    {
        var grid = MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_CubeGrid>();
        grid.EntityId = MyEntityIdentifier.AllocateId();
        grid.GridSizeEnum = MyCubeSize.Large;
        grid.IsStatic = true;
        grid.PersistentFlags = MyPersistentEntityFlags2.InScene;
        grid.PositionAndOrientation = new MyPositionAndOrientation(
            MatrixD.CreateTranslation(position)
        );
        return grid;
    }

    private static T Block<T>(string subtype, Vector3I min)
        where T : MyObjectBuilder_CubeBlock, new()
    {
        var block = MyObjectBuilderSerializer.CreateNewObject<T>(subtype);
        block.EntityId = MyEntityIdentifier.AllocateId();
        block.Min = min;
        return block;
    }
}

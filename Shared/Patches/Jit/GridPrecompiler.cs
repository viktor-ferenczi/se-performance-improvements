using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using Shared.Config;
using Shared.Logging;
using Shared.Plugin;
using Shared.Tools;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.ObjectBuilders;

namespace Shared.Patches.Jit;

// Compiles the code of a grid's blocks on a worker thread while the grid is being created,
// before it goes live on the game thread (SE-2586).
//
// A grid streamed to a client, pasted, spawned from a prefab or blueprint, projected or moved
// in from another server is created from its object builder by MyCubeGrid.Init, which for all
// of these runs off the game thread: on the entity creation thread or a parallel task. Then the
// game thread adds the grid to the scene and its blocks start updating. A block type which has
// not been in the world before compiles its OnAddedToScene, update and terminal methods there,
// on the game thread, one tick at a time. Mod game logic is the worst case: its code may not
// have run at all yet.
//
// The block types come from the object builder, so the receiving side derives the code to
// compile on its own: for each block type and subtype new to the session, the block class the
// game creates for it and the game logic classes mods and the game attach to it. Their methods
// are compiled with RuntimeHelpers.PrepareMethod on a worker while Init runs, with those of
// their base classes, their nested classes (lambdas) and the classes of their fields, two
// levels deep (the components a block creates, like the safe zone entity or the AI block's
// target search). The walk stops at MyCubeBlock, MyEntity and MyGameLogicComponent, whose code
// every world runs anyway, and at the runtime's own classes. A class already in the world is
// still walked the first time a new block type uses it: most of a block class's code runs only
// when the block does something, and the world's copies may never have.
//
// Both runtimes. On .NET the methods get the tier 0 code their first call would get, on .NET
// Framework the fully optimized code. A small grid can go live before the worker is done; the
// game then compiles the rest on first call, as without this.
[HarmonyPatch(typeof(MyCubeGrid), nameof(MyCubeGrid.Init), typeof(MyObjectBuilder_EntityBase))]
[SuppressMessage("ReSharper", "UnusedMember.Local")]
[SuppressMessage("ReSharper", "InconsistentNaming")]
public static class GridPrecompiler
{
    private static IPluginConfig Config => Common.Config;
    private static IPluginLogger Log => Common.Logger;

    private static readonly OptionalPatch Optional = new OptionalPatch(
        typeof(GridPrecompiler),
        () => Config.PrecompileArrivingGrids
    );

    private static bool Prepare() => Optional.Prepare();

    // The state of one session; a new session gets a new one, so a worker still busy with the
    // last session's types never touches it
    private sealed class State
    {
        public readonly CancellationTokenSource Cancel = new CancellationTokenSource();

        // Block definitions seen so far, under the lock of the state
        public readonly HashSet<MyDefinitionId> Blocks = new HashSet<MyDefinitionId>();
        public readonly List<Type> Pending = new List<Type>();
        public bool Running;

        // Classes compiled so far, used only by the worker
        public readonly HashSet<Type> Done = new HashSet<Type>();
    }

    private static MySession session;
    private static volatile State state;

    private static bool Enabled => Config.Enabled && Config.PrecompileArrivingGrids;

    // Called on every update from the main thread
    public static void Update()
    {
        Optional.Update();

        if (session != MySession.Static || !Enabled)
            Stop();

        if (state != null || !Enabled || MySession.Static?.Ready != true)
            return;

        session = MySession.Static;
        state = Seed();
    }

    private static void Stop()
    {
        session = null;
        var old = state;
        state = null;
        old?.Cancel.Cancel();
    }

    // The block types of the world when it becomes ready: grids with only these have nothing
    // new to compile
    private static State Seed()
    {
        var stopwatch = Stopwatch.StartNew();
        var seeded = new State();
        foreach (var entity in MyEntities.GetEntities())
        {
            if (entity is not MyCubeGrid grid)
                continue;

            if (SeedWorld)
                foreach (var block in grid.GetFatBlocks())
                    seeded.Blocks.Add(block.BlockDefinition.Id);
        }

        Log.Info(
            $"Grid precompiler: {seeded.Blocks.Count} block types in the world, listed in {stopwatch.ElapsedMilliseconds} ms"
        );
        return seeded;
    }

    // The classes the game creates for a block: the block class and the game logic classes
    // attached to it (MyEntityFactory.AddScriptGameLogic)
    private static void AddClasses(MyObjectBuilderType typeId, string subtype, List<Type> types)
    {
        try
        {
            var produced = MyCubeBlockFactory.GetProducedType(typeId);
            if (produced != null)
                types.Add(produced);
        }
        catch (Exception)
        {
            // A block type without a class of its own
        }

        var scripts = MyScriptManager.Static;
        if (scripts == null)
            return;

        if (scripts.EntityScripts.TryGetValue(typeId, out var logic))
            types.AddRange(logic);

        if (
            subtype != null
            && scripts.SubEntityScripts.TryGetValue(
                new Tuple<Type, string>(typeId, subtype),
                out logic
            )
        )
            types.AddRange(logic);
    }

    // On the thread which creates the grid, usually not the game thread
    private static void Prefix(MyObjectBuilder_EntityBase objectBuilder)
    {
        var current = state;
        if (current == null || !(objectBuilder is MyObjectBuilder_CubeGrid grid))
            return;

        try
        {
            Queue(current, grid);
        }
        catch (Exception e)
        {
            Log.Warning(e, "Grid precompiler: listing the block types of a grid failed");
        }
    }

    private static void Queue(State current, MyObjectBuilder_CubeGrid grid)
    {
        var ids = new HashSet<MyDefinitionId>();
        foreach (var block in grid.CubeBlocks)
            ids.Add(new MyDefinitionId(block.TypeId, block.SubtypeName));

        var types = new List<Type>();
        lock (current)
        {
            foreach (var id in ids)
            {
                if (current.Blocks.Add(id))
                    AddClasses(id.TypeId, id.SubtypeName, types);
            }

            if (types.Count == 0)
                return;

            current.Pending.AddRange(types);
            if (current.Running)
                return;

            current.Running = true;
        }

        ThreadPool.QueueUserWorkItem(_ => Work(current));
    }

    private static void Work(State current)
    {
        var token = current.Cancel.Token;
        try
        {
            while (true)
            {
                List<Type> batch;
                lock (current)
                {
                    // Cleared under the same lock Queue checks it, so no type is left behind
                    if (current.Pending.Count == 0 || token.IsCancellationRequested)
                    {
                        current.Running = false;
                        return;
                    }

                    batch = new List<Type>(current.Pending);
                    current.Pending.Clear();
                }

                // Level by level, so the classes of the blocks themselves are compiled before
                // the classes of their fields
                var stopwatch = Stopwatch.StartNew();
                var classes = current.Done.Count;
                int methods = 0, prepared = 0;
                foreach (
                    var level in TypePrecompiler.Levels(batch, current.Done, IsShared, FieldDepth)
                )
                {
                    methods += level.Count;
                    prepared += TypePrecompiler.Prepare(level, token, Threads);
                }

                if (methods != 0)
                    Log.Info(
                        $"Grid precompiler: compiled {prepared} of {methods} methods of {current.Done.Count - classes} new classes in {stopwatch.ElapsedMilliseconds} ms"
                    );
            }
        }
        catch (Exception e)
        {
            lock (current)
                current.Running = false;
            Log.Error(e, "Grid precompiler failed");
        }
    }

    // A grid can go live a quarter of a second after it starts to arrive, so a few threads
    // share the work: a quarter of the cores, at most four
    private static readonly int Threads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 4));

    // TEMPORARY (SE-2586 variant runs): PERF_GRID_DEPTH, PERF_GRID_SEED=0
    private static readonly int FieldDepth = int.TryParse(
        Environment.GetEnvironmentVariable("PERF_GRID_DEPTH"),
        out var depth
    )
        ? depth
        : 2;
    private static readonly bool SeedWorld =
        Environment.GetEnvironmentVariable("PERF_GRID_SEED") != "0";

    // Base classes every world runs the code of, and the runtime's own classes
    private static bool IsShared(Type type)
    {
        if (
            type == typeof(MyCubeBlock)
            || type == typeof(MyEntity)
            || type == typeof(MyGameLogicComponent)
            || type == typeof(MyEntityComponentBase)
        )
            return true;

        var assembly = type.Assembly.GetName().Name;
        return assembly == "mscorlib"
            || assembly == "netstandard"
            || assembly.StartsWith("System", StringComparison.Ordinal)
            || assembly.StartsWith("Microsoft", StringComparison.Ordinal);
    }
}

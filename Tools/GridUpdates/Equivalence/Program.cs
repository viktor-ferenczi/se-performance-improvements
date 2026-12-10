// SE-2595: checks that MyCubeGridPatchForUpdates (per-grid pending update lists) runs the same grid
// update callbacks in the same order as the game, on real MyCubeGrid objects outside the game.
//
//   dotnet run -c Release -- <Bin64> <Performance.dll> vanilla|patched|broken|identity sequence|threads [name=value...]
//
// sequence: one thread, a seeded random script of callbacks that schedule and deschedule callbacks
//           on their own grid (during its dispatch, so through the pending list) and on others.
//           Prints a hash of the callback log and of the queue state after every tick; vanilla and
//           patched must print the same hash.
// threads:  grids dispatched in parallel, callbacks scheduling one-shot callbacks on random grids,
//           also on grids another thread is dispatching. Every one-shot callback must fire exactly
//           once. Prints the time per tick, a benchmark of the lock contention.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using HarmonyLib;

static class Program
{
    const BindingFlags All =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    // Queue numbers of MyCubeGrid.UpdateQueue
    const byte Before = 1,
        OnceBefore = 2,
        After = 3,
        OnceAfter = 4;

    static Type gridType;
    static FieldInfo queuesField,
        pendingField,
        parallelCount,
        beforeCount,
        afterCount;
    static PropertyInfo needsUpdate;
    static Action<object, byte, Action, int, bool> schedule;
    static Action<object, byte, Action> deschedule;
    static Action<object, byte, bool> dispatch;

    static int Main(string[] args)
    {
        var bin64 = args[0];
        var plugin = args[1];
        var mode = args[2];
        var test = args[3];
        var options = args.Skip(4).Select(a => a.Split('=', 2)).ToDictionary(a => a[0], a => a[1]);
        int Opt(string name, int value) =>
            options.TryGetValue(name, out var v) ? int.Parse(v) : value;

        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            var path = Path.Combine(bin64, name.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        };
        var sandbox = AssemblyLoadContext.Default.LoadFromAssemblyPath(
            Path.Combine(bin64, "Sandbox.Game.dll")
        );
        gridType = sandbox.GetType("Sandbox.Game.Entities.MyCubeGrid", true);
        queuesField = gridType.GetField("m_updateQueues", All);
        pendingField = gridType.GetField("m_pendingAddedUpdates", All);
        parallelCount = gridType.GetField("m_totalQueuedParallelUpdates", All);
        beforeCount = gridType.GetField("m_totalQueuedSynchronousUpdatesBefore", All);
        afterCount = gridType.GetField("m_totalQueuedSynchronousUpdatesAfter", All);
        needsUpdate = gridType.GetProperty("NeedsUpdate", All);

        var targets = new[] { "Schedule", "DeSchedule", "EndUpdate" }
            .Select(n => gridType.GetMethod(n, All))
            .ToList();
        var performance = Assembly.LoadFrom(plugin);
        var hashBody = performance
            .GetType("Shared.Tools.Hashing", true)
            .GetMethod("HashBody", new[] { typeof(MethodInfo) });
        foreach (var target in targets)
            Console.WriteLine(
                $"EnsureCode {target.Name} {(int)hashBody.Invoke(null, new object[] { target }):x8}"
            );

        // Patched before anything calls the grid's methods, as the plugin does at startup.
        // broken: EndUpdate left out, so the parked changes are never applied (negative control).
        // identity: Harmony's copy of the three methods without a change, to tell its cost.
        if (mode == "broken")
            targets.RemoveAt(2);
        var harmony = new Harmony("se2595.equivalence");
        if (mode is "patched" or "broken")
        {
            var patch = performance.GetType("Shared.Patches.MyCubeGridPatchForUpdates", true);
            foreach (var target in targets)
                harmony.Patch(
                    target,
                    prefix: new HarmonyMethod(patch.GetMethod(target.Name + "Prefix", All))
                );
        }
        else if (mode == "identity")
        {
            foreach (var target in targets)
                harmony.Patch(
                    target,
                    transpiler: new HarmonyMethod(typeof(Program).GetMethod(nameof(Identity), All))
                );
        }
        else if (mode != "vanilla")
            throw new ArgumentException(mode);
        Compile();

        return test switch
        {
            "sequence" => Sequence(
                Opt("seed", 1),
                Opt("grids", 6),
                Opt("callbacks", 12),
                Opt("ticks", 2000)
            ),
            "threads" => Threads(
                Opt("seed", 1),
                Opt("grids", 200),
                Opt("ticks", 3000),
                Opt("threads", Environment.ProcessorCount),
                Opt("churn", 0) != 0
            ),
            _ => throw new ArgumentException(test),
        };
    }

    static IEnumerable<CodeInstruction> Identity(IEnumerable<CodeInstruction> instructions) =>
        instructions;

    static void Compile()
    {
        var grid = Expression.Parameter(typeof(object));
        var queue = Expression.Parameter(typeof(byte));
        var callback = Expression.Parameter(typeof(Action));
        var priority = Expression.Parameter(typeof(int));
        var parallel = Expression.Parameter(typeof(bool));
        var queueType = gridType.GetNestedType("UpdateQueue", All);
        Expression G() => Expression.Convert(grid, gridType);
        Expression Q() => Expression.Convert(queue, queueType);
        schedule = Expression
            .Lambda<Action<object, byte, Action, int, bool>>(
                Expression.Call(
                    G(),
                    gridType.GetMethod("Schedule", All),
                    Q(),
                    callback,
                    priority,
                    parallel
                ),
                grid,
                queue,
                callback,
                priority,
                parallel
            )
            .Compile();
        deschedule = Expression
            .Lambda<Action<object, byte, Action>>(
                Expression.Call(G(), gridType.GetMethod("DeSchedule", All), Q(), callback),
                grid,
                queue,
                callback
            )
            .Compile();
        dispatch = Expression
            .Lambda<Action<object, byte, bool>>(
                Expression.Call(G(), gridType.GetMethod("Dispatch", All), Q(), parallel),
                grid,
                queue,
                parallel
            )
            .Compile();
    }

    static object NewGrid()
    {
        var grid = RuntimeHelpers.GetUninitializedObject(gridType);
        queuesField.SetValue(grid, Array.CreateInstance(queuesField.FieldType.GetElementType(), 4));
        return grid;
    }

    static int StaticPending() =>
        ((System.Collections.ICollection)pendingField.GetValue(null)).Count;

    static int Sequence(int seed, int gridCount, int callbackCount, int ticks)
    {
        var rng = new Random(seed);
        var grids = Enumerable.Range(0, gridCount).Select(_ => NewGrid()).ToArray();
        var names = new Dictionary<Action, string>();
        var callbacks = new Action[gridCount, callbackCount];
        var log = new StringBuilder();
        var tick = 0;
        var priorities = new[] { 0, 5, 5, 7, int.MaxValue };
        long ownQueueChanges = 0;
        long staticSeen = 0;
        object current = null;
        byte currentQueue = 0;

        for (var g = 0; g < gridCount; g++)
        for (var c = 0; c < callbackCount; c++)
        {
            int gi = g,
                ci = c;
            var action = new Action(() =>
            {
                log.Append($"g{gi}c{ci};");
                for (var n = rng.Next(4); n > 0; n--)
                {
                    var target = rng.Next(3) == 0 ? rng.Next(gridCount) : gi;
                    var queue = (byte)(1 + rng.Next(4));
                    var cb = callbacks[target, rng.Next(callbackCount)];
                    if (grids[target] == current && queue == currentQueue)
                        ownQueueChanges++;
                    if (rng.Next(3) < 2)
                        schedule(
                            grids[target],
                            queue,
                            cb,
                            priorities[rng.Next(priorities.Length)],
                            rng.Next(4) == 0
                        );
                    else
                        deschedule(grids[target], queue, cb);
                    if (StaticPending() != 0)
                        staticSeen++;
                }
            });
            callbacks[g, c] = action;
            names[action] = $"g{g}c{c}";
        }

        var onDeschedule = gridType.GetEvent("OnDeschedule", All);
        for (var g = 0; g < gridCount; g++)
        {
            var gi = g;
            onDeschedule.AddEventHandler(grids[g], new Action(() => log.Append($"D{gi};")));
            for (var c = 0; c < callbackCount; c += 2)
                schedule(
                    grids[g],
                    (byte)(1 + rng.Next(4)),
                    callbacks[g, c],
                    priorities[rng.Next(priorities.Length)],
                    rng.Next(4) == 0
                );
        }

        using var sha = SHA256.Create();
        long entries = 0;
        for (tick = 0; tick < ticks; tick++)
        {
            // In the game's order: the parallel and the synchronous dispatch of each grid, first
            // its once-queue, then its every-frame queue
            foreach (var (once, each) in new[] { (OnceBefore, Before), (OnceAfter, After) })
            foreach (var parallel in new[] { true, false })
            foreach (var g in grids)
            foreach (var q in new[] { once, each })
            {
                current = g;
                currentQueue = q;
                log.Append($"\n{tick} {q}{(parallel ? "P" : "S")}:");
                dispatch(g, q, parallel);
            }
            current = null;
            currentQueue = 0;

            // Queue contents, counters and update flags after the tick
            for (var g = 0; g < gridCount; g++)
            {
                var grid = grids[g];
                log.Append(
                    $"\n{tick} g{g} {needsUpdate.GetValue(grid)} {parallelCount.GetValue(grid)}/{beforeCount.GetValue(grid)}/{afterCount.GetValue(grid)}"
                );
                var queues = (Array)queuesField.GetValue(grid);
                for (var q = 0; q < 4; q++)
                {
                    log.Append($" q{q + 1}:");
                    if (queues.GetValue(q) is not System.Collections.IList list)
                        continue;
                    foreach (var u in list)
                    {
                        var t = u.GetType();
                        var cb = (Action)t.GetField("Callback").GetValue(u);
                        var p = t.GetField("Priority").GetValue(u);
                        var par = (bool)t.GetField("Parallel").GetValue(u) ? "P" : "S";
                        log.Append($"{(cb == null ? "-" : names[cb])}/{p}/{par},");
                    }
                }
            }
            log.Append($"\nstatic {StaticPending()}\n");
            var text = log.ToString();
            entries += text.Count(ch => ch == ';');
            var bytes = Encoding.UTF8.GetBytes(text);
            sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
            log.Clear();
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        Console.WriteLine(
            $"sequence seed={seed} grids={gridCount} ticks={ticks} callbacks run={entries} changes to the dispatched queue={ownQueueChanges} static list in use={staticSeen}"
        );
        Console.WriteLine($"hash {Convert.ToHexString(sha.Hash)[..16]}");
        return 0;
    }

    static int Threads(int seed, int gridCount, int ticks, int threads, bool churn)
    {
        var grids = Enumerable.Range(0, gridCount).Select(_ => NewGrid()).ToArray();
        var fired = new ConcurrentDictionary<int, int>();
        var scheduled = new ConcurrentDictionary<int, int>();
        var nextId = 0;
        var tick = 0;
        var draining = false;
        long early = 0;
        var options = new ParallelOptions { MaxDegreeOfParallelism = threads };
        var rngs = new ThreadLocal<Random>(() => new Random(Interlocked.Increment(ref seed)));

        int NewId()
        {
            var id = Interlocked.Increment(ref nextId);
            scheduled[id] = tick;
            return id;
        }

        void Fired(int id) => fired.AddOrUpdate(id, 1, (_, n) => n + 1);

        // Every-frame callbacks. Each frame some of them schedule a one-shot callback on a random
        // grid's once-queue, which may be the one another thread is dispatching, and some schedule
        // a callback on their own queue, which is being dispatched, so it is parked. That one
        // must run in the next frame (its id is stored negative) and takes itself out, which is
        // parked again.
        //
        // With churn, some put themselves in again and take themselves out. The game applies a
        // grid's parked changes from the last to the first, so they stay scheduled. In the game
        // another grid's EndUpdate can reorder the shared list, and then they are removed for
        // good; the per-grid list never does that, so the work done differs between the two.
        for (var g = 0; g < gridCount; g++)
        for (var c = 0; c < 8; c++)
        {
            var grid = grids[g];
            var queue = c % 2 == 0 ? Before : After;
            var parallel = c % 4 < 2;
            var priority = c;
            Action self = null;
            self = () =>
            {
                if (draining)
                    return;
                var rng = rngs.Value;
                if (rng.Next(4) == 0)
                {
                    var id = NewId();
                    schedule(
                        grids[rng.Next(gridCount)],
                        rng.Next(2) == 0 ? OnceBefore : OnceAfter,
                        () => Fired(id),
                        rng.Next(3),
                        rng.Next(2) == 0
                    );
                }
                if (rng.Next(4) == 0)
                {
                    var id = NewId();
                    scheduled[id] = -tick - 1;
                    Action next = null;
                    next = () =>
                    {
                        if (-scheduled[id] - 1 >= tick)
                            Interlocked.Increment(ref early);
                        Fired(id);
                        deschedule(grid, queue, next);
                    };
                    schedule(grid, queue, next, rng.Next(10), parallel);
                }
                if (churn && rng.Next(8) == 0)
                {
                    schedule(grid, queue, self, priority, parallel);
                    deschedule(grid, queue, self);
                }
            };
            schedule(grid, queue, self, priority, parallel);
        }

        void Phase(byte once, byte each)
        {
            Parallel.ForEach(
                grids,
                options,
                g =>
                {
                    dispatch(g, once, true);
                    dispatch(g, each, true);
                }
            );
            foreach (var g in grids)
            {
                dispatch(g, once, false);
                dispatch(g, each, false);
            }
        }

        var warmup = Math.Min(100, ticks / 10);
        var watch = new Stopwatch();
        for (tick = 0; tick < ticks + 3; tick++)
        {
            draining = tick >= ticks;
            if (tick == warmup)
                watch.Start();
            if (tick == ticks)
                watch.Stop();
            Phase(OnceBefore, Before);
            Phase(OnceAfter, After);
        }

        var missing = scheduled.Keys.Count(id => !fired.ContainsKey(id));
        var repeated = fired.Count(p => p.Value != 1);
        var ok = missing == 0 && repeated == 0 && early == 0 && StaticPending() == 0;
        Console.WriteLine(
            $"threads={threads} grids={gridCount} ticks={ticks} churn={churn} callbacks scheduled={scheduled.Count} missing={missing} repeated={repeated} ran in the frame they were parked in={early} static list left={StaticPending()}"
        );
        Console.WriteLine(
            $"time per tick {watch.Elapsed.TotalMilliseconds / (ticks - warmup):F4} ms"
        );
        Console.WriteLine(ok ? "PASS" : "FAIL");
        return ok ? 0 : 1;
    }
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Multiplayer;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Plugins;
using VRageMath;

namespace GridDeleteProbe;

// Test plugin for the deletion of large grids (SE-3385). For each size in DELETE_PROBE_SIZES it
// builds a station of about that many blocks, lets it run, deletes it in one call as the game does
// at the end of a frame, and writes one line to DELETE_PROBE_DIR/delete.tsv: the time of the
// deletion, its parts, and what the game still holds afterwards.
public class Plugin : IPlugin
{
    private static readonly string Dir = Environment.GetEnvironmentVariable("DELETE_PROBE_DIR");
    private static readonly int[] Sizes = (
        Environment.GetEnvironmentVariable("DELETE_PROBE_SIZES") ?? "1600,4800,9600,19200,30400"
    )
        .Split(',')
        .Select(int.Parse)
        .ToArray();
    private static readonly int Ballast = int.Parse(
        Environment.GetEnvironmentVariable("DELETE_PROBE_BALLAST") ?? "0"
    );
    private static readonly bool Returns =
        Environment.GetEnvironmentVariable("DELETE_PROBE_RETURN") == "1";
    private static readonly int Projections = int.Parse(
        Environment.GetEnvironmentVariable("DELETE_PROBE_PROJECTIONS") ?? "0"
    );
    private static readonly int Projectors = int.Parse(
        Environment.GetEnvironmentVariable("DELETE_PROBE_PROJECTORS") ?? "0"
    );
    private const int SettleTicks = 180;

    // Timed parts of a deletion. A part contains the parts called from it.
    private static readonly (string Name, MethodBase Method)[] Parts =
    {
        ("unregister", AccessTools.Method(typeof(MyCubeGrid), "UnregisterBlocksBeforeClose")),
        (
            "conveyor",
            AccessTools.Method("Sandbox.Game.GameSystems.MyGridConveyorSystem:RemoveConveyorBlock")
        ),
        (
            "hierarchy",
            AccessTools.Method(typeof(MyHierarchyComponentBase), "OnBeforeRemovedFromContainer")
        ),
        ("replication", AccessTools.Method("VRage.Network.MyReplicationServer:Destroy")),
        ("scene", AccessTools.Method(typeof(MyCubeGrid), "OnRemovedFromScene")),
        ("blocks", AccessTools.Method(typeof(MyHierarchyComponentBase), "Delete")),
    };
    private static readonly long[] Spent = new long[Parts.Length];
    private static readonly int[] Depth = new int[Parts.Length];
    private static bool measuring;

    private int tick;
    private int next;
    private MyCubeGrid grid;
    private MyCubeGrid ballast;
    private int closeAt;
    private int reportAt;
    private StringBuilder line;
    private readonly List<WeakReference> gone = new();
    private string before;
    private string with;

    public void Init(object gameInstance)
    {
        if (Dir == null)
            return;
        Directory.CreateDirectory(Dir);
        var harmony = new Harmony("GridDeleteProbe");
        foreach (var (name, method) in Parts)
        {
            if (method == null)
                throw new MissingMethodException("grid delete probe: " + name);
            // The innermost position leaves the patches under test inside the measured time.
            harmony.Patch(
                method,
                prefix: new HarmonyMethod(typeof(Plugin), nameof(Enter))
                {
                    priority = Priority.First,
                },
                finalizer: new HarmonyMethod(typeof(Plugin), nameof(Leave))
            );
        }
        File.WriteAllText(
            Path.Combine(Dir, "delete.tsv"),
            "blocks\tfat\tms\t"
                + string.Join("\t", Parts.Select(p => p.Name))
                + "\tgc0\tgc2\tallocMB\talive\tbefore\twith\tafter\n"
        );
    }

    private static int PartOf(MethodBase method) =>
        Array.FindIndex(Parts, p => p.Method.Name == method.Name);

    private static void Enter(MethodBase __originalMethod, out long __state)
    {
        __state = 0;
        if (!measuring)
            return;
        int part = PartOf(__originalMethod);
        if (Depth[part]++ == 0)
            __state = Stopwatch.GetTimestamp();
    }

    private static void Leave(MethodBase __originalMethod, long __state)
    {
        if (!measuring)
            return;
        int part = PartOf(__originalMethod);
        Depth[part]--;
        if (__state != 0)
            Spent[part] += Stopwatch.GetTimestamp() - __state;
    }

    public void Dispose() { }

    public void Update()
    {
        if (Dir == null || MySession.Static?.Ready != true || ++tick < 300)
            return;
        try
        {
            Step();
        }
        catch (Exception e)
        {
            File.AppendAllText(Path.Combine(Dir, "delete.tsv"), "failed: " + e + "\n");
            next = Sizes.Length + 1;
        }
    }

    private void Step()
    {
        if (reportAt != 0)
        {
            if (tick < reportAt)
                return;
            reportAt = 0;
            for (int i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            line.Append('\t').Append(gone.Count(x => x.IsAlive));
            line.Append('\t').Append(before).Append('\t').Append(with).Append('\t').Append(Held());
            File.AppendAllText(Path.Combine(Dir, "delete.tsv"), line.Append('\n').ToString());
            gone.Clear();
            return;
        }
        if (grid != null)
        {
            if (tick >= closeAt)
                Delete();
            return;
        }
        if (Ballast > 0 && ballast == null)
        {
            ballast = Build(Ballast, 20000);
            return;
        }
        if (Projectors > 0)
        {
            StepProjectors();
            return;
        }
        if (Projections > 0)
        {
            StepProjections();
            return;
        }
        if (next < Sizes.Length)
        {
            before = Held();
            grid = Build(Sizes[next++], 5000);
            closeAt = tick + SettleTicks;
        }
        else if (next == Sizes.Length)
        {
            next++;
            if (Returns)
            {
                Merge();
                ClientLeaves();
            }
            File.AppendAllText(Path.Combine(Dir, "delete.tsv"), "done\n");
        }
    }

    private void Delete()
    {
        gone.Add(new WeakReference(grid));
        foreach (var block in grid.GetFatBlocks())
            gone.Add(new WeakReference(block));
        int blocks = grid.BlocksCount,
            fat = gone.Count - 1;
        MyEntities.DeleteRememberedEntities();
        with = Held();
        Array.Clear(Spent, 0, Spent.Length);
        Array.Clear(Depth, 0, Depth.Length);
        var builder = Returns ? (MyObjectBuilder_CubeGrid)grid.GetObjectBuilder() : null;
        string lists = Returns ? LongLists() : null;
        var ids = grid.GetFatBlocks().Select(b => b.EntityId).Append(grid.EntityId).ToArray();
        int gc0 = GC.CollectionCount(0),
            gc2 = GC.CollectionCount(2);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        measuring = true;
        long start = Stopwatch.GetTimestamp();
        grid.Close();
        MyEntities.DeleteRememberedEntities();
        long took = Stopwatch.GetTimestamp() - start;
        measuring = false;
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        line = new StringBuilder();
        line.Append(blocks).Append('\t').Append(fat).Append('\t').Append(Ms(took));
        foreach (long part in Spent)
            line.Append('\t').Append(Ms(part));
        line.Append('\t').Append(GC.CollectionCount(0) - gc0);
        line.Append('\t').Append(GC.CollectionCount(2) - gc2);
        line.Append('\t').Append(allocated >> 20);
        grid = null;
        reportAt = tick + SettleTicks;
        if (Returns)
            Return(builder, ids, lists);
    }

    // The grid comes back with the same ids in the tick it was deleted in, as a base that changes
    // its server does. It has to be complete and to have the handlers the first one had.
    private void Return(MyObjectBuilder_CubeGrid builder, long[] ids, string lists)
    {
        int left = ids.Count(id => MyEntityIdentifier.GetEntityById(id, true) != null);
        var again = (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(builder, false);
        int missing = ids.Count(id => MyEntities.GetEntityById(id) == null);
        string now = null;
        if (again != null)
        {
            grid = again;
            now = LongLists();
            grid = null;
            gone.Add(new WeakReference(again));
            again.Close();
            MyEntities.DeleteRememberedEntities();
        }
        File.AppendAllText(
            Path.Combine(Dir, "return.txt"),
            $"{ids.Length} ids: {left} still taken after the deletion, {missing} missing after the return, "
                + (now == lists ? "same handlers" : "OTHER HANDLERS\n" + lists + "\n" + now)
                + "\n"
        );
    }

    // Projections, closed in one frame as those of a deleted base are. The game deletes them at the
    // end of its frames; the time of each of those deletions goes to projections.txt.
    private static readonly List<double> Deletions = new();
    private readonly List<WeakReference> projections = new();
    private int projectionTick;

    private static void DeletionStarts(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void DeletionEnds(long __state) =>
        Deletions.Add((Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency);

    private void StepProjections()
    {
        switch (projectionTick++)
        {
            case 0:
                var method = AccessTools.Method(typeof(MyEntities), "DeleteRememberedEntities");
                new Harmony("GridDeleteProbe.Projections").Patch(
                    method,
                    new HarmonyMethod(typeof(Plugin), nameof(DeletionStarts))
                    {
                        priority = Priority.First,
                    },
                    finalizer: new HarmonyMethod(typeof(Plugin), nameof(DeletionEnds))
                    {
                        priority = Priority.Last,
                    }
                );
                before = Held();
                break;
            case var i when i <= Projections:
                var projection = Build(Sizes[0], 5000 + 2000 * i, projection: true);
                projections.Add(new WeakReference(projection));
                break;
            case var i when i == Projections + SettleTicks:
                with = Held();
                ProjectionsClose();
                Deletions.Clear();
                break;
            case var i when i == Projections + 2 * SettleTicks:
                var spent = Deletions.Where(x => x > 5).ToList();
                for (int n = 0; n < 3; n++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }
                File.WriteAllText(
                    Path.Combine(Dir, "projections.txt"),
                    $"{Projections} projections of {Sizes[0]} blocks: longest deletion {spent.Max():F0} ms, "
                        + $"{spent.Sum():F0} ms in {spent.Count} frames, "
                        + $"{projections.Count(x => x.IsAlive)} still in memory, "
                        + (Held() == before ? "nothing left" : "LEFT: " + Held())
                        + $"\n  before: {before}\n  with:   {with}\n"
                );
                File.AppendAllText(Path.Combine(Dir, "delete.tsv"), "done\n");
                break;
        }
    }

    private int projectorTick;
    private int doneAt;
    private int eventAt;
    private long lastFrame;
    private MyCubeGrid station;
    private MyIdentity owner;
    private MyProjectorBase switched;
    private readonly List<double> frames = new();

    // Multigrid Projector's own limit, if it is loaded: projector id => what it has reserved
    private static readonly IDictionary Reserved = (IDictionary)
        AccessTools
            .Field(AccessTools.TypeByName("MultigridProjector.Logic.ProjectionLimits"), "Reserved")
            ?.GetValue(null);

    private void StepProjectors()
    {
        long now = Stopwatch.GetTimestamp();
        if (lastFrame != 0)
            frames.Add((now - lastFrame) * 1000.0 / Stopwatch.Frequency);
        lastFrame = now;
        var projectors =
            station?.GetFatBlocks().OfType<MyProjectorBase>().ToList()
            ?? new List<MyProjectorBase>();
        int ready = projectors.Count(x => x.ProjectedGrid != null);
        int i = projectorTick++;
        if (i == 0)
        {
            before = Held();
            MySession.Static.Settings.BlockLimitsEnabled = MyBlockLimitsEnabledEnum.PER_PLAYER;
            MySession.Static.Settings.TotalPCU = 10000000;
            owner = Sync.Players.CreateNewIdentity("probe");
            if (Reserved != null)
            {
                var config = AccessTools.TypeByName("MultigridProjector.Config.PluginConfig");
                object current = AccessTools.Property(config, "Current").GetValue(null);
                AccessTools
                    .Property(current.GetType(), "ProjectionPcuLimitPercent")
                    .SetValue(current, 1000);
            }
            station = BuildProjectors();
        }
        else if (eventAt == 0 && projectors.Any(x => x.IsActivating))
        {
            // The last three: switched off, given another blueprint, removed
            eventAt = i;
            switched = projectors[projectors.Count - 1];
            var changed = projectors[projectors.Count - 2];
            var removed = projectors[projectors.Count - 3];
            string State(MyProjectorBase x) =>
                x.IsActivating ? "being built"
                : x.ProjectedGrid != null ? "built"
                : "waits";
            Projected(
                $"frame {i}: switched off ({State(switched)}), changed ({State(changed)}), removed ({State(removed)})"
            );
            switched.Enabled = false;
            AccessTools
                .Method(typeof(MyProjectorBase), "SetNewBlueprint")
                .Invoke(
                    changed,
                    new object[] { new List<MyObjectBuilder_CubeGrid> { Builder(5000, 0, false) } }
                );
            station.RemoveBlock(removed.SlimBlock, true);
        }
        else if (eventAt != 0 && doneAt == 0)
        {
            if (i > 60 && ready >= Projectors - 2 && !projectors.Any(x => x.IsActivating))
                doneAt = i;
            else if (i > 6000)
                throw new Exception($"{ready} of {Projectors} projections after {i} frames");
        }
        else if (doneAt != 0 && i == doneAt + 60)
        {
            Projected(
                $"built: {ready} of {Projectors - 1}, the one switched off has " + Has(switched)
            );
            switched.Enabled = true;
        }
        else if (doneAt != 0 && i == doneAt + SettleTicks)
        {
            Projected($"switched on: {ready} of {Projectors - 1}, that one has " + Has(switched));
            station.Close();
            station = null;
            switched = null;
        }
        else if (doneAt != 0 && i == doneAt + 2 * SettleTicks)
        {
            Projected("deleted");
            station = BuildProjectors();
        }
        else if (doneAt != 0 && i == doneAt + 2 * SettleTicks + 3)
        {
            station.Close();
            station = null;
        }
        else if (doneAt != 0 && i == doneAt + 5 * SettleTicks)
        {
            Projected(
                "deleted while they were built: "
                    + (Held() == before ? "nothing left" : "LEFT " + Held())
            );
            File.AppendAllText(Path.Combine(Dir, "delete.tsv"), "done\n");
        }
    }

    private static string Has(MyProjectorBase projector) =>
        projector.ProjectedGrid == null ? "none" : "a projection";

    // Also compares the PCU the player is charged for projections with the projections there are
    private void Projected(string text)
    {
        var blocks = station?.CubeBlocks.Where(x => x.BuiltBy == owner.IdentityId).ToList();
        int own = blocks?.Sum(x => x.BlockDefinition.PCU) ?? 0;
        int projected =
            blocks?.Sum(x => (x.FatBlock as MyProjectorBase)?.ProjectedGrid?.BlocksCount ?? 0) ?? 0;
        int charged = owner.BlockLimits.PCUBuilt - own;
        string pcu = $"PCU for projections {charged}, projected blocks {projected}";
        if (Reserved != null)
            pcu += $", reserved by Multigrid Projector for {Reserved.Count} projectors";
        var longest = frames.OrderByDescending(x => x).Take(8).Select(x => x.ToString("F0"));
        File.AppendAllText(
            Path.Combine(Dir, "projectors.txt"),
            $"{text}\n    {pcu}\n    longest frames (ms): {string.Join(" ", longest)}\n"
        );
        frames.Clear();
        lastFrame = 0;
    }

    private MyCubeGrid BuildProjectors()
    {
        var builder = Builder(40, 5000, false);
        for (int i = 0; i < 2 * Projectors; i++)
        {
            var block =
                i % 2 == 0
                    ? Block<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock")
                    : Block<MyObjectBuilder_Projector>("LargeProjector");
            if (block is MyObjectBuilder_BatteryBlock battery)
                battery.CurrentStoredPower = 3;
            if (block is MyObjectBuilder_Projector projector)
            {
                projector.KeepProjection = true;
                projector.ProjectedGrids = new List<MyObjectBuilder_CubeGrid>
                {
                    Builder(Sizes[0], 0, false),
                };
            }
            block.Min = new SerializableVector3I(i, 1, 0);
            block.BuiltBy = owner.IdentityId;
            builder.CubeBlocks.Add(block);
        }
        var grid = (MyCubeGrid)MyEntities.CreateFromObjectBuilder(builder, false);
        MyEntities.Add(grid);
        return grid;
    }

    private void ProjectionsClose()
    {
        foreach (var projection in projections)
            ((MyCubeGrid)projection.Target)?.Close();
    }

    // A grid that is merged into another one leaves its blocks there with all their handlers.
    // Compare lists.txt of two runs, with the fix and without it.
    private void Merge()
    {
        grid = Build(4800, 5000);
        var other = Build(4800, 9000);
        int blocks = grid.BlocksCount + other.BlocksCount;
        var merged = grid.MergeGrid_MergeBlock(other, new Vector3I(0, 0, 60), false);
        MyEntities.DeleteRememberedEntities();
        grid = merged ?? grid;
        LongLists();
        Report($"merge: {grid.BlocksCount} of {blocks} blocks, other grid closed: {other.Closed}");
        grid.Close();
        MyEntities.DeleteRememberedEntities();
        grid = null;
    }

    // A client that leaves closes the terminal and the text window it had open.
    private static void ClientLeaves()
    {
        const ulong client = 76561199500000001;
        var station = Build(4800, 5000);
        var panel = station.GetFatBlocks().OfType<MyTextPanel>().Last();
        var terminalUser = AccessTools.FieldRefAccess<MyTerminalBlock, ulong>("m_currentUser");
        var textUser = AccessTools.FieldRefAccess<MyTextPanel, ulong>("m_userId");
        terminalUser(panel) = client;
        textUser(panel) = client;
        var raise = AccessTools.Method(typeof(MyClientCollection), "RaiseClientRemoved");
        void Raise(ulong id) => raise.Invoke(Sync.Clients, new object[] { id });
        Raise(client + 1);
        bool kept = terminalUser(panel) == client && textUser(panel) == client;
        Raise(client);
        Report(
            $"leave: kept for another client: {kept}, "
                + $"closed: terminal {terminalUser(panel) == 0}, text {textUser(panel) == 0}"
        );
        station.Close();
        MyEntities.DeleteRememberedEntities();
    }

    private static void Report(string text) =>
        File.AppendAllText(Path.Combine(Dir, "return.txt"), text + "\n");

    private static string Ms(long stamp) =>
        (stamp * 1000.0 / Stopwatch.Frequency).ToString("F1", CultureInfo.InvariantCulture);

    // What the game holds, for a comparison before the grid was built and after it is gone.
    private static string Held()
    {
        var text = new StringBuilder("entities=" + MyEntities.GetEntities().Count);
        var server = MyMultiplayer.Static?.ReplicationLayer;
        if (server != null)
            foreach (
                string name in new[]
                {
                    "m_networkIDToObject",
                    "m_objectToNetworkID",
                    "m_proxyToTarget",
                    "m_replicableGroups",
                    "m_priorityUpdates",
                }
            )
                text.Append(' ').Append(name).Append('=').Append(Count(server, name));
        text.Append(" bodies=")
            .Append(
                MyPhysics.Clusters.GetList().Cast<Havok.HkWorld>().Sum(w => w.RigidBodies.Count())
            );
        return text.ToString();
    }

    // Every event with an entry per block, among the grid's own objects and the game's statics.
    private string LongLists()
    {
        var found = new SortedSet<string>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance) { grid };
        var queue = new Queue<object>();
        queue.Enqueue(grid);
        void Look(object value, FieldInfo field)
        {
            if (value is Delegate list)
            {
                int count = list.GetInvocationList().Length;
                if (value is not MulticastDelegate || count < 100)
                    return;
                found.Add(
                    $"{field.DeclaringType?.Name}.{field.Name} {count}: "
                        + string.Join(
                            ", ",
                            list.GetInvocationList()
                                .GroupBy(x => x.Method.DeclaringType?.Name + "." + x.Method.Name)
                                .Select(x => x.Key + " x" + x.Count())
                        )
                );
            }
            else if (
                value != null
                && !value.GetType().IsPrimitive
                && value is not (string or Pointer or MemberInfo or MyDefinitionBase)
                && value is not (MyEntity or MySlimBlock)
                && seen.Count < 2_000_000
                && seen.Add(value)
            )
                queue.Enqueue(value);
        }
        const BindingFlags Own =
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly;
        foreach (
            var type in AppDomain
                .CurrentDomain.GetAssemblies()
                .Where(a =>
                    a.GetName().Name is "Sandbox.Game" or "SpaceEngineers.Game" or "VRage.Game"
                )
                .SelectMany(AccessTools.GetTypesFromAssembly)
                .Where(t => !t.ContainsGenericParameters)
        )
        foreach (var field in type.GetFields(Own | BindingFlags.Static))
            if (typeof(Delegate).IsAssignableFrom(field.FieldType))
                Look(field.GetValue(null), field);
        Look(Sync.Clients, null);
        while (queue.Count > 0)
        {
            object item = queue.Dequeue();
            if (item is Array array)
            {
                if (array.Rank == 1 && !array.GetType().GetElementType()!.IsPrimitive)
                    foreach (object element in array)
                        Look(element, null);
                continue;
            }
            if (item.GetType().FullName?.StartsWith("System.Reflection") == true)
                continue;
            for (var type = item.GetType(); type != null; type = type.BaseType)
                foreach (var field in type.GetFields(Own | BindingFlags.Instance))
                    if (!field.FieldType.IsPointer && !field.FieldType.IsByRefLike)
                        Look(field.GetValue(item), field);
        }
        string text = grid.BlocksCount + " blocks\n  " + string.Join("\n  ", found) + "\n";
        File.AppendAllText(Path.Combine(Dir, "lists.txt"), text);
        return text;
    }

    private static string Count(object owner, string name)
    {
        for (var type = owner.GetType(); type != null; type = type.BaseType)
        {
            var field = type.GetField(
                name,
                BindingFlags.Instance
                    | BindingFlags.NonPublic
                    | BindingFlags.Public
                    | BindingFlags.DeclaredOnly
            );
            if (field == null)
                continue;
            object value = field.GetValue(owner);
            object count = value is ICollection collection
                ? collection.Count
                : value?.GetType().GetProperty("Count")?.GetValue(value);
            return count?.ToString() ?? "?";
        }
        return "none";
    }

    // The mix of a real base: four blocks in ten are armor, the others have a part in the
    // conveyor, power, terminal and gyro systems.
    private static MyCubeGrid Build(int blocks, double at, bool projection = false)
    {
        var grid = (MyCubeGrid)
            MyEntities.CreateFromObjectBuilder(Builder(blocks, at, projection), false);
        grid.IsPreview = projection;
        grid.Save = !projection;
        MyEntities.Add(grid);
        return grid;
    }

    private static MyObjectBuilder_CubeGrid Builder(int blocks, double at, bool projection)
    {
        const int side = 40;
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.IsStatic = true;
        builder.IsUnsupportedStation = true;
        builder.CreatePhysics = !projection;
        builder.PersistentFlags = MyPersistentEntityFlags2.InScene;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            new Vector3D(at),
            Vector3.Forward,
            Vector3.Up
        );
        builder.DisplayName = "delete-probe";
        for (int i = 0; i < blocks; i++)
        {
            int layer = i / (side * side);
            var block = (layer == 0 ? 9 : (i % side + 3 * layer) % 10) switch
            {
                0 => Block<MyObjectBuilder_CargoContainer>("LargeBlockSmallContainer"),
                1 => Block<MyObjectBuilder_Reactor>("LargeBlockSmallGenerator"),
                2 => Block<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock"),
                3 => Block<MyObjectBuilder_TextPanel>("LargeTextPanel"),
                4 => Block<MyObjectBuilder_Conveyor>("LargeBlockConveyor"),
                5 => Block<MyObjectBuilder_Gyro>("LargeBlockGyro"),
                _ => Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock"),
            };
            block.Min = new SerializableVector3I(i % side, layer, i / side % side);
            builder.CubeBlocks.Add(block);
        }
        return builder;
    }

    private static MyObjectBuilder_CubeBlock Block<T>(string subtype)
        where T : MyObjectBuilder_CubeBlock, new() =>
        MyObjectBuilderSerializerKeen.CreateNewObject<T>(subtype);
}

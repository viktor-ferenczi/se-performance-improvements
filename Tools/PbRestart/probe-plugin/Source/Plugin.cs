using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Plugins;
using VRage.Scripting;
using VRageMath;

namespace PbRestartProbe;

// Test plugin for the start of scripts on new programmable blocks (DIS-291). Builds PBs from a
// projection in a survival world, and grids with a PB, changes them while their compile is queued,
// and writes to PB_PROBE_DIR/result.tsv which scripts were constructed and which still run.
public class Plugin : IPlugin
{
    private static readonly string Dir = Environment.GetEnvironmentVariable("PB_PROBE_DIR");
    private static readonly string Run = Guid.NewGuid().ToString("N");

    // Cases on a projected PB, in the order of the PBs on the station. "welder" is built by a ship
    // welder, the others by the call the welder makes.
    private static readonly string[] Welded =
    {
        "weld",
        "owners",
        "edit",
        "edit+owner",
        "owner+recompile",
        "off",
        "closed",
        "late owner",
        "running owner",
        "exception",
        "window",
        "restart",
        "yard",
        "yard private",
        "welder",
    };
    private const int WelderX = 40;
    private const int SettleTicks = 600;

    private sealed class Case
    {
        public string Name;
        public long Block;
        public int Made;
        public bool InFlight;
        public string Note = "";
        public string Row;
    }

    private static int mainCompiles;
    private static int workerCompiles;
    private static long compileTicks;
    private static int compileCalls;
    private static long compileMax;

    private readonly List<Case> cases = new();
    private readonly Dictionary<string, int> steps = new();
    private int tick;
    private long owner;
    private long other;
    private MyCubeGrid station;
    private MyProjectorBase projector;
    private MyShipWelder welder;
    private int welded;
    private bool done;

    public void Init(object gameInstance)
    {
        if (Dir == null)
            return;
        Directory.CreateDirectory(Dir);
        var harmony = new Harmony("PbRestartProbe");
        harmony.Patch(
            AccessTools.Method(typeof(MyScriptCompiler), nameof(MyScriptCompiler.Compile)),
            prefix: new HarmonyMethod(typeof(Plugin), nameof(CountCompile))
            {
                priority = Priority.First,
            }
        );
        harmony.Patch(
            AccessTools.Method(typeof(MyProgrammableBlock), "UpdateBeforeSimulation"),
            prefix: new HarmonyMethod(typeof(Plugin), nameof(Window)) { priority = Priority.First }
        );
        harmony.Patch(
            AccessTools.Method(typeof(MyProgrammableBlock), "Compile"),
            prefix: new HarmonyMethod(typeof(Plugin), nameof(Enter)) { priority = Priority.First },
            finalizer: new HarmonyMethod(typeof(Plugin), nameof(Leave)) { priority = Priority.Last }
        );
    }

    private static long window;
    private static long windowOwner;
    private static int windowTick;
    private static int now;
    private static string windowNote = "never";

    // Before the update that starts the compiled script: changes the owner at the last moment
    private static void Window(MyProgrammableBlock __instance)
    {
        if (
            __instance.EntityId == window
            && now >= windowTick + 2
            && __instance.CurrentAssembly != null
            && __instance.m_needsInstantiation
        )
            ChangeInWindow(__instance, "compiled, not started yet");
    }

    private static void ChangeInWindow(MyProgrammableBlock pb, string when)
    {
        window = 0;
        windowNote = $"owner changed {now - windowTick} updates after the weld, {when}";
        pb.ChangeOwner(windowOwner, MyOwnershipShareModeEnum.Faction);
    }

    private static void CountCompile()
    {
        if (Thread.CurrentThread == MySandboxGame.Static.UpdateThread)
            Interlocked.Increment(ref mainCompiles);
        else
            Interlocked.Increment(ref workerCompiles);
    }

    private static void Enter(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void Leave(long __state)
    {
        long spent = Stopwatch.GetTimestamp() - __state;
        compileCalls++;
        compileTicks += spent;
        compileMax = Math.Max(compileMax, spent);
    }

    public void Dispose() { }

    public void Update()
    {
        if (Dir == null || done || MySession.Static?.Ready != true || ++tick < 120)
            return;
        now = tick;
        try
        {
            Step();
        }
        catch (Exception e)
        {
            File.WriteAllText(Path.Combine(Dir, "result.tsv"), "failed: " + e + "\n");
            done = true;
        }
    }

    private void Step()
    {
        if (station == null)
        {
            if (!MySession.Static.SurvivalMode || !MySession.Static.EnableIngameScripts)
                throw new InvalidOperationException("needs a survival world with scripts enabled");
            owner = Sync.Players.CreateNewIdentity("probe owner").IdentityId;
            other = Sync.Players.CreateNewIdentity("probe other").IdentityId;
            BuildStation();
            // Builds its PB as soon as there is a projection
            cases.Add(new Case { Name = "welder", Made = tick });
            return;
        }
        if (projector.ProjectedGrid == null)
        {
            if (tick > 1800)
                throw new InvalidOperationException("the projector does not project");
            return;
        }

        // A few updates between the builds, so each compile has its own place in the queue
        if (welded == 0 && tick < 400)
            return;
        if (welded < Welded.Length - 1)
            Weld(Welded[welded++]);
        else if (welded == Welded.Length - 1)
        {
            welded++;
            Grid("paste", 2000, false);
            Grid("paste+owner", 3000, true);
            Grid("paste+exception", 4000, false);
        }
        foreach (var c in cases.ToArray())
            Later(c);
        if (
            cases.Count > 0
            && cases.All(c =>
                c.Block != 0
                && tick > c.Made + SettleTicks
                && (c.Row != null || !c.Name.StartsWith("paste"))
            )
        )
            Finish();
    }

    // Right after the build, in the same tick, as the weld's own change of the owner
    private void Weld(string name)
    {
        var at = new Vector3I(PbX(Array.IndexOf(Welded, name)), 1, 0);
        var block = Projected(at);
        var check = projector.CanBuild(block, true);
        projector.Build(block, owner, welder.EntityId, true, owner);
        if (station.GetCubeBlock(at)?.FatBlock is not MyProgrammableBlock pb)
            throw new InvalidOperationException(
                $"{name} was not built at {at}: {check}, plates in the welder: "
                    + welder
                        .GetInventory()
                        .GetItemAmount(
                            new MyDefinitionId(typeof(MyObjectBuilder_Component), "SteelPlate")
                        )
            );
        var c = Track(name, pb);
        switch (name)
        {
            case "owners":
                pb.ChangeOwner(other, MyOwnershipShareModeEnum.Faction);
                pb.ChangeOwner(0, MyOwnershipShareModeEnum.None);
                pb.ChangeOwner(owner, MyOwnershipShareModeEnum.Faction);
                break;
            case "edit":
            case "edit+owner":
                ((Sandbox.ModAPI.IMyProgrammableBlock)pb).ProgramData = Program(name, 'E');
                if (name != "edit")
                    pb.ChangeOwner(other, MyOwnershipShareModeEnum.Faction);
                break;
            case "owner+recompile":
                pb.ChangeOwner(other, MyOwnershipShareModeEnum.Faction);
                AccessTools
                    .Method(typeof(MyProgrammableBlock), "Recompile")
                    .Invoke(pb, new object[] { true });
                break;
            case "window":
                window = pb.EntityId;
                windowOwner = other;
                windowTick = tick;
                break;
            case "off":
                pb.Enabled = false;
                break;
            case "closed":
                station.RazeBlock(at);
                break;
        }
    }

    private void Later(Case c)
    {
        if (c.Name == "welder" && c.Block == 0)
        {
            var at = new Vector3I(WelderX, 1, 0);
            if (station.GetCubeBlock(at)?.FatBlock is MyProgrammableBlock built)
            {
                c.Block = built.EntityId;
                c.Made = tick;
            }
            else if (tick > c.Made + 600)
                throw new InvalidOperationException(
                    $"the ship welder built nothing: {projector.CanBuild(Projected(at), true)}, "
                        + $"working {welder.IsWorking}, on {welder.Enabled}, functional {welder.IsFunctional}, "
                        + $"power {welder.ResourceSink.CurrentInputByType(MyResourceDistributorComponent.ElectricityId)} "
                        + $"of {welder.ResourceSink.RequiredInputByType(MyResourceDistributorComponent.ElectricityId)}"
                );
            return;
        }
        if (!MyEntities.TryGetEntityById(c.Block, out MyProgrammableBlock pb))
            return;
        int age = tick - c.Made;
        if (c.Name == "late owner" && age == 3)
        {
            c.InFlight = pb.CurrentAssembly == null;
            pb.ChangeOwner(other, MyOwnershipShareModeEnum.Faction);
        }
        // As a cluster node starts the script of a grid that comes back, with an owner change in the same update
        if (c.Name == "restart" && age == 300)
        {
            c.Note = $"before: {Ran(pb)}";
            pb.m_instance = null;
            pb.CurrentAssembly = null;
            pb.m_needsInstantiation = true;
            pb.NeedsUpdate |= MyEntityUpdateEnum.EACH_FRAME;
            pb.ChangeOwner(other, MyOwnershipShareModeEnum.Faction);
        }
        // Without the worker compiles the script started in the block's first update
        if (c.Name == "window" && window != 0 && age >= 2 && pb.m_instance != null)
            ChangeInWindow(pb, "script started");
        // Welded up in steps, as a shipyard does it, and handed to the customer when it is done
        bool yard = c.Name.StartsWith("yard");
        if (yard && age % 10 == 5 && age < 400 && !pb.SlimBlock.IsFullIntegrity)
        {
            var parts = welder.GetInventory();
            pb.SlimBlock.MoveItemsToConstructionStockpile(parts);
            pb.SlimBlock.IncreaseMountLevel(0.5f, owner, parts);
            steps[c.Name] = steps.TryGetValue(c.Name, out int done) ? done + 1 : 1;
            c.Note =
                $"weld step {steps[c.Name]} at {age}, {pb.SlimBlock.BuildLevelRatio:0.00} built, owner {(pb.OwnerId == owner ? "player" : pb.OwnerId.ToString())} {pb.IDModule?.ShareMode}";
        }
        if (yard && age == 420)
        {
            c.Note +=
                $", before the yard hands it over: {(pb.m_instance == null ? "no script" : "script")}";
            pb.CubeGrid.ChangeOwnerRequest(
                pb.CubeGrid,
                pb,
                owner,
                c.Name == "yard" ? MyOwnershipShareModeEnum.Faction : MyOwnershipShareModeEnum.None
            );
        }
        // Welded up, so that the scripts also run
        if (age == 5 && pb.CubeGrid == station && c.Name != "welder" && !yard)
        {
            var inventory = welder.GetInventory();
            pb.SlimBlock.MoveItemsToConstructionStockpile(inventory);
            pb.SlimBlock.IncreaseMountLevel(100000, owner, inventory);
        }
        if (c.Name == "off" && age == 300)
        {
            c.Note = $"while off: {Ran(pb)}";
            pb.Enabled = true;
        }
        if (c.Name == "running owner" && age == 300)
        {
            c.Note = $"before: {Ran(pb)}";
            pb.ChangeOwner(other, MyOwnershipShareModeEnum.Faction);
        }
        // Grids that come back with their ids, as at a handover between the nodes of a cluster,
        // once their compile, the last one in the queue, is through
        bool decided =
            pb.m_instance != null
            || pb.m_terminationReason != MyProgrammableBlock.ScriptTerminationReason.None;
        if (c.Name.StartsWith("paste") && c.Row == null && (age >= 300 && decided || age >= 1800))
        {
            // The PB that returns has the same id, so this one is reported now
            c.Row = Row(c);
            var builder = (MyObjectBuilder_CubeGrid)pb.CubeGrid.GetObjectBuilder();
            foreach (var b in builder.CubeBlocks.OfType<MyObjectBuilder_MyProgrammableBlock>())
                b.Program = Program("return " + c.Name, 'P');
            c.Row += $" stopped before it came back: {pb.m_instance == null}";
            pb.CubeGrid.Close();
            MyEntities.DeleteRememberedEntities();
            var grid = (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(builder, false);
            if (c.Name != "paste")
                grid.ChangeGridOwnership(owner, MyOwnershipShareModeEnum.Faction);
            var again = grid.GetFatBlocks().OfType<MyProgrammableBlock>().Single();
            again.CustomData = "";
            Track(c.Name.Replace("paste", "return"), again);
        }
    }

    private Case Track(string name, MyProgrammableBlock pb)
    {
        var c = new Case
        {
            Name = name,
            Block = pb.EntityId,
            Made = tick,
            InFlight = pb.CurrentAssembly == null,
        };
        cases.Add(c);
        return c;
    }

    private void Finish()
    {
        done = true;
        var text = new StringBuilder("case\tscript\tconstructed\tqueued\treason\ttext\tnote\n");
        foreach (var c in cases)
        {
            text.Append(c.Row ?? Row(c)).Append('\n');
        }
        text.Append("# compiles started on the game thread: ").Append(mainCompiles);
        text.Append(", on workers: ").Append(workerCompiles).Append('\n');
        text.Append("# MyProgrammableBlock.Compile: ").Append(compileCalls).Append(" calls, ");
        text.Append(Ms(compileTicks)).Append(" ms in total, longest ").Append(Ms(compileMax));
        text.Append(" ms\ndone\n");
        File.WriteAllText(Path.Combine(Dir, "result.tsv"), text.ToString());
    }

    private static string Row(Case c)
    {
        if (!MyEntities.TryGetEntityById(c.Block, out MyProgrammableBlock pb))
            return $"{c.Name}\tgone\t-\t{c.InFlight}\t-\t-\t";
        string state =
            pb.m_instance == null ? "stopped"
            : pb.CustomData.Contains('m') ? "runs"
            : "made, never ran";
        if (c.Name == "window")
            c.Note = windowNote;
        string line = pb.DetailedInfo.ToString().Split('\n')[0].Trim();
        return $"{c.Name}\t{state}\t{Ran(pb)}\t{c.InFlight}\t{pb.m_terminationReason}\t{line}\t{c.Note}";
    }

    // Constructor runs as P (projected program) or E (edited program)
    private static string Ran(MyProgrammableBlock pb)
    {
        string made = new string(pb.CustomData.Where(char.IsUpper).ToArray());
        return made.Length == 0 ? "-" : made;
    }

    private static string Ms(long stamp) =>
        (stamp * 1000.0 / Stopwatch.Frequency).ToString("F1", CultureInfo.InvariantCulture);

    private static int PbX(int index) => Welded[index] == "welder" ? WelderX : 4 + 2 * index;

    private MySlimBlock Projected(Vector3I at)
    {
        var preview = projector.ProjectedGrid;
        return preview.GetCubeBlock(preview.WorldToGridInteger(station.GridIntegerToWorld(at)))
            ?? throw new InvalidOperationException(
                $"no projected block at {at}, only at "
                    + string.Join(
                        " ",
                        preview
                            .GetBlocks()
                            .Select(b =>
                                station.WorldToGridInteger(preview.GridIntegerToWorld(b.Position))
                            )
                    )
            );
    }

    // Different in every run and case, so no cache has it, and long enough to stay queued a while
    private static string Program(string name, char mark)
    {
        var text = new StringBuilder();
        text.Append("// ").Append(Run).Append(' ').Append(name).Append('\n');
        text.Append("int n; public Program() { Me.CustomData += \"").Append(mark);
        text.Append("\"; Runtime.UpdateFrequency = UpdateFrequency.Update1; }\n");
        text.Append("public void Main(string a, UpdateType t) { ");
        if (name.EndsWith("exception"))
            text.Append("if (n == 5) throw new Exception(\"probe\"); ");
        text.Append("if (n++ < 20) Me.CustomData += \"m\"; Echo(\"run \" + n); }\n");
        for (int i = 0; i < 400; i++)
            text.Append($"double F{i}(double x) {{ return Math.Sin(x + {i}) * n; }}\n");
        return text.ToString();
    }

    private void BuildStation()
    {
        var builder = NewGrid("pb-restart-station", 0);
        for (int x = 0; x <= WelderX + 1; x++)
            builder.CubeBlocks.Add(
                Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", new Vector3I(x, 0, 0))
            );
        builder.CubeBlocks.Add(Battery(new Vector3I(1, 1, 0)));
        builder.CubeBlocks.Add(Battery(new Vector3I(2, 1, 0)));

        // Behind the last PB, pointing at it
        var tool = Block<MyObjectBuilder_ShipWelder>(
            "LargeShipWelder",
            new Vector3I(WelderX, 1, 1)
        );
        tool.Enabled = true;
        tool.UseConveyorSystem = false;
        builder.CubeBlocks.Add(tool);

        var projection = NewGrid("pb-restart-projection", 0);
        for (int i = 0; i < Welded.Length; i++)
            projection.CubeBlocks.Add(Pb(Welded[i], new Vector3I(PbX(i), 1, 0), 0));
        var source = Block<MyObjectBuilder_Projector>("LargeProjector", new Vector3I(0, 1, 0));
        source.ProjectedGrids = new List<MyObjectBuilder_CubeGrid> { projection };
        // The first projected block goes to the projector's place minus the offset
        source.ProjectionOffset = new Vector3I(-PbX(0), 0, 0);
        source.KeepProjection = true;
        builder.CubeBlocks.Add(source);

        station = (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(builder, false);
        projector = station.GetFatBlocks().OfType<MyProjectorBase>().Single();
        welder = station.GetFatBlocks().OfType<MyShipWelder>().Single();
        var inventory = welder.GetInventory();
        foreach (
            string part in new[]
            {
                "SteelPlate",
                "Construction",
                "LargeTube",
                "Motor",
                "Display",
                "Computer",
            }
        )
            inventory.AddItems(
                part == "SteelPlate" ? 300 : 60,
                MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Component>(part)
            );
    }

    private void Grid(string name, double at, bool changeOwner)
    {
        var builder = NewGrid(name, at);
        builder.CubeBlocks.Add(
            Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", new Vector3I(0, 0, 0))
        );
        builder.CubeBlocks.Add(
            Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", new Vector3I(1, 0, 0))
        );
        builder.CubeBlocks.Add(Battery(new Vector3I(0, 1, 0)));
        builder.CubeBlocks.Add(Pb(name, new Vector3I(1, 1, 0), owner));
        var grid = (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(builder, false);
        if (changeOwner)
            grid.ChangeGridOwnership(other, MyOwnershipShareModeEnum.Faction);
        Track(name, grid.GetFatBlocks().OfType<MyProgrammableBlock>().Single());
    }

    private static MyObjectBuilder_CubeGrid NewGrid(string name, double at)
    {
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.IsStatic = true;
        builder.IsUnsupportedStation = true;
        builder.PersistentFlags = MyPersistentEntityFlags2.InScene;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            new Vector3D(at),
            Vector3.Forward,
            Vector3.Up
        );
        builder.DisplayName = name;
        return builder;
    }

    private MyObjectBuilder_CubeBlock Battery(Vector3I at)
    {
        var block = Block<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock", at);
        block.CurrentStoredPower = 3;
        block.MaxStoredPower = 3;
        return block;
    }

    private MyObjectBuilder_CubeBlock Pb(string name, Vector3I at, long blockOwner)
    {
        var block = Block<MyObjectBuilder_MyProgrammableBlock>("LargeProgrammableBlock", at);
        block.Program = Program(name, 'P');
        block.Owner = blockOwner;
        return block;
    }

    private T Block<T>(string subtype, Vector3I at)
        where T : MyObjectBuilder_CubeBlock, new()
    {
        var block = MyObjectBuilderSerializerKeen.CreateNewObject<T>(subtype);
        block.Min = at;
        block.Owner = owner;
        block.BuiltBy = owner;
        block.ShareMode = MyOwnershipShareModeEnum.Faction;
        return block;
    }
}

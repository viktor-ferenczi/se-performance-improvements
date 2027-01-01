using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using Sandbox.Game.GameSystems.Conveyors;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRageMath;
using Direction = VRageMath.Base6Directions.Direction;
using IMyMechanical = Sandbox.ModAPI.Ingame.IMyMechanicalConnectionBlock;

namespace ConveyorProbe;

// Regression check of the reachability cache of FixConveyor (SE-3430), with CONVEYOR_PROBE_BREAKS=1.
// Each case builds two connected containers, asks for the pair once so the answer is cached, then
// ends the connection in one way. The last cases join two containers instead.
// MyGridConveyorSystem.Reachable, which the cache answers, has to agree with a search over the
// network, which it doesn't, at the start and at the end of every tick around the break and 5 s
// later. Asking at both ends matters, since the game cuts some lines
// only on the tick after the damage, when the cache may have been filled again. Writes breaks.log.
internal static class BreakCheck
{
    private const int TicksAfter = 30;
    private const float Cell = 2.5f;

    private static Case asking;
    private static int asked;
    private static int wrong;

    private class Case
    {
        public string Name;
        public MyCubeGrid Base;
        public MyCubeGrid Top;
        public MyCubeBlock From;
        public MyCubeBlock To;

        // Whether the containers are connected before the change
        public bool Before = true;

        // Ends or makes the connection. Called every tick until it returns true
        public Func<Case, bool> Break;

        // What the search has to say at the end, null where the game keeps the connection
        public bool? Connected;

        public MyCubeBlock Block(Vector3I position) => Base.GetCubeBlock(position).FatBlock;
    }

    private static readonly Vector3I Middle = new(3, 1, 1);
    private static readonly Vector3I BaseTop = new(1, 3, 1);

    private static IEnumerable<(string, Func<Case>)> Cases()
    {
        yield return ("tube damaged", () => Line(Tube(), true, c => Damage(c, Middle), false));
        yield return ("tube ground down", () => Line(Tube(), true, c => Grind(c, Middle), false));
        yield return ("tube removed", () => Line(Tube(), true, c => Remove(c.Base, Middle), false));
        yield return ("grid split", () => Line(Tube(), false, c => Remove(c.Base, Middle), false));
        yield return ("grid split, halves still linked", SplitLinked);
        yield return (
            "junction damaged",
            () => Line(Junction(), true, c => Damage(c, Middle), false)
        );
        yield return (
            "junction removed",
            () => Line(Junction(), true, c => Remove(c.Base, Middle), false)
        );
        yield return ("sorter damaged", () => Line(Sorter(), true, c => Damage(c, Middle), false));
        yield return (
            "sorter switched off",
            () => Line(Sorter(), true, c => SwitchOff(c.Block(Middle)), null)
        );
        foreach (
            var (name, lower, upper) in new[]
            {
                ("piston", "PistonBase/LargePistonBase", "PistonTop/LargePistonTop"),
                (
                    "rotor",
                    "MotorAdvancedStator/LargeAdvancedStator",
                    "MotorAdvancedRotor/LargeAdvancedRotor"
                ),
            }
        )
        {
            yield return ($"{name} detached", () => Mechanical(lower, upper, false, Detach, false));
            yield return (
                $"{name} detached, grids still linked",
                () => Mechanical(lower, upper, true, Detach, false)
            );
            yield return (
                $"{name} top removed, grids still linked",
                () => Mechanical(lower, upper, true, c => Remove(c.Top, Vector3I.Zero), false)
            );
            yield return (
                $"{name} switched off",
                () => Mechanical(lower, upper, false, c => SwitchOff(c.Block(BaseTop)), null)
            );
        }
        yield return ("connector disconnected", () => Connector(c => Disconnect(c), false));
        yield return (
            "connector switched off",
            () => Connector(c => SwitchOff(c.Block(Middle)), null)
        );

        // The other way: a block that joins two lines makes the game merge them
        yield return ("tube placed", () => Gap(c => Place(c, 1f)));
        yield return ("tube placed and welded", () => Gap(c => Place(c, 0.1f) && Weld(c, Middle)));
        yield return (
            "junction placed and welded",
            () => Gap(c => Place(c, 0.1f, Junction()) && Weld(c, Middle))
        );
    }

    // Pairs asked in both directions (SE-3432), which a sorter between them lets through only one
    // way. The last ones are on two grids
    private static IEnumerable<(string, Func<Case>)> Pairs()
    {
        yield return ("junction", () => Line(Junction(), true, null, true));
        yield return ("sorter", () => Line(Sorter(), true, null, true));
        yield return ("nothing", () => Gap(null));
        yield return ("connector", () => Connector(null, true));
        yield return ("connector in trading mode", () => Connector(null, true, true));
        yield return ("connector, not connected", () => Connector(null, false));
    }

    // What both Reachable overloads answer compared with the searches they stand for. The first
    // question after a clear fills the cache, the later ones are answered from it
    private static string AskBothWays(Case c, bool backFirst)
    {
        var a = (IMyConveyorEndpointBlock)(backFirst ? c.To : c.From);
        var b = (IMyConveyorEndpointBlock)(backFirst ? c.From : c.To);
        var item = MyDefinitionId.Parse("MyObjectBuilder_Ingot/Iron");
        var answers = new List<string>();
        void Compare(string what, bool search, bool reachable) =>
            answers.Add($"{what} {reachable}{(search == reachable ? "" : " WRONG")}");

        // Flagging the network for recomputation clears the cache
        foreach (var grid in new[] { c.From.CubeGrid, c.To.CubeGrid })
            grid.GridSystems.ConveyorSystem.FlagForRecomputation();
        foreach (var (from, to) in new[] { (a, b), (b, a), (a, b) })
        {
            var way = from.ConveyorEndpoint == End(c.From) ? "there" : "back";
            Compare(
                way,
                Search(from.ConveyorEndpoint, to.ConveyorEndpoint),
                MyGridConveyorSystem.Reachable(from.ConveyorEndpoint, to.ConveyorEndpoint)
            );
            var found = new List<IMyConveyorEndpoint>();
            MyGridConveyorSystem.AppendReachableEndpoints(from, 0, found, item);
            Compare(
                way + " with item",
                found.Contains(to.ConveyorEndpoint),
                MyGridConveyorSystem.Reachable(from, to, 0, item)
            );
        }
        return string.Join(", ", answers);
    }

    // Yields the ticks to wait
    public static IEnumerator<int> Run(string dir)
    {
        void Log(string text) => File.AppendAllText(Path.Combine(dir, "breaks.log"), text + "\n");

        foreach (var (name, create) in Cases())
        {
            Case c = null;
            try
            {
                c = create();
            }
            catch (Exception e)
            {
                Log($"FAIL {name}: {e}");
            }
            if (c == null)
                continue;
            yield return 300;

            if (c.Top != null && c.Block(Middle) is MyShipConnector connector)
            {
                connector.TryConnect();
                yield return 120;
            }

            // The first query fills the cache, the second is answered from it
            var first = Reachable(c);
            if (Search(c) != c.Before || first != c.Before || Reachable(c) != c.Before)
            {
                Log(
                    $"FAIL {name}: connected should be {c.Before} before the break (search {Search(c)}, Reachable {Reachable(c)})"
                );
                Close(c);
                yield return 60;
                continue;
            }

            asked = wrong = 0;
            var ticks = 0;
            var broken = false;
            for (var after = 0; after < TicksAfter && ticks < 600; ticks++)
            {
                if (!broken)
                    broken = c.Break(c);
                else
                    after++;
                asking = c;
                Ask();
                yield return 1;
            }
            asking = null;
            yield return 300;
            var connected = Search(c);
            var reachable = Reachable(c);
            var pass =
                broken
                && wrong == 0
                && connected == reachable
                && connected == (c.Connected ?? connected);
            Log(
                $"{(pass ? "PASS" : "FAIL")} {name}: {wrong} of {asked} answers wrong, "
                    + $"5 s later connected {connected}, Reachable {reachable}"
                    + (broken ? "" : ", never broken")
            );
            Close(c);
            yield return 60;
        }

        foreach (var (name, create) in Pairs())
        {
            var c = create();
            yield return 300;
            if (c.Connected == true && c.Top != null)
            {
                ((MyShipConnector)c.Block(Middle)).TryConnect();
                yield return 120;
            }
            foreach (var backFirst in new[] { false, true })
            {
                var answers = AskBothWays(c, backFirst);
                var setup = Search(c) == (c.Before && c.Connected == true);
                Log(
                    $"{(setup && !answers.Contains("WRONG") ? "PASS" : "FAIL")} both ways, {name}: {answers}"
                        + (setup ? "" : ", not set up as meant")
                );
            }
            Close(c);
            yield return 60;
        }
        Log("done");
    }

    // Called after MySession.Update as well
    public static void Ask()
    {
        if (asking == null)
            return;
        asked++;
        if (Search(asking) != Reachable(asking))
            wrong++;
    }

    private static IMyConveyorEndpoint End(MyCubeBlock block) =>
        ((IMyConveyorEndpointBlock)block).ConveyorEndpoint;

    private static bool Search(Case c) => Search(End(c.From), End(c.To));

    private static bool Search(IMyConveyorEndpoint from, IMyConveyorEndpoint to)
    {
        var found = new List<IMyConveyorEndpoint>();
        MyGridConveyorSystem.FindReachable(from, found);
        return found.Contains(to);
    }

    private static bool Reachable(Case c) => MyGridConveyorSystem.Reachable(End(c.From), End(c.To));

    private static void Close(Case c)
    {
        foreach (var grid in new[] { c.From.CubeGrid, c.To.CubeGrid, c.Base, c.Top }.Distinct())
            grid?.Close();
    }

    // Breaks

    private static bool Damage(Case c, Vector3I position)
    {
        var block = c.Base.GetCubeBlock(position);
        if (!block.FatBlock.IsFunctional)
            return true;
        block.DoDamage(block.MaxIntegrity * 0.1f, MyDamageType.Bullet);
        return false;
    }

    private static bool Grind(Case c, Vector3I position)
    {
        var block = c.Base.GetCubeBlock(position);
        if (!block.FatBlock.IsFunctional)
            return true;
        block.DecreaseMountLevelToDesiredRatio(block.Integrity / block.MaxIntegrity - 0.1f, null);
        return false;
    }

    // Places the block once, later calls leave it alone
    private static bool Place(Case c, float integrity, MyObjectBuilder_CubeBlock block = null)
    {
        if (c.Base.GetCubeBlock(Middle) != null)
            return true;
        block ??= Tube();
        block.IntegrityPercent = block.BuildPercent = integrity;
        ((VRage.Game.ModAPI.IMyCubeGrid)c.Base).AddBlock(block, false);
        return integrity >= 1f;
    }

    private static bool Weld(Case c, Vector3I position)
    {
        var block = c.Base.GetCubeBlock(position);
        if (block.FatBlock.IsFunctional)
            return true;
        ((VRage.Game.ModAPI.IMySlimBlock)block).IncreaseMountLevel(
            block.MaxIntegrity * 0.1f,
            0,
            null,
            0,
            true
        );
        return block.FatBlock.IsFunctional;
    }

    private static bool Remove(MyCubeGrid grid, Vector3I position)
    {
        grid.RemoveBlock(grid.GetCubeBlock(position), true);
        return true;
    }

    private static bool SwitchOff(MyCubeBlock block)
    {
        ((MyFunctionalBlock)block).Enabled = false;
        return true;
    }

    private static bool Detach(Case c)
    {
        ((IMyMechanical)c.Block(BaseTop)).Detach();
        return !((IMyMechanical)c.Block(BaseTop)).IsAttached;
    }

    private static bool Disconnect(Case c)
    {
        ((MyShipConnector)c.Block(Middle)).TryDisconnect();
        return true;
    }

    // Worlds. All positions are the min corner of the block in its grid

    private static MyObjectBuilder_CubeBlock Tube() =>
        Block("ConveyorConnector/ConveyorTube", Middle, Direction.Forward, Direction.Right);

    private static MyObjectBuilder_CubeBlock Junction() =>
        Block("Conveyor/LargeBlockConveyor", Middle);

    private static MyObjectBuilder_CubeBlock Sorter() =>
        Block("ConveyorSorter/LargeBlockConveyorSorter", Middle, Direction.Right, Direction.Up);

    // Container, one block, container. The bridge keeps it one grid without the middle block
    private static Case Line(
        MyObjectBuilder_CubeBlock middle,
        bool bridge,
        Func<Case, bool> end,
        bool? connected
    )
    {
        var blocks = TwoContainers(middle);
        if (bridge)
            for (var x = 1; x <= 5; x++)
                blocks.Add(Armor(new Vector3I(x, 3, 1)));
        var grid = Grid(blocks, Vector3D.Zero, true);
        return new Case
        {
            Base = grid,
            From = grid.GetCubeBlock(Vector3I.One).FatBlock,
            To = grid.GetCubeBlock(new Vector3I(5, 1, 1)).FatBlock,
            Break = end,
            Connected = connected,
        };
    }

    // Two containers on one grid without the block between them
    private static Case Gap(Func<Case, bool> join)
    {
        var c = Line(Tube(), true, join, true);
        c.Base.RemoveBlock(c.Base.GetCubeBlock(Middle), true);
        c.Before = false;
        return c;
    }

    // Both containers carry a piston and the piston tops share a grid, so the two halves stay in
    // one logical group after the split
    private static Case SplitLinked()
    {
        var c = Linked(
            "PistonBase/LargePistonBase",
            "PistonTop/LargePistonTop",
            Tube(),
            Enumerable.Range(0, 5).Select(x => Armor(new Vector3I(x, 1, 0))),
            true
        );
        c.To = c.Base.GetCubeBlock(new Vector3I(5, 1, 1)).FatBlock;
        c.Break = x => Remove(x.Base, Middle);
        c.Connected = false;
        return c;
    }

    // From a container through a piston or rotor to a container on the top grid. With linked,
    // a second one without conveyors keeps the grids in one logical group
    private static Case Mechanical(
        string lower,
        string upper,
        bool linked,
        Func<Case, bool> end,
        bool? connected
    )
    {
        var top = new List<MyObjectBuilder_CubeBlock> { Container(new Vector3I(-1, 1, -1)) };
        if (linked)
        {
            for (var x = 2; x <= 4; x++)
                top.Add(Armor(new Vector3I(x, 2, 0)));
            top.Add(Armor(new Vector3I(4, 1, 0)));
        }
        var c = Linked(lower, upper, Armor(Middle), top, linked);
        c.To = c.Top.GetCubeBlock(new Vector3I(0, 2, 0)).FatBlock;
        c.Break = end;
        c.Connected = connected;
        return c;
    }

    private static Case Linked(
        string lower,
        string upper,
        MyObjectBuilder_CubeBlock middle,
        IEnumerable<MyObjectBuilder_CubeBlock> topBlocks,
        bool second
    )
    {
        var blocks = TwoContainers(middle);
        var top = topBlocks.ToList();
        for (var i = 0; i < (second ? 2 : 1); i++)
        {
            var upperBlock = Block(upper, new Vector3I(4 * i, 0, 0));
            upperBlock.EntityId = MyEntityIdentifier.AllocateId();
            top.Add(upperBlock);
            var lowerBlock = (MyObjectBuilder_MechanicalConnectionBlock)Block(
                lower,
                BaseTop + new Vector3I(4 * i, 0, 0)
            );
            lowerBlock.TopBlockId = upperBlock.EntityId;
            blocks.Add(lowerBlock);
        }
        var topGrid = Grid(top, new Vector3D(1, 5, 1) * Cell, false);
        var baseGrid = Grid(blocks, Vector3D.Zero, true);
        return new Case
        {
            Base = baseGrid,
            Top = topGrid,
            From = baseGrid.GetCubeBlock(Vector3I.One).FatBlock,
        };
    }

    private static Case Connector(Func<Case, bool> end, bool? connected, bool trading = false)
    {
        var connector = (MyObjectBuilder_ShipConnector)Block(
            "ShipConnector/Connector",
            Middle,
            Direction.Right,
            Direction.Up
        );
        connector.TradingEnabled = trading;
        var left = Grid(
            new List<MyObjectBuilder_CubeBlock>
            {
                Container(Vector3I.Zero),
                Battery(new Vector3I(1, 1, 3)),
                connector,
            },
            Vector3D.Zero,
            true
        );
        var right = Grid(
            new List<MyObjectBuilder_CubeBlock>
            {
                Container(Vector3I.Zero),
                Battery(new Vector3I(1, 1, 3)),
                Block(
                    "ShipConnector/Connector",
                    new Vector3I(-1, 1, 1),
                    Direction.Left,
                    Direction.Up
                ),
            },
            new Vector3D(5 * Cell + 0.1, 0, 0),
            false
        );
        return new Case
        {
            Base = left,
            Top = right,
            From = left.GetCubeBlock(Vector3I.One).FatBlock,
            To = right.GetCubeBlock(Vector3I.One).FatBlock,
            Break = end,
            Connected = connected,
        };
    }

    private static List<MyObjectBuilder_CubeBlock> TwoContainers(
        MyObjectBuilder_CubeBlock middle
    ) =>
        new()
        {
            Container(Vector3I.Zero),
            middle,
            Container(new Vector3I(4, 0, 0)),
            Battery(new Vector3I(1, 1, 3)),
            Battery(new Vector3I(5, 1, 3)),
        };

    private static MyObjectBuilder_CubeBlock Container(Vector3I min) =>
        Block("CargoContainer/LargeBlockLargeContainer", min);

    private static MyObjectBuilder_CubeBlock Armor(Vector3I min) =>
        Block("CubeBlock/LargeBlockArmorBlock", min);

    private static MyObjectBuilder_CubeBlock Battery(Vector3I min)
    {
        var battery = (MyObjectBuilder_BatteryBlock)Block(
            "BatteryBlock/LargeBlockBatteryBlock",
            min
        );
        battery.CurrentStoredPower = 3;
        battery.Enabled = true;
        battery.ProducerEnabled = true;
        return battery;
    }

    private static MyCubeGrid Grid(
        List<MyObjectBuilder_CubeBlock> blocks,
        Vector3D offset,
        bool isStatic
    )
    {
        var builder = new MyObjectBuilder_CubeGrid
        {
            GridSizeEnum = MyCubeSize.Large,
            IsStatic = isStatic,
            PersistentFlags = MyPersistentEntityFlags2.Enabled | MyPersistentEntityFlags2.InScene,
            PositionAndOrientation = new MyPositionAndOrientation(
                new Vector3D(0, 5000, 0) + offset,
                Vector3.Forward,
                Vector3.Up
            ),
        };
        builder.CubeBlocks.AddRange(blocks);
        return (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(builder, false);
    }

    private static MyObjectBuilder_CubeBlock Block(
        string id,
        Vector3I min,
        Direction forward = Direction.Forward,
        Direction up = Direction.Up
    )
    {
        var parts = id.Split('/');
        var block = (MyObjectBuilder_CubeBlock)
            MyObjectBuilderSerializer.CreateNewObject(
                MyObjectBuilderType.Parse("MyObjectBuilder_" + parts[0]),
                parts[1]
            );
        block.Min = min;
        block.BlockOrientation = new SerializableBlockOrientation(forward, up);
        return block;
    }
}

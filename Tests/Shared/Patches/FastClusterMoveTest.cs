#if GAME_BIN64
using System;
using System.Collections.Generic;
using System.Linq;
using Shared.Patches;
using VRageMath;
using VRageMath.Spatial;
using Xunit;

namespace Tests.Shared.Patches;

// FastClusterMove on the game's own MyClusterTree, without Havok: the cluster callbacks only.
// A crowd of 60 bodies within 15 km of the origin (the Moon node of SE-2505, scaled down) and a
// ship at 16 km with a subpart body in its box. The ship flies 10 s at 10 km/s, one MoveObject
// per frame for each of its bodies, as MyPhysicsBody reports them.
public class FastClusterMoveTest
{
    private sealed class Body : MyClusterTree.IMyActivationHandler
    {
        public int Activations;
        public List<string> BatchEvents;
        public bool Static;
        public bool IsStaticForCluster => Static;

        public void Activate(object userData, ulong clusterObjectId) => Activations++;

        public void Deactivate(object userData) { }

        public void ActivateBatch(object userData, ulong clusterObjectId)
        {
            Activations++;
            BatchEvents?.Add("add");
        }

        public void DeactivateBatch(object userData) => BatchEvents?.Add("remove");

        public void FinishAddBatch() => BatchEvents?.Add("finish add");

        public void FinishRemoveBatch(object userData) => BatchEvents?.Add("finish remove");
    }

    private static readonly Vector3D Half = new Vector3D(15);

    private sealed class Flight
    {
        public readonly MyClusterTree Tree = new MyClusterTree(null, false)
        {
            OnClusterCreated = (id, box) => new object(),
            OnClusterRemoved = (data, id) => { },
            OnFinishBatch = data => { },
        };
        public readonly List<(ulong Id, Body Body)> Crowd = new List<(ulong, Body)>();
        public ulong Ship,
            Subpart;
        public long Frame;

        public Flight(Vector3D start)
        {
            FastClusterMove.Reset();
            var random = new Random(2505);
            for (var i = 0; i < 60; i++)
            {
                var at =
                    new Vector3D(
                        random.NextDouble() - 0.5,
                        random.NextDouble() - 0.5,
                        random.NextDouble() - 0.5
                    ) * 30000;
                if (at.Length() > 15000)
                    at *= 15000 / at.Length();
                var body = new Body();
                Crowd.Add(
                    (
                        Tree.AddObject(
                            new BoundingBoxD(at - 20, at + 20),
                            body,
                            null,
                            "crowd",
                            i,
                            false
                        ),
                        body
                    )
                );
            }
            Ship = Tree.AddObject(
                new BoundingBoxD(start - Half, start + Half),
                new Body(),
                null,
                "ship",
                1000,
                false
            );
            Subpart = Tree.AddObject(
                new BoundingBoxD(start - Half, start + Half),
                new Body(),
                null,
                "subpart",
                1001,
                false
            );
        }

        // A static body (an asteroid's voxels) of SIZE meters at AT, in the static tree
        public ulong AddAsteroid(Vector3D at, double size) =>
            Tree.AddObject(
                new BoundingBoxD(at - size / 2, at + size / 2),
                new Body { Static = true },
                null,
                "asteroid",
                2000,
                false
            );

        public HashSet<ulong> FastGroup(Vector3D at)
        {
            var group = new HashSet<ulong> { Ship, Subpart };
            for (int tick = 0; tick <= FastClusterMove.TickSteps; tick++)
                foreach (var id in group)
                    FastClusterMove.StepTeleport(
                        Tree,
                        Tree.m_objectsData[id].EntityId,
                        at + Out * tick / 60,
                        tick,
                        1000
                    );
            return group;
        }

        public int CrowdActivations => Crowd.Sum(x => x.Body.Activations);

        public MyClusterTree.MyCluster ClusterOf(ulong id) => Tree.m_objectsData[id].Cluster;

        public bool ShipWithCrowd => Crowd.Any(x => ClusterOf(x.Id) == ClusterOf(Ship));

        // Moves the ship and its subpart by VELOCITY for SECONDS; fix=false is the game alone
        public Vector3D Fly(Vector3D from, Vector3D velocity, double seconds, bool fix)
        {
            var at = from;
            for (var f = 1; f <= seconds * 60; f++)
            {
                Frame++;
                at = from + velocity * f / 60.0;
                var box = new BoundingBoxD(at - Half, at + Half);
                foreach (var id in new[] { Ship, Subpart })
                    if (!(fix && FastClusterMove.TryMove(Tree, id, box, Frame, 1000, out _)))
                        Tree.MoveObject(id, box, velocity);
            }
            return at;
        }

        // Moves the ship and its subpart by VELOCITY for SECONDS with a teleport per frame, the way
        // Trade Lanes drives a lane ride (SE-2521). The game's MyCubeGrid.Teleport takes the bodies
        // out of the tree and adds them back (EnsureClusterSpace, then AddObject); with the fix, a
        // grid that reads fast is moved instead (SetWorldMatrix, physics on: MoveObject).
        public Vector3D Teleport(
            Vector3D from,
            Vector3D velocity,
            double seconds,
            bool fix,
            bool awake = false
        )
        {
            var at = from;
            for (var f = 1; f <= seconds * 60; f++)
            {
                Frame++;
                if (awake)
                {
                    // Havok reports an active grid's current position before Trade Lanes advances it
                    // in UpdateAfterSimulation. The physics step suppresses reorders during this pass.
                    Tree.SuppressClusterReorder = true;
                    var currentBox = new BoundingBoxD(at - Half, at + Half);
                    foreach (var id in new[] { Ship, Subpart })
                    {
                        if (
                            !(
                                fix
                                && FastClusterMove.TryMove(Tree, id, currentBox, Frame, 1000, out _)
                            )
                        )
                            Tree.MoveObject(id, currentBox, Vector3.Zero);
                    }
                    Tree.SuppressClusterReorder = false;
                }
                at = from + velocity * f / 60.0;
                var box = new BoundingBoxD(at - Half, at + Half);
                var fast = false;
                if (fix)
                    foreach (var entity in new long[] { 1000, 1001 })
                        fast |= FastClusterMove.StepTeleport(Tree, entity, at, Frame, 1000);
                if (
                    fast
                    && FastClusterMove.ShouldMoveTeleport(
                        Tree,
                        new HashSet<ulong> { Ship, Subpart },
                        velocity / 60
                    )
                )
                {
                    foreach (var id in new[] { Ship, Subpart })
                        if (!FastClusterMove.TryMove(Tree, id, box, Frame, 1000, out _))
                            Tree.MoveObject(id, box, velocity);
                    continue;
                }
                Tree.RemoveObject(Subpart);
                Tree.RemoveObject(Ship);
                Tree.EnsureClusterSpace(box.GetInflated(MyClusterTree.MinimumDistanceFromBorder));
                Ship = Tree.AddObject(box, new Body(), null, "ship", 1000, false);
                Subpart = Tree.AddObject(box, new Body(), null, "subpart", 1001, false);
            }
            return at;
        }
    }

    private static readonly Vector3D Out = new Vector3D(10000, 0, 0);

    [Fact]
    public void GameReordersTheCrowd()
    {
        var flight = new Flight(new Vector3D(16000, 0, 0));
        var before = flight.CrowdActivations;
        flight.Fly(new Vector3D(16000, 0, 0), Out, 10, fix: false);
        Assert.True(flight.CrowdActivations > before, "known positive: the game re-adds the crowd");
    }

    [Fact]
    public void DepartureLeavesTheCrowdAlone()
    {
        var flight = new Flight(new Vector3D(16000, 0, 0));
        var crowdCluster = flight.ClusterOf(flight.Crowd[0].Id);
        var before = flight.CrowdActivations;
        flight.Fly(new Vector3D(16000, 0, 0), Out, 10, fix: true);
        Assert.Equal(before, flight.CrowdActivations);
        Assert.All(flight.Crowd, x => Assert.Same(crowdCluster, flight.ClusterOf(x.Id)));
        Assert.Same(flight.ClusterOf(flight.Ship), flight.ClusterOf(flight.Subpart));
        Assert.False(flight.ShipWithCrowd);
    }

    [Fact]
    public void CarriedBodiesCompleteBothWorldBatchesTogether()
    {
        var at = new Vector3D(16000, 0, 0);
        var flight = new Flight(at);
        var events = new List<string>();
        var source = flight.ClusterOf(flight.Ship).UserData;
        foreach (var id in new[] { flight.Ship, flight.Subpart })
            ((Body)flight.Tree.m_objectsData[id].ActivationHandler).BatchEvents = events;
        flight.Tree.OnFinishBatch = world =>
            events.Add(world == source ? "flush source" : "flush destination");

        for (var tick = 0; tick < 120 && events.Count == 0; tick++)
            at = flight.Fly(at, Out, 1 / 60.0, fix: true);

        Assert.Equal(
            new[]
            {
                "remove",
                "remove",
                "finish remove",
                "finish remove",
                "flush source",
                "add",
                "add",
                "flush destination",
                "finish add",
                "finish add",
            },
            events
        );
        Assert.Same(flight.ClusterOf(flight.Ship), flight.ClusterOf(flight.Subpart));
    }

    [Fact]
    public void PassingThroughLeavesTheCrowdAlone()
    {
        // From 116 km out through the crowd and 30 km past it, at 10 km/s: what moves a ship that
        // fast checks its own collisions, so the crowd is not touched.
        var flight = new Flight(new Vector3D(116000, 0, 0));
        var before = flight.CrowdActivations;
        flight.Fly(new Vector3D(116000, 0, 0), -Out, 14.6, fix: true);
        Assert.Equal(before, flight.CrowdActivations);
        Assert.False(flight.ShipWithCrowd);
    }

    [Fact]
    public void StoppingInTheCrowdJoinsIt()
    {
        var flight = new Flight(new Vector3D(116000, 0, 0));
        var at = flight.Fly(new Vector3D(116000, 0, 0), -Out, 10, fix: true);
        Assert.False(flight.ShipWithCrowd);
        flight.Fly(at, new Vector3D(-50, 0, 0), 1, fix: true);
        Assert.True(flight.ShipWithCrowd, "a ship stopping near the crowd must share its cluster");
    }

    [Fact]
    public void TurningBackJoinsTheCrowd()
    {
        // Out at 10 km/s for 1.5 s (15 km), then back at 50 m/s: the solo cluster still overlaps
        // the crowd's, so the ship is merged as soon as it reads slow, 3 steps later.
        var flight = new Flight(new Vector3D(16000, 0, 0));
        var at = flight.Fly(new Vector3D(16000, 0, 0), Out, 1.5, fix: true);
        Assert.False(flight.ShipWithCrowd);
        flight.Fly(at, new Vector3D(-50, 0, 0), 4 / 60.0, fix: true);
        Assert.True(
            flight.ShipWithCrowd,
            "slowed for 3 steps, the ship must share the crowd's cluster"
        );
    }

    [Fact]
    public void StoppingAtAnAsteroidJoinsIt()
    {
        // A static body is in one Havok world only, so a solo cluster never has one: a ship that
        // stops next to an asteroid must be merged into a cluster with it.
        var flight = new Flight(new Vector3D(16000, 0, 0));
        var asteroid = flight.AddAsteroid(new Vector3D(40000, 3000, 0), 1000);
        var at = flight.Fly(new Vector3D(16000, 0, 0), Out, 2.5, fix: true);
        Assert.DoesNotContain(asteroid, flight.ClusterOf(flight.Ship).Objects);
        flight.Fly(at, new Vector3D(50, 0, 0), 1, fix: true);
        Assert.Contains(asteroid, flight.ClusterOf(flight.Ship).Objects);
    }

    [Fact]
    public void FlyingPastAnAsteroidLeavesTheCrowdAlone()
    {
        var flight = new Flight(new Vector3D(16000, 0, 0));
        var before = flight.CrowdActivations;
        flight.AddAsteroid(new Vector3D(30000, 5000, 0), 1000);
        flight.Fly(new Vector3D(16000, 0, 0), Out, 10, fix: true);
        Assert.Equal(before, flight.CrowdActivations);
        Assert.False(flight.ShipWithCrowd);
    }

    [Fact]
    public void GameTeleportsReorderTheCrowd()
    {
        var flight = new Flight(new Vector3D(16000, 0, 0));
        var before = flight.CrowdActivations;
        flight.Teleport(new Vector3D(16000, 0, 0), Out, 10, fix: false);
        Assert.True(flight.CrowdActivations > before, "known positive: the game re-adds the crowd");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TeleportedDepartureLeavesTheCrowdAlone(bool awake)
    {
        // SE-2521: Trade Lanes teleports the ship every frame; 1.20.0 saw no MoveObject and the
        // game reordered the crowd on every departure.
        var flight = new Flight(new Vector3D(16000, 0, 0));
        var crowdCluster = flight.ClusterOf(flight.Crowd[0].Id);
        var before = flight.CrowdActivations;
        flight.Teleport(new Vector3D(16000, 0, 0), Out, 10, fix: true, awake: awake);
        Assert.Equal(before, flight.CrowdActivations);
        Assert.All(flight.Crowd, x => Assert.Same(crowdCluster, flight.ClusterOf(x.Id)));
        Assert.Same(flight.ClusterOf(flight.Ship), flight.ClusterOf(flight.Subpart));
        Assert.False(flight.ShipWithCrowd);
    }

    [Fact]
    public void TeleportedArrivalJoinsTheCrowd()
    {
        // Native teleport rejoins the crowd as soon as its world can accept the group.
        var flight = new Flight(new Vector3D(116000, 0, 0));
        var at = flight.Teleport(new Vector3D(116000, 0, 0), -Out, 10, fix: true);
        Assert.True(flight.ShipWithCrowd);
        flight.Fly(at, new Vector3D(-50, 0, 0), 1, fix: true);
        Assert.True(flight.ShipWithCrowd, "a ship stopping near the crowd must share its cluster");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AwakeTeleportIntoAnotherBodyUsesGamePlacement(bool isStatic)
    {
        var from = new Vector3D(16000, 0, 0);
        var flight = new Flight(from);
        var target = from + Out * 6;
        var obstacle = flight.Tree.AddObject(
            new BoundingBoxD(target - 5, target + 5),
            new Body { Static = isStatic },
            null,
            "obstacle",
            3000,
            false
        );
        var at = flight.Teleport(from, Out, 6 - 1 / 60.0, fix: true, awake: true);
        var ship = flight.Ship;
        flight.Teleport(at, Out, 1 / 60.0, fix: true, awake: true);
        Assert.NotEqual(ship, flight.Ship);
        Assert.Same(flight.ClusterOf(flight.Ship), flight.ClusterOf(obstacle));
    }

    [Fact]
    public void SweepFindsMidHopObstacleOutsideTheOriginWorld()
    {
        var at = new Vector3D(16000, 0, 0);
        var flight = new Flight(at);
        var group = flight.FastGroup(at);
        var hop = new Vector3D(19000, 0, 0);
        var obstacle = at + hop - new Vector3D(100, 0, 0);
        Assert.True(FastClusterMove.ShouldMoveTeleport(flight.Tree, group, hop));
        flight.Tree.AddObject(
            new BoundingBoxD(obstacle - 5, obstacle + 5),
            new Body(),
            null,
            "obstacle",
            3000,
            false
        );
        Assert.Equal(
            ContainmentType.Disjoint,
            flight.ClusterOf(flight.Ship).AABB.Contains(obstacle)
        );
        Assert.False(FastClusterMove.ShouldMoveTeleport(flight.Tree, group, hop));
    }

    [Fact]
    public void LinkedBodiesOutsideCarryRangeUseGamePlacement()
    {
        var at = new Vector3D(16000, 0, 0);
        var flight = new Flight(at);
        var group = flight.FastGroup(at);
        var hop = new Vector3D(flight.ClusterOf(flight.Ship).AABB.Max.X - at.X, 0, 0);
        Assert.True(FastClusterMove.ShouldMoveTeleport(flight.Tree, group, hop));
        var offset = new Vector3D(0, 0, 100);
        flight.Tree.MoveObject(
            flight.Subpart,
            new BoundingBoxD(at + offset - Half, at + offset + Half),
            Vector3.Zero
        );
        Assert.False(FastClusterMove.ShouldMoveTeleport(flight.Tree, group, hop));
    }

    [Fact]
    public void AwakeTeleportedShipRejoinsTheCrowdAtRest()
    {
        var at = new Vector3D(16000, 0, 0);
        var flight = new Flight(at);
        for (var tick = 0; tick < 120 && flight.ShipWithCrowd; tick++)
            at = flight.Teleport(at, Out, 1 / 60.0, fix: true, awake: true);
        Assert.False(flight.ShipWithCrowd);
        flight.Fly(at, Vector3D.Zero, 4 / 60.0, fix: true);
        Assert.True(flight.ShipWithCrowd);
    }

    [Fact]
    public void FastTeleportFarFromOtherWorldsUsesNativeReinsertion()
    {
        var from = new Vector3D(16000, 0, 0);
        var flight = new Flight(from);
        var at = flight.Teleport(from, Out, 6, fix: true, awake: true);
        var before = flight.Ship;
        flight.Teleport(at, Out, 1 / 60.0, fix: true, awake: true);
        Assert.NotEqual(before, flight.Ship);
    }

    [Fact]
    public void ASingleTeleportIsLeftToTheGame()
    {
        // A jump drive: one 50 km hop, then still. The game re-adds the ship as before.
        var flight = new Flight(new Vector3D(16000, 0, 0));
        var moves = FastClusterMove.Moves;
        var ship = flight.Ship;
        flight.Teleport(
            new Vector3D(16000, 0, 0),
            new Vector3D(50000 * 60, 0, 0),
            1 / 60.0,
            fix: true
        );
        flight.Teleport(new Vector3D(66000, 0, 0), Vector3D.Zero, 0.1, fix: true);
        Assert.Equal(moves, FastClusterMove.Moves);
        Assert.NotEqual(ship, flight.Ship);
    }

    [Fact]
    public void SlowBodiesAreLeftToTheGame()
    {
        // 1009 m/s: under the threshold plus its margin (a ship held at a 1000 m/s speed cap)
        var flight = new Flight(new Vector3D(16000, 0, 0));
        var moves = FastClusterMove.Moves;
        flight.Fly(new Vector3D(16000, 0, 0), new Vector3D(1009, 0, 0), 30, fix: true);
        Assert.Equal(moves, FastClusterMove.Moves);
    }

    [Fact]
    public void ATeleportIsNotFast()
    {
        // One 50 km hop (respawn, admin move, jump drive) between still frames
        var flight = new Flight(new Vector3D(16000, 0, 0));
        var moves = FastClusterMove.Moves;
        flight.Fly(new Vector3D(16000, 0, 0), Vector3D.Zero, 0.1, fix: true);
        flight.Fly(new Vector3D(66000, 0, 0), Vector3D.Zero, 0.1, fix: true);
        Assert.Equal(moves, FastClusterMove.Moves);
    }
}
#endif

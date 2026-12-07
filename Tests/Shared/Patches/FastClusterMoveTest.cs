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
        public bool Static;
        public bool IsStaticForCluster => Static;

        public void Activate(object userData, ulong clusterObjectId) => Activations++;

        public void Deactivate(object userData) { }

        public void ActivateBatch(object userData, ulong clusterObjectId) => Activations++;

        public void DeactivateBatch(object userData) { }

        public void FinishAddBatch() { }

        public void FinishRemoveBatch(object userData) { }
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
                    if (!(fix && FastClusterMove.TryMove(Tree, id, box, velocity, Frame, out _)))
                        Tree.MoveObject(id, box, velocity);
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
    public void ArrivalJoinsTheCrowd()
    {
        var flight = new Flight(new Vector3D(116000, 0, 0));
        flight.Fly(new Vector3D(116000, 0, 0), -Out, 10, fix: true);
        Assert.True(
            flight.ShipWithCrowd,
            "heading into the crowd, the game's reorder must merge them"
        );
    }

    [Fact]
    public void TurningBackJoinsTheCrowd()
    {
        // Out at 10 km/s for 1.5 s (15 km), then back at 50 m/s: the solo cluster still overlaps
        // the crowd's, so the ship must be merged before it reaches the crowd.
        var flight = new Flight(new Vector3D(16000, 0, 0));
        var at = flight.Fly(new Vector3D(16000, 0, 0), Out, 1.5, fix: true);
        Assert.False(flight.ShipWithCrowd);
        flight.Fly(at, new Vector3D(-50, 0, 0), 3, fix: true);
        Assert.True(flight.ShipWithCrowd, "a slowed ship near the crowd must share its cluster");
    }

    [Fact]
    public void AsteroidAheadIsLeftToTheGame()
    {
        // A static asteroid on the path 25 km out: the ship must not fly into it in a cluster of
        // its own, where it would not collide with it.
        var flight = new Flight(new Vector3D(16000, 0, 0));
        var asteroid = flight.AddAsteroid(new Vector3D(41000, 0, 0), 1000);
        flight.Fly(new Vector3D(16000, 0, 0), Out, 2, fix: true);
        Assert.Contains(asteroid, flight.ClusterOf(flight.Ship).Objects);
    }

    [Fact]
    public void AsteroidAsideDoesNotStopTheSoloCluster()
    {
        var flight = new Flight(new Vector3D(16000, 0, 0));
        var before = flight.CrowdActivations;
        flight.AddAsteroid(new Vector3D(30000, 5000, 0), 1000);
        flight.Fly(new Vector3D(16000, 0, 0), Out, 10, fix: true);
        Assert.Equal(before, flight.CrowdActivations);
        Assert.False(flight.ShipWithCrowd);
    }

    [Fact]
    public void SlowBodiesAreLeftToTheGame()
    {
        var flight = new Flight(new Vector3D(16000, 0, 0));
        var to = new Vector3D(16000, 0, 0) + new Vector3D(500 / 60.0, 0, 0);
        Assert.False(
            FastClusterMove.TryMove(
                flight.Tree,
                flight.Ship,
                new BoundingBoxD(to - Half, to + Half),
                new Vector3(500, 0, 0),
                1,
                out _
            )
        );
    }
}
#endif

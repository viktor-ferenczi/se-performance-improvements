using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Shared.Patches;
using VRage.Algorithms;
using Xunit;

namespace Tests.Shared.Patches;

// PathSearch must give what the game's MyPathFindingSystem gives: the same vertices in the same
// order, and the same predicate calls in the same order (SE-2594). Compared on random graphs
// with one-way and broken edges, blocked vertices and edges, and output filters.
public class PathSearchTest
{
    private sealed class Vertex : IMyPathVertex<Vertex>
    {
        public readonly int Id;
        public readonly List<Edge> Edges = new List<Edge>();

        public Vertex(int id)
        {
            Id = id;
            PathfindingData = new MyPathfindingData(this);
        }

        public MyPathfindingData PathfindingData { get; }

        public float EstimateDistanceTo(IMyPathVertex<Vertex> other) => 0f;

        public int GetNeighborCount() => Edges.Count;

        public IMyPathVertex<Vertex> GetNeighbor(int index) => Edges[index].GetOtherVertex(this);

        public IMyPathEdge<Vertex> GetEdge(int index) => Edges[index];

        public IEnumerator<IMyPathEdge<Vertex>> GetEnumerator() => Edges.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => $"v{Id}";
    }

    private sealed class Edge : IMyPathEdge<Vertex>
    {
        public readonly int Id;
        public readonly Vertex A;
        public readonly Vertex B;

        // 0: both ways, 1: only A to B, 2: neither (like a conveyor line that is not working)
        public readonly int Mode;

        public Edge(int id, Vertex a, Vertex b, int mode)
        {
            Id = id;
            A = a;
            B = b;
            Mode = mode;
        }

        public float GetWeight() => 1f;

        public Vertex GetOtherVertex(Vertex vertex1)
        {
            if (Mode == 2)
                return null;
            if (vertex1 == A)
                return B;
            return Mode == 0 ? A : null;
        }

        public override string ToString() => $"e{Id}";
    }

    private sealed class Case
    {
        public List<Vertex> Vertices;
        public HashSet<int> BlockedVertices;
        public HashSet<int> BlockedEdges;
        public HashSet<int> Hidden;
        public bool UseFilter;
        public bool UseVertexTraversable;
        public bool UseEdgeTraversable;
    }

    private static Case MakeCase(Random random)
    {
        var count = random.Next(1, 60);
        var vertices = Enumerable.Range(0, count).Select(i => new Vertex(i)).ToList();
        var edgeCount = random.Next(0, count * 3);
        for (var i = 0; i < edgeCount; i++)
        {
            var a = vertices[random.Next(count)];
            var b = vertices[random.Next(count)];
            var roll = random.Next(10);
            var edge = new Edge(
                i,
                a,
                b,
                roll < 7 ? 0
                    : roll < 9 ? 1
                    : 2
            );
            a.Edges.Add(edge);
            if (a != b)
                b.Edges.Add(edge);
        }

        HashSet<int> Pick(int n, double share) =>
            new HashSet<int>(Enumerable.Range(0, n).Where(_ => random.NextDouble() < share));

        return new Case
        {
            Vertices = vertices,
            BlockedVertices = Pick(count, 0.15),
            BlockedEdges = Pick(edgeCount, 0.15),
            Hidden = Pick(count, 0.3),
            UseFilter = random.Next(2) == 0,
            UseVertexTraversable = random.Next(2) == 0,
            UseEdgeTraversable = random.Next(2) == 0,
        };
    }

    // The predicates of a case, logging every call
    private sealed class Predicates
    {
        public readonly List<string> Calls = new List<string>();
        public readonly Predicate<Vertex> Filter;
        public readonly Predicate<Vertex> VertexTraversable;
        public readonly Predicate<IMyPathEdge<Vertex>> EdgeTraversable;

        public Predicates(Case c)
        {
            if (c.UseFilter)
                Filter = v =>
                {
                    Calls.Add($"filter {v}");
                    return !c.Hidden.Contains(v.Id);
                };
            if (c.UseVertexTraversable)
                VertexTraversable = v =>
                {
                    Calls.Add($"vertex {v}");
                    return !c.BlockedVertices.Contains(v.Id);
                };
            if (c.UseEdgeTraversable)
                EdgeTraversable = e =>
                {
                    Calls.Add($"edge {e}");
                    return !c.BlockedEdges.Contains(((Edge)e).Id);
                };
        }
    }

    [Fact]
    public void FindReachableMatchesTheGame()
    {
        var random = new Random(2594);
        var game = new MyPathFindingSystem<Vertex>();
        for (var n = 0; n < 2000; n++)
        {
            var c = MakeCase(random);
            var from = c.Vertices[random.Next(c.Vertices.Count)];

            var expected = new List<Vertex>();
            var gameCalls = new Predicates(c);
            game.FindReachable(
                from,
                expected,
                gameCalls.Filter,
                gameCalls.VertexTraversable,
                gameCalls.EdgeTraversable
            );

            var actual = new List<Vertex>();
            var calls = new Predicates(c);
            PathSearch<Vertex>.FindReachable(
                from,
                actual,
                calls.Filter,
                calls.VertexTraversable,
                calls.EdgeTraversable
            );

            Assert.Equal(expected, actual);
            Assert.Equal(gameCalls.Calls, calls.Calls);

            var any = new Predicates(c);
            Assert.Equal(
                expected.Count != 0,
                PathSearch<Vertex>.Any(from, any.Filter, any.VertexTraversable, any.EdgeTraversable)
            );
        }
    }

    [Fact]
    public void ReachableMatchesTheGame()
    {
        var random = new Random(4952);
        var game = new MyPathFindingSystem<Vertex>();
        for (var n = 0; n < 2000; n++)
        {
            var c = MakeCase(random);
            var from = c.Vertices[random.Next(c.Vertices.Count)];
            var to = c.Vertices[random.Next(c.Vertices.Count)];

            var gameCalls = new Predicates(c);
            var expected = game.Reachable(
                from,
                to,
                gameCalls.Filter,
                gameCalls.VertexTraversable,
                gameCalls.EdgeTraversable
            );

            var calls = new Predicates(c);
            var actual = PathSearch<Vertex>.Reachable(
                from,
                to,
                calls.Filter,
                calls.VertexTraversable,
                calls.EdgeTraversable
            );

            Assert.Equal(expected, actual);
            Assert.Equal(gameCalls.Calls, calls.Calls);
        }
    }

    // A predicate may start another search on the same thread (a mod's filter, say)
    [Fact]
    public void NestedSearchesDoNotDisturbEachOther()
    {
        var random = new Random(1);
        for (var n = 0; n < 200; n++)
        {
            var c = MakeCase(random);
            var from = c.Vertices[0];

            var plain = new List<Vertex>();
            PathSearch<Vertex>.FindReachable(from, plain);

            var nested = new List<Vertex>();
            PathSearch<Vertex>.FindReachable(
                from,
                nested,
                v =>
                {
                    var inner = new List<Vertex>();
                    PathSearch<Vertex>.FindReachable(v, inner);
                    return inner.Count >= 0;
                }
            );

            Assert.Equal(plain, nested);
        }
    }

    // Many threads searching the same graph at once get what one thread gets
    [Fact]
    public void ParallelSearchesAgree()
    {
        var random = new Random(7);
        var cases = Enumerable.Range(0, 50).Select(_ => MakeCase(random)).ToList();
        var expected = cases
            .Select(c =>
            {
                var list = new List<Vertex>();
                PathSearch<Vertex>.FindReachable(c.Vertices[0], list);
                return list;
            })
            .ToList();

        Parallel.For(
            0,
            5000,
            i =>
            {
                var k = i % cases.Count;
                var list = new List<Vertex>();
                PathSearch<Vertex>.FindReachable(cases[k].Vertices[0], list);
                Assert.Equal(expected[k], list);
            }
        );
    }

    [Fact]
    public void ThrowsOnNullStartLikeTheGame()
    {
        Assert.Throws<NullReferenceException>(() =>
            PathSearch<Vertex>.FindReachable(null, new List<Vertex>())
        );

        // The pool is not left broken
        var v = new Vertex(0);
        var list = new List<Vertex>();
        PathSearch<Vertex>.FindReachable(v, list);
        Assert.Equal(new[] { v }, list);
    }
}

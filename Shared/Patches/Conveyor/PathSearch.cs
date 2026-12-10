using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using VRage.Algorithms;

namespace Shared.Patches
{
    // Breadth-first search over a path graph without locks (SE-2594)
    //
    // MyPathFindingSystem<V> marks visited vertices with a timestamp in each vertex's
    // MyPathfindingData. That timestamp is kept per thread in a Dictionary<Thread, long>
    // guarded by a lock on the vertex, so every visit of every search takes a lock, and
    // searches running on several threads at once (the main thread, the parallel conveyor
    // endpoint mapping, mod worker threads) wait for each other on every shared vertex.
    //
    // This search keeps its own visited set instead and never touches MyPathfindingData.
    // Otherwise it is MyPathFindingSystem<V>.Enumerator line by line: the same visiting order,
    // and the same predicate calls on the same vertices and edges in the same order, so the
    // results and the side effects of the predicates are the same.
    //
    // Searches are pooled per thread. A predicate that starts another search on the same
    // thread gets its own instance, where the game would reuse its single enumerator.
    public sealed class PathSearch<V> : IDisposable
        where V : class, IMyPathVertex<V>
    {
        [ThreadStatic]
        private static PathSearch<V> pool;

        private PathSearch<V> nextFree;

        private readonly Queue<V> queue = new Queue<V>(128);
        private readonly HashSet<V> visited = new HashSet<V>(ReferenceComparer.Instance);

        private Predicate<V> vertexFilter;
        private Predicate<V> vertexTraversable;
        private Predicate<IMyPathEdge<V>> edgeTraversable;

        public V Current { get; private set; }

        // Use with `using`, so the search goes back to the pool
        public static PathSearch<V> Start(
            V start,
            Predicate<V> vertexFilter = null,
            Predicate<V> vertexTraversable = null,
            Predicate<IMyPathEdge<V>> edgeTraversable = null
        )
        {
            // The game fails on the start vertex's PathfindingData
            if (start == null)
                throw new NullReferenceException("Path search from a null vertex");

            var search = pool ?? new PathSearch<V>();
            pool = search.nextFree;
            search.nextFree = null;

            search.vertexFilter = vertexFilter;
            search.vertexTraversable = vertexTraversable;
            search.edgeTraversable = edgeTraversable;
            search.queue.Enqueue(start);
            search.visited.Add(start);
            return search;
        }

        public bool MoveNext()
        {
            while (queue.Count != 0)
            {
                var current = queue.Dequeue();
                Current = current;

                var count = current.GetNeighborCount();
                for (var i = 0; i < count; i++)
                {
                    V neighbor;
                    if (edgeTraversable == null)
                    {
                        neighbor = (V)current.GetNeighbor(i);
                        if (neighbor == null)
                            continue;
                    }
                    else
                    {
                        var edge = current.GetEdge(i);
                        if (!edgeTraversable(edge))
                            continue;

                        neighbor = edge.GetOtherVertex(current);
                        if (neighbor == null)
                            continue;
                    }

                    if (
                        !visited.Contains(neighbor)
                        && (vertexTraversable == null || vertexTraversable(neighbor))
                    )
                    {
                        queue.Enqueue(neighbor);
                        visited.Add(neighbor);
                    }
                }

                if (vertexFilter == null || vertexFilter(current))
                    return true;
            }

            return false;
        }

        public void Dispose()
        {
            queue.Clear();
            visited.Clear();
            Current = null;
            vertexFilter = null;
            vertexTraversable = null;
            edgeTraversable = null;

            nextFree = pool;
            pool = this;
        }

        // MyPathFindingSystem<V>.Reachable
        public static bool Reachable(
            V from,
            V to,
            Predicate<V> vertexFilter = null,
            Predicate<V> vertexTraversable = null,
            Predicate<IMyPathEdge<V>> edgeTraversable = null
        )
        {
            using (var search = Start(from, vertexFilter, vertexTraversable, edgeTraversable))
            {
                while (search.MoveNext())
                {
                    if (search.Current.Equals(to))
                        return true;
                }
            }

            return false;
        }

        // MyPathFindingSystem<V>.FindReachable
        public static void FindReachable(
            V from,
            List<V> reachableVertices,
            Predicate<V> vertexFilter = null,
            Predicate<V> vertexTraversable = null,
            Predicate<IMyPathEdge<V>> edgeTraversable = null
        )
        {
            using (var search = Start(from, vertexFilter, vertexTraversable, edgeTraversable))
            {
                while (search.MoveNext())
                    reachableVertices.Add(search.Current);
            }
        }

        // Whether FindReachable would find any vertex. Stops at the first one, so the
        // predicates run on fewer vertices than in FindReachable.
        public static bool Any(
            V from,
            Predicate<V> vertexFilter = null,
            Predicate<V> vertexTraversable = null,
            Predicate<IMyPathEdge<V>> edgeTraversable = null
        )
        {
            using (var search = Start(from, vertexFilter, vertexTraversable, edgeTraversable))
                return search.MoveNext();
        }

        // Each vertex object has its own MyPathfindingData, so the game tells vertices apart by
        // reference, whatever Equals says
        private sealed class ReferenceComparer : IEqualityComparer<V>
        {
            public static readonly ReferenceComparer Instance = new ReferenceComparer();

            public bool Equals(V x, V y) => ReferenceEquals(x, y);

            public int GetHashCode(V obj) => RuntimeHelpers.GetHashCode(obj);
        }
    }
}

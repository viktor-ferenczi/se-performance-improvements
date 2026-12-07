using System.Collections.Generic;
using System.Linq;
using VRage;
using VRageMath;
using VRageMath.Spatial;

namespace Shared.Patches
{
    // A body faster than MinSpeed that leaves its Havok cluster gets a cluster of its own,
    // instead of the game's MyClusterTree.ReorderClusters.
    //
    // The game reorders whenever a body's box leaves its cluster's box. The reorder takes every
    // cluster within IdealClusterSize / 2 (10 km) of the body, removes all their objects from their
    // Havok worlds and adds them to new ones, awake. It splits the body off only once its box,
    // inflated by 10 km, no longer overlaps the inflated boxes of the others along the longest axis,
    // so about 20 km out. At 10 km/s (Trade Lanes) a body leaves its cluster about once a second,
    // and a ship leaving a crowded place takes the whole crowd through two or three rebuilds, which
    // then keep the physics step slow until the woken grids settle again. On the Octahedron cluster
    // (2026-12-07) every lane departure from Moon Station did that to ~270 grids around the Moon and
    // held the server at 0.25-0.6 sim speed for 4-10 seconds (SE-2505). Clients run Havok clusters
    // for the grids around them too, so they pay the same when a fast ship leaves their area.
    //
    // Here the body and whatever overlaps its box (its subparts, a docked or attached grid, a
    // character standing in it) move into a new cluster of IdealClusterSize around them, the size of
    // the game's own cluster for a lone body. The cluster they leave keeps its objects and its
    // Havok world. The new cluster may overlap clusters the body is leaving, but not one it is
    // heading into: then the game reorders as before, and the body collides with what is there.
    // Bodies in different clusters can't collide, so a solo cluster that still overlaps another
    // one is watched on every move: once its body slows below MinSpeed (for a second) or heads into
    // the other cluster, the game's reorder merges them.
    //
    // Static bodies (asteroid voxels, planet tree sectors) are not added to the solo cluster: one
    // can be in only one Havok world, which the game picks in its reorder. So a static body ahead
    // of the ship counts like a cluster ahead: no solo cluster, or a merge back by the game's
    // reorder, which puts the ship in the static body's world.
    //
    // Game-free: the caller passes the game frame, so the unit test drives it on its own tree.
    internal static class FastClusterMove
    {
        // A little over 1000 m/s: a speed mod capping ships at exactly 1000 m/s (a common cap)
        // must not count as fast because of measurement scatter.
        internal const double MinSpeed = 1010;

        // Frames a solo cluster's body may read slow before it counts as slowed down: a body moved
        // by setting its position every frame can be reported twice in a frame, once without motion.
        private const long SlowFrames = 60;

        // Added to the ship's half size around a static body's box: a ship passing closer than
        // this counts as heading into it.
        private const double StaticMargin = 100;

        private class Solo
        {
            public long LastFastFrame;
        }

        private static readonly Dictionary<MyClusterTree.MyCluster, Solo> SoloClusters =
            new Dictionary<MyClusterTree.MyCluster, Solo>();

        // Solo moves done, bodies they carried, objects they left in place (what a reorder would
        // have moved), and merges of a solo cluster back into the clusters it overlapped.
        internal static long Moves,
            Carried,
            LeftInPlace,
            Merges;

        // Called before MyClusterTree.MoveObject. True: handled, skip the game's code. False: the game
        // runs as before (the body is slow, stays in its cluster, heads into another cluster, or the
        // tree is not a normal clustered one).
        internal static bool TryMove(
            MyClusterTree tree,
            ulong id,
            BoundingBoxD aabb,
            Vector3 velocity,
            long frame,
            out int leftInPlace
        )
        {
            leftInPlace = 0;
            if (tree.SingleCluster.HasValue || tree.ForcedClusters)
                return false;
            using (tree.m_clustersLock.AcquireExclusiveUsing())
            {
                if (tree.m_suppressClusterReorder)
                    return false;
                if (!tree.m_objectsData.TryGetValue(id, out var data))
                    return false;
                var from = data.Cluster;
                if (
                    from == null
                    || data.ActivationHandler == null
                    || data.ActivationHandler.IsStaticForCluster
                )
                    return false;

                var position = aabb.Center;
                var step = position - data.AABB.Center;
                var direction = velocity.LengthSquared() > 1 ? (Vector3D)velocity : step;
                var fast = System.Math.Max(velocity.Length(), step.Length() * 60) >= MinSpeed;

                var margin = aabb.HalfExtents.Max() + StaticMargin;
                var mergeBack = false;
                if (SoloClusters.Count != 0) // a racy read is fine: a miss only skips one check
                    lock (SoloClusters)
                    {
                        if (SoloClusters.TryGetValue(from, out var solo))
                        {
                            if (fast)
                                solo.LastFastFrame = frame;
                            var others = Overlapping(tree, from.AABB, from);
                            var statics = Statics(tree, from.AABB);
                            mergeBack =
                                (others.Count != 0 || statics.Count != 0)
                                && (
                                    frame - solo.LastFastFrame > SlowFrames
                                    || others.Any(c => Toward(c, position, direction))
                                    || statics.Any(o => Hits(o, position, direction, margin))
                                );
                            if (mergeBack)
                                SoloClusters.Remove(from);
                        }
                    }
                if (mergeBack)
                {
                    // What the game does when a body leaves its cluster
                    var merge = aabb;
                    merge.InflateToMinimum(MyClusterTree.IdealClusterSize);
                    merge.Include(data.AABB);
                    data.AABB = aabb;
                    tree.ReorderClusters(merge, id);
                    Merges++;
                    return true;
                }

                if (!fast || from.AABB.Contains(aabb) == ContainmentType.Contains)
                    return false;
                if (direction.LengthSquared() < 1e-6)
                    return false;

                var carry = new List<MyClusterTree.MyObjectData> { data };
                var stay = 0;
                foreach (var other in from.Objects)
                {
                    if (other == id || !tree.m_objectsData.TryGetValue(other, out var o))
                        continue;
                    if (o.ActivationHandler == null || o.ActivationHandler.IsStaticForCluster)
                        continue;
                    if (o.AABB.Intersects(aabb) || o.AABB.Intersects(data.AABB))
                        carry.Add(o);
                    else
                        stay++;
                }

                var box = aabb;
                foreach (var o in carry)
                    box.Include(o.AABB);
                box.InflateToMinimum(MyClusterTree.IdealClusterSize);
                if (
                    Overlapping(tree, box, from).Any(c => Toward(c, position, direction))
                    || Statics(tree, box).Any(o => Hits(o, position, direction, margin))
                )
                    return false;

                data.AABB = aabb;
                foreach (var o in carry)
                    tree.RemoveObjectFromCluster(o, batch: false);
                if (from.Objects.Count == 0)
                    tree.RemoveCluster(from);
                var cluster = tree.CreateCluster(ref box);
                foreach (var o in carry)
                    tree.AddObjectToCluster(cluster, o.Id, o.EntityId, batch: false);

                lock (SoloClusters)
                {
                    SoloClusters.Remove(from);
                    if (SoloClusters.Count > 64)
                        foreach (
                            var gone in SoloClusters
                                .Keys.Where(c => !tree.m_clusters.Contains(c))
                                .ToList()
                        )
                            SoloClusters.Remove(gone);
                    SoloClusters[cluster] = new Solo { LastFastFrame = frame };
                }

                Moves++;
                Carried += carry.Count;
                LeftInPlace += stay;
                leftInPlace = stay;
                return true;
            }
        }

        private static List<MyClusterTree.MyCluster> Overlapping(
            MyClusterTree tree,
            BoundingBoxD box,
            MyClusterTree.MyCluster except
        )
        {
            var result = new List<MyClusterTree.MyCluster>();
            tree.m_clusterTree.OverlapAllBoundingBox(ref box, result);
            result.Remove(except);
            return result;
        }

        // The static bodies (voxels, tree sectors) whose box overlaps BOX
        private static List<MyClusterTree.MyObjectData> Statics(
            MyClusterTree tree,
            BoundingBoxD box
        )
        {
            var ids = new List<ulong>();
            tree.m_staticTree.OverlapAllBoundingBox(ref box, ids);
            var result = new List<MyClusterTree.MyObjectData>(ids.Count);
            foreach (var id in ids)
                if (tree.m_objectsData.TryGetValue(id, out var o))
                    result.Add(o);
            return result;
        }

        // Whether a body at POSITION moving along DIRECTION is in or heads into the box of STATIC,
        // inflated by MARGIN
        private static bool Hits(
            MyClusterTree.MyObjectData o,
            Vector3D position,
            Vector3D direction,
            double margin
        )
        {
            var box = o.AABB.GetInflated(margin);
            return box.Contains(position) != ContainmentType.Disjoint
                || box.Intersects(new RayD(position, Vector3D.Normalize(direction))).HasValue;
        }

        // Whether a body at POSITION moving along DIRECTION heads into CLUSTER: its path enters the
        // cluster's box, or, already inside the box, it moves towards the box's center.
        private static bool Toward(
            MyClusterTree.MyCluster cluster,
            Vector3D position,
            Vector3D direction
        )
        {
            if (cluster.AABB.Contains(position) != ContainmentType.Disjoint)
                return Vector3D.Dot(direction, cluster.AABB.Center - position) > 0;
            return cluster
                .AABB.Intersects(new RayD(position, Vector3D.Normalize(direction)))
                .HasValue;
        }
    }
}

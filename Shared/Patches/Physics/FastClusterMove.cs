using System.Collections.Generic;
using System.Linq;
using VRage;
using VRageMath;
using VRageMath.Spatial;

namespace Shared.Patches
{
    // A fast body that leaves its Havok cluster gets a cluster of its own, instead of the game's
    // MyClusterTree.ReorderClusters.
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
    // Here the body and the fast bodies overlapping it (its subparts, a docked grid, a character
    // standing in it) move into a new cluster of IdealClusterSize around them, the size of the
    // game's own cluster for a lone body. The cluster they leave keeps its objects and its Havok
    // world.
    //
    // While fast, the body collides with nothing outside its solo cluster: other clusters it
    // overlaps, and static bodies (asteroid voxels, planet tree sectors), which are in only one
    // Havok world each. For teleports, the caller leaves occupied sweeps to the game. Ordinary
    // fast moves keep their existing solo-world behavior. Once the body slows down, a solo cluster
    // overlapping other clusters or static bodies is merged with them by the game's reorder, so the
    // ship collides with what is around where it stopped.
    //
    // A teleport (MyCubeGrid.Teleport, which Trade Lanes calls every frame of a lane ride) takes the
    // grids out of the tree and adds them back, and the game's EnsureClusterSpace and AddObject run
    // the same reorder, without any MoveObject. Once such a grid reads fast, MyCubeGridTeleportFastPatch
    // moves it the way SetWorldMatrix moves an active body instead, so the move comes here. Speeds
    // are kept by entity id for that: the tree gives a re-added body a new object id (SE-2521).
    //
    // FAST is the cluster plugin's tick detector (FastMotionTracker.Step), fed by the moves the game
    // reports here. The speed comes from positions over game frames, never from the physics
    // velocity: a warp drive teleports the grid ahead every tick with no velocity at all. A body
    // turns fast after TickSteps steps in a row faster than the threshold (plus a margin, so a ship
    // held at a 1000 m/s speed cap by a mod does not count as fast from measurement scatter), and
    // slow after TickSteps steps in a row slower than ExitFraction of it. A single teleport
    // (respawn, admin move, jump drive) never makes a body fast. The game reports a body only when
    // it moved, so a mod hopping every Nth tick shows as one step averaged over N frames. The
    // threshold is the FastClusterMoveSpeed option, 1000 m/s by default: the cluster plugin's
    // threshold (the sync distance crossed in 3 s) at the default 3000 m sync distance.
    //
    // Game-free: the caller passes the game frame and the threshold, so the unit test drives it on
    // its own tree.
    internal static class FastClusterMove
    {
        internal const int TickSteps = 3;
        internal const double EnterMarginFraction = 0.01;
        internal const double ExitFraction = 0.8;

        private class Motion
        {
            public long Frame = -1;
            public Vector3D Position;
            public int FastSteps;
            public int SlowSteps;
            public bool Fast;
        }

        // By entity id (a teleport re-adds the body under a new cluster object id), guarded by the
        // cluster lock of the game's one tree
        private static readonly Dictionary<long, Motion> Motions = new Dictionary<long, Motion>();
        private static long lastPrune;

        private static readonly HashSet<MyClusterTree.MyCluster> SoloClusters =
            new HashSet<MyClusterTree.MyCluster>();

        private static readonly List<ulong> Ids = new List<ulong>();

        // Solo moves done, bodies they carried, objects they left in place (what a reorder would
        // have moved), and merges of a solo cluster back into the clusters it overlapped.
        internal static long Moves,
            Carried,
            LeftInPlace,
            Merges;

        // An object without an entity id gets a key of its own, away from the entity ids
        private static long Key(MyClusterTree.MyObjectData data) =>
            data.EntityId != 0 ? data.EntityId : -(long)data.Id - 1;

        private static bool IsFast(MyClusterTree.MyObjectData data) =>
            Motions.TryGetValue(Key(data), out var m) && m.Fast;

        // Called before the game teleports grid ENTITYID to CENTER (its box's center). True while the
        // grid moves fast: then the teleport can move it like any other move, which TryMove handles.
        internal static bool StepTeleport(
            MyClusterTree tree,
            long entityId,
            Vector3D center,
            long frame,
            double enterMps
        )
        {
            using (tree.m_clustersLock.AcquireExclusiveUsing())
                return Step(entityId, center, frame, enterMps);
        }

        private static readonly List<MyClusterTree.MyCluster> SweepClusters =
            new List<MyClusterTree.MyCluster>();

        // Query the tree by the swept group bounds. Its old world may be nowhere near the
        // destination. Static objects can also exist in the static tree without a Havok world.
        internal static bool ShouldMoveTeleport(
            MyClusterTree tree,
            HashSet<ulong> group,
            Vector3D delta
        )
        {
            if (group.Count == 0 || delta.AbsMax() >= MyClusterTree.IdealClusterSize.AbsMin())
                return false;
            using (tree.m_clustersLock.AcquireExclusiveUsing())
            {
                var sweep = BoundingBoxD.CreateInvalid();
                MyClusterTree.MyCluster world = null;
                BoundingBoxD? common = null;
                foreach (var id in group)
                {
                    if (!tree.m_objectsData.TryGetValue(id, out var member))
                        return false;
                    if (group.Count > 1)
                    {
                        // TryMove carries fast bodies from the same world that overlap the departing
                        // member. A common point means every pair overlaps before and after the hop.
                        if (
                            member.Cluster == null
                            || (world != null && member.Cluster != world)
                            || !IsFast(member)
                            || (common.HasValue && !common.Value.Intersects(member.AABB))
                        )
                            return false;
                        world = member.Cluster;
                        common = common?.Intersect(member.AABB) ?? member.AABB;
                    }
                    sweep.Include(member.AABB);
                }
                var destination = sweep + delta;
                sweep.Include(destination);
                tree.m_staticTree.OverlapAllBoundingBox(ref sweep, Ids);
                foreach (var id in Ids)
                    if (!group.Contains(id) && tree.m_objectsData[id].AABB.Intersects(sweep))
                        return false;

                // Native teleport removes the group, ensures space for the padded target and then
                // re-adds it. Keep this lifecycle wherever it can only rebuild the ship itself.
                var padded = destination.GetInflated(MyClusterTree.MinimumDistanceFromBorder);
                var reorderArea = padded.GetInflated(MyClusterTree.IdealClusterSize / 2f);
                reorderArea.Include(sweep);
                tree.m_clusterTree.OverlapAllBoundingBox(ref reorderArea, SweepClusters);
                try
                {
                    bool nearOtherWorld = false,
                        fits = false;
                    int targetWorlds = 0;
                    foreach (var cluster in SweepClusters)
                    {
                        bool survivesRemoval = false;
                        foreach (var id in cluster.Objects)
                        {
                            if (group.Contains(id))
                                continue;
                            if (tree.m_objectsData[id].AABB.Intersects(sweep))
                                return false;
                            survivesRemoval = true;
                        }
                        if (!survivesRemoval)
                            continue;
                        nearOtherWorld = true;
                        var contains = cluster.AABB.Contains(padded);
                        if (contains != ContainmentType.Disjoint)
                        {
                            targetWorlds++;
                            fits = contains == ContainmentType.Contains;
                        }
                    }
                    return nearOtherWorld && !(targetWorlds == 1 && fits);
                }
                finally
                {
                    SweepClusters.Clear();
                }
            }
        }

        // A new tree (the unit tests): object ids start over
        internal static void Reset()
        {
            Motions.Clear();
            SoloClusters.Clear();
            lastPrune = 0;
        }

        // Called before MyClusterTree.MoveObject. True: handled, skip the game's code. False: the game
        // runs as before (the body is slow, stays in its cluster, or the tree is not a normal
        // clustered one).
        internal static bool TryMove(
            MyClusterTree tree,
            ulong id,
            BoundingBoxD aabb,
            long frame,
            double enterMps,
            out int leftInPlace
        )
        {
            leftInPlace = 0;
            if (tree.SingleCluster.HasValue || tree.ForcedClusters)
                return false;
            using (tree.m_clustersLock.AcquireExclusiveUsing())
            {
                if (!tree.m_objectsData.TryGetValue(id, out var data))
                    return false;
                var from = data.Cluster;
                if (
                    from == null
                    || data.ActivationHandler == null
                    || data.ActivationHandler.IsStaticForCluster
                )
                    return false;

                var fast = Step(Key(data), aabb.Center, frame, enterMps);
                if (tree.m_suppressClusterReorder)
                    return false;

                if (!fast && SoloClusters.Remove(from))
                {
                    // Slowed down: a lone cluster from now on, or merged if it is not alone
                    var soloBox = from.AABB;
                    tree.m_staticTree.OverlapAllBoundingBox(ref soloBox, Ids);
                    if (Ids.Count != 0 || Overlapping(tree, soloBox, from).Count != 0)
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
                }

                if (!fast || from.AABB.Contains(aabb) == ContainmentType.Contains)
                    return false;

                var carry = new List<MyClusterTree.MyObjectData> { data };
                var stay = 0;
                foreach (var other in from.Objects)
                {
                    if (other == id || !tree.m_objectsData.TryGetValue(other, out var o))
                        continue;
                    if (o.ActivationHandler == null || o.ActivationHandler.IsStaticForCluster)
                        continue;
                    if (IsFast(o) && (o.AABB.Intersects(aabb) || o.AABB.Intersects(data.AABB)))
                        carry.Add(o);
                    else
                        stay++;
                }

                var box = aabb;
                foreach (var o in carry)
                    box.Include(o.AABB);
                box.InflateToMinimum(MyClusterTree.IdealClusterSize);

                // The game's batch callbacks carry a grid's child physics bodies (which have no
                // tree IDs) and release constraints before their Havok world can be destroyed.
                data.AABB = aabb;
                foreach (var o in carry)
                    tree.RemoveObjectFromCluster(o, batch: true);
                foreach (var o in carry)
                {
                    o.ActivationHandler.FinishRemoveBatch(from.UserData);
                    o.Cluster = null;
                }
                tree.OnFinishBatch?.Invoke(from.UserData);
                SoloClusters.Remove(from);
                if (from.Objects.Count == 0)
                    tree.RemoveCluster(from);
                var cluster = tree.CreateCluster(ref box);
                foreach (var o in carry)
                    tree.AddObjectToCluster(cluster, o.Id, o.EntityId, batch: true);
                tree.OnFinishBatch?.Invoke(cluster.UserData);
                foreach (var o in carry)
                    o.ActivationHandler.FinishAddBatch();

                if (SoloClusters.Count > 64)
                    SoloClusters.RemoveWhere(c => !tree.m_clusters.Contains(c));
                SoloClusters.Add(cluster);

                Moves++;
                Carried += carry.Count;
                LeftInPlace += stay;
                leftInPlace = stay;
                return true;
            }
        }

        // FastMotionTracker.Step of the cluster plugin for one body: true while it is fast
        private static bool Step(long key, Vector3D position, long frame, double enterMps)
        {
            // A frame counter going back is a new session
            if (!Motions.TryGetValue(key, out var m) || frame < m.Frame)
                Motions[key] = m = new Motion();
            // An awake grid reports its position during Havok's step and can teleport later in the
            // same frame. Keep the first sample so the next frame's displacement includes that hop.
            if (frame == m.Frame)
                return m.Fast;
            var frames = m.Frame < 0 ? 0 : frame - m.Frame; // 0: the first position
            var previous = m.Position;
            m.Frame = frame;
            m.Position = position;
            if (frames > 0)
            {
                var speed = Vector3D.Distance(position, previous) * 60.0 / frames;
                m.FastSteps = speed > enterMps * (1 + EnterMarginFraction) ? m.FastSteps + 1 : 0;
                m.SlowSteps = speed < enterMps * ExitFraction ? m.SlowSteps + 1 : 0;
                if (!m.Fast && m.FastSteps >= TickSteps)
                    m.Fast = true;
                else if (m.Fast && m.SlowSteps >= TickSteps)
                    m.Fast = false;
            }

            // Forget bodies not reported for a minute: removed, or asleep and slow by now
            if (frame - lastPrune > 3600 || frame < lastPrune)
            {
                lastPrune = frame;
                foreach (var gone in Motions.Where(x => frame - x.Value.Frame > 3600).ToList())
                    Motions.Remove(gone.Key);
            }
            return m.Fast;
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
    }
}

using System;
using System.Collections.Generic;
using VRage.Collections;
using VRageMath;
using static VRageMath.Spatial.MyClusterTree;

namespace ServerPlugin.Patches;

internal static class PlanetClusterBounds
{
    // A tile entering a crowded world is the only allowed addition. A second
    // unassigned object or a different donor means the game needs its own plan.
    internal static MyCluster SingleDonor<T>(
        List<T> bodies,
        T tile,
        Func<T, MyCluster> clusterOf,
        Func<T, bool> isGrid
    )
        where T : class
    {
        const int minimum = 32;
        if (bodies.Count <= minimum)
            return null;
        MyCluster donor = null;
        int grids = 0;
        bool found = false;
        foreach (var body in bodies)
        {
            if (body == tile)
            {
                found = true;
                continue;
            }
            var cluster = clusterOf(body);
            donor ??= cluster;
            if (cluster == null || cluster != donor)
                return null;
            if (isGrid(body))
                grids++;
        }
        return found && grids >= minimum ? donor : null;
    }

    // GetClusterForPosition expects a 1 m query sphere to hit at most one world.
    internal static bool HasClearance(
        BoundingBoxD bounds,
        MyCluster donor,
        ListReader<MyCluster> worlds
    )
    {
        var clearance = bounds.GetInflated(2);
        foreach (var world in worlds)
            if (world != donor && world.AABB.Intersects(clearance))
                return false;
        return true;
    }

    internal static bool OwnsStatics<T>(
        List<ulong> ids,
        Dictionary<ulong, T> objects,
        List<T> assigned
    )
    {
        foreach (var id in ids)
            if (!objects.TryGetValue(id, out var body) || !assigned.Contains(body))
                return false;
        return true;
    }

    // MyVoxelPhysicsBody.InvalidateRange pads by -2/+1 and regenerates whole
    // cells. Include the 16 m LOD1 cell at both ends of the inclusive range.
    internal static BoundingBoxD EditedCells(Vector3D corner, Vector3I min, Vector3I max) =>
        new(
            corner + (Vector3D)(((min - 2) >> 4) << 4),
            corner + (Vector3D)((((max + 1) >> 4) + 1) << 4)
        );

    // MyPlanet.GeneratePhysicalShapeForBox uses 1024 m cells. An arriving
    // tile can clip a corner, so check both faces on each axis. Growing other
    // faces can pull unrelated traffic into the next reorder.
    internal static bool TryExtend(
        BoundingBoxD previous,
        BoundingBoxD planned,
        BoundingBoxD tile,
        double limit,
        out BoundingBoxD bounds
    )
    {
        const double cell = 1024;
        bounds = planned;
        if (!previous.Intersects(tile) || planned.Contains(tile) != ContainmentType.Contains)
            return false;
        for (int axis = 0; axis < 3; axis++)
        {
            if (tile.Min.GetDim(axis) < previous.Min.GetDim(axis))
                bounds.Min.SetDim(axis, planned.Min.GetDim(axis) - cell);
            if (tile.Max.GetDim(axis) > previous.Max.GetDim(axis))
                bounds.Max.SetDim(axis, planned.Max.GetDim(axis) + cell);
        }
        if (bounds == planned)
            return false;

        // A second ship may extend Y before the first reaches its next Z tile.
        // Keep already occupied space on the other faces, at most one cell beyond
        // the fresh plan. Never grow an unrelated face past the old boundary.
        bounds.Include(previous);
        var cap = planned.GetInflated(cell);
        bounds.Min = Vector3D.Max(bounds.Min, cap.Min);
        bounds.Max = Vector3D.Min(bounds.Max, cap.Max);
        return bounds.Size.AbsMax() <= limit;
    }
}

using VRageMath;

namespace ServerPlugin.Patches;

internal static class PlanetClusterBounds
{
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

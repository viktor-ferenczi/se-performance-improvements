using VRageMath;

namespace ServerPlugin.Patches;

internal static class PlanetClusterBounds
{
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
        return bounds != planned && bounds.Size.AbsMax() <= limit;
    }
}

using System.Collections.Generic;
using VRageMath;

namespace ServerPlugin.Patches;

// Storage callbacks may run on workers. Swap buffers before the pruning query
// so later edits can queue the next update without blocking on Havok.
internal sealed class PlanetTerrainEdits
{
    private readonly object gate = new();
    private List<(BoundingBoxD Cells, BoundingBoxD Support)> pending = new();
    private List<(BoundingBoxD Cells, BoundingBoxD Support)> current = new();
    private BoundingBoxD query = BoundingBoxD.CreateInvalid();
    private bool removed;

    // Only the first edit since the last swap schedules an invoke.
    internal bool Add(BoundingBoxD world, Vector3D corner, Vector3I min, Vector3I max)
    {
        var cells = PlanetClusterBounds.EditedCells(corner, min, max);
        if (!world.Intersects(cells))
            return false;

        // A drill can invalidate an entire 16 m cell beside a parked ship.
        // For held groups use the edited voxels plus the collision halo,
        // including the upper voxel's far face, instead of that whole cell.
        var support = new BoundingBoxD(corner + (Vector3D)(min - 2), corner + (Vector3D)(max + 2));
        lock (gate)
        {
            if (removed)
                return false;
            query.Include(cells);
            pending.Add((cells, support));
            return pending.Count == 1;
        }
    }

    internal void Remove()
    {
        lock (gate)
        {
            removed = true;
            pending.Clear();
        }
    }

    internal bool Take(out BoundingBoxD bounds)
    {
        lock (gate)
        {
            bounds = query;
            if (pending.Count == 0)
                return false;
            query = BoundingBoxD.CreateInvalid();
            current.Clear();
            (current, pending) = (pending, current);
            return true;
        }
    }

    // Separate edits can span a valley. Never wake grids in the gap.
    internal bool Affects(BoundingBoxD grid, bool held)
    {
        foreach (var edit in current)
            if ((held ? edit.Support : edit.Cells).Intersects(grid))
                return true;
        return false;
    }
}

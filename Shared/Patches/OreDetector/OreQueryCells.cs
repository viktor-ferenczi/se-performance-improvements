namespace Shared.Patches
{
    // Cell math of the ore detector query (SE-1607), free of game types so the unit tests can run
    // it. A cell is 32 x 32 x 32 voxels of the storage, 8 x 8 x 8 at LOD2, which is what
    // MyDepositQuery reads per cell. Coordinates are storage voxels, 1 m each.
    public static class OreQueryCells
    {
        public const int CellSize = 32;

        // Whether any point of the cell is within the sphere. Exact box to sphere distance, so a
        // cell with even a single voxel inside the detection range is kept.
        public static bool Touches(
            int cellX,
            int cellY,
            int cellZ,
            double centerX,
            double centerY,
            double centerZ,
            double radius
        )
        {
            var dx = Outside(cellX, centerX);
            var dy = Outside(cellY, centerY);
            var dz = Outside(cellZ, centerZ);
            return dx * dx + dy * dy + dz * dz <= radius * radius;
        }

        // Distance of the point from the cell's extent along one axis, 0 inside it
        private static double Outside(int cell, double point)
        {
            var low = (double)cell * CellSize;
            var high = low + CellSize;
            return point < low ? low - point
                : point > high ? point - high
                : 0.0;
        }

        // Splits the cells low..high into low..middle-1 and middle..high, so every cell is in
        // exactly one half. Vanilla makes the halves low..low+n and low+n..low+2n with
        // n = (high - low) / 2: the middle cell is in both, and when high - low is odd the last
        // one is in neither. With a single cell the first half is empty.
        public static int Middle(int low, int high) => low + (high - low + 1) / 2;
    }
}

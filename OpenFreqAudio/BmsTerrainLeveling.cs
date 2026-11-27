using Microsoft.Extensions.Logging;

namespace OpenFreqAudio.TerrainSampling;

/// <summary>
/// Runs the BMS terrain leveling algorithm, which flattens the ground under airbases.
/// BMS does this in memory when it loads a theater, and never writes the result to the heightmap file.
/// </summary>
/// <remarks>
/// For each leveling file, and each polygon in it, in order, BMS:
/// 1. Tests the grid points (xi * s, yi * s), where s is the cell size in feet.
///    The test is even-odd, and a point on an edge counts as inside.
///    A polygon with fewer than 3 points is always outside, so it levels nothing.
/// 2. Maps each point inside to row (N - 1) - xi and column yi.
///    It skips the last row and the last column.
/// 3. Sets new = trunc(L + (old - L) * (1 - pct / 100)), in float math,
///    where L is the polygon's target height and pct its leveling percentage.
///
/// Inside one file, the first polygon that covers a cell wins.
/// A later file levels the cell again, starting from the height that the earlier file set.
///
/// BMS tests xi and yi only up to 500 cells past the polygon's minimum corner.
/// So it levels only part of a polygon that is larger than 500 cells. KTO has six such polygons.
/// We treat this limit as a BMS bug, and level the whole polygon.
///
/// BMS caches its result in TerrainLevelingData.bin, but it never checks if that file is older than
/// the leveling files. So we always run the algorithm ourselves, and we do not read or write that file.
/// </remarks>
public static class BmsTerrainLeveling
{
    // BMS converts meters to feet with this float.
    private const float MetersToFeet = 100f / 30.48f;

    /// <summary>
    /// Reads the leveling files in a folder, and runs the leveling.
    /// </summary>
    /// <param name="samples">Heightmap rows and columns</param>
    /// <param name="rawFeet">The raw heightmap height at a row-major index</param>
    public static List<LevelingRecord> Load(string levelingDir, int samples, uint theaterSizeMeters,
        Func<long, short> rawFeet, ILogger logger)
    {
        var files = new List<IReadOnlyList<TerrainLevelData>>();
        foreach (var path in ListFiles(levelingDir))
        {
            files.Add(TerrainLevelingParser.Parse(File.ReadAllText(path), out var error));
            if (error != null)
            {
                logger.LogWarning("Stopped reading terrain leveling file {Path} at an error: {Error}", path, error);
            }
        }
        return Build(files, samples, theaterSizeMeters, rawFeet);
    }

    /// <summary>
    /// Lists the leveling files in the order that BMS reads them.
    /// </summary>
    /// <remarks>
    /// BMS reads only the files that match TLD*.TPB, so it ignores other files there, such as ORD_*.TPB.
    /// Windows gives BMS the files in name order, without regard to case.
    /// </remarks>
    public static List<string> ListFiles(string levelingDir)
    {
        var options = new EnumerationOptions
        {
            MatchCasing = MatchCasing.CaseInsensitive,
            MatchType = MatchType.Simple,
            AttributesToSkip = 0,
        };
        var files = Directory.EnumerateFiles(levelingDir, "TLD*.TPB", options).ToList();
        files.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));
        return files;
    }

    /// <param name="files">The parsed leveling files, in the order that BMS reads them</param>
    /// <param name="samples">Heightmap rows and columns</param>
    /// <param name="rawFeet">The raw heightmap height at a row-major index</param>
    /// <returns>The leveled cells, in the order that BMS levels them. A cell can appear more than once.</returns>
    public static List<LevelingRecord> Build(IReadOnlyList<IReadOnlyList<TerrainLevelData>> files, int samples,
        uint theaterSizeMeters, Func<long, short> rawFeet)
    {
        var grid = new Grid(samples, theaterSizeMeters);
        var polygons = files
            .SelectMany((file, fileIndex) => file.SelectMany(data =>
                data.Polygons.Select(polygon => (fileIndex, data.LevelFeet, polygon))))
            .ToList();

        // The point tests for different polygons do not depend on each other.
        var cells = new List<long>[polygons.Count];
        Parallel.For(0, polygons.Count, i => cells[i] = CellsInside(polygons[i].polygon, grid));

        // But the heights do, since a later file starts from the heights that the earlier files set.
        var heights = new Dictionary<long, short>();
        var records = new List<LevelingRecord>();
        var done = new HashSet<long>();
        int currentFile = -1;
        for (int i = 0; i < polygons.Count; i++)
        {
            var (fileIndex, level, polygon) = polygons[i];
            if (fileIndex != currentFile)
            {
                done.Clear();
                currentFile = fileIndex;
            }

            float keep = 1.0f - polygon.Percentage / 100.0f;
            foreach (long cell in cells[i])
            {
                if (!done.Add(cell)) continue;
                float old = heights.TryGetValue(cell, out short leveled) ? leveled : rawFeet(cell);
                short height = (short)(int)(level + (old - level) * keep);
                heights[cell] = height;
                records.Add(new LevelingRecord((int)(cell % samples), (int)(cell / samples), height));
            }
        }
        return records;
    }

    /// <summary>
    /// The heightmap cells that a polygon levels, as row-major indexes, in the order that BMS levels them.
    /// </summary>
    internal static List<long> CellsInside(TerrainLevelPolygon polygon, Grid grid)
    {
        var cells = new List<long>();
        int count = polygon.Points.Count;
        // BMS treats every point as outside a polygon with fewer than 3 points.
        if (count < 3) return cells;

        var xs = new double[count];
        var ys = new double[count];
        float minX = float.MaxValue, maxX = -float.MaxValue;
        float minY = float.MaxValue, maxY = -float.MaxValue;
        for (int i = 0; i < count; i++)
        {
            var (x, y) = polygon.Points[i];
            minX = Math.Min(minX, x);
            maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y);
            maxY = Math.Max(maxY, y);
            xs[i] = x;
            ys[i] = y;
        }

        // The extra cell on each side allows for float rounding in the grid points.
        int xFrom = (int)MathF.Floor(minX / grid.Scale) - 1;
        int yFrom = (int)MathF.Floor(minY / grid.Scale) - 1;
        int xTo = (int)MathF.Ceiling(maxX / grid.Scale) + 1;
        int yTo = (int)MathF.Ceiling(maxY / grid.Scale) + 1;

        for (int xi = xFrom; xi <= xTo; xi++)
        {
            float x = (float)(xi * grid.Scale);
            for (int yi = yFrom; yi <= yTo; yi++)
            {
                float y = (float)(yi * grid.Scale);
                if (!PointInPolygon(x, y, xs, ys)) continue;

                double gridX = -grid.Offset + (double)y * grid.FeetToGrid;
                double gridZ = -grid.Offset + (double)x * grid.FeetToGrid;
                if (Math.Abs(gridX) > grid.Offset || Math.Abs(gridZ) > grid.Offset) continue;

                int col = (int)Math.Round(gridX + 0.5 * grid.MapSize, MidpointRounding.AwayFromZero);
                int row = (int)Math.Round(-(gridZ - 0.5 * grid.MapSize), MidpointRounding.AwayFromZero);
                if (row < 0 || row >= grid.Samples - 1 || col < 0 || col >= grid.Samples - 1) continue;

                cells.Add((long)row * grid.Samples + col);
            }
        }
        return cells;
    }

    /// <summary>
    /// An even-odd point-in-polygon test, where a point on an edge counts as inside.
    /// </summary>
    internal static bool PointInPolygon(double px, double py, double[] xs, double[] ys)
    {
        bool inside = false;
        for (int i = 0, j = xs.Length - 1; i < xs.Length; j = i++)
        {
            double x1 = xs[j], y1 = ys[j], x2 = xs[i], y2 = ys[i];
            // Positive when the point is to the left of the edge from (x1, y1) to (x2, y2).
            double cross = (x2 - x1) * (py - y2) - (y2 - y1) * (px - x2);
            if (cross == 0
                && px >= Math.Min(x1, x2) && px <= Math.Max(x1, x2)
                && py >= Math.Min(y1, y2) && py <= Math.Max(y1, y2))
            {
                return true;
            }
            // Count the edges that cross the line y = py to the right of the point.
            if ((y1 > py) != (y2 > py) && (cross > 0) == (y2 > y1))
            {
                inside = !inside;
            }
        }
        return inside;
    }

    /// <summary>
    /// The BMS terrain grid, with the same float values as BMS.
    /// </summary>
    internal readonly struct Grid
    {
        public readonly int Samples;
        /// <summary>Cell size, in feet</summary>
        public readonly float Scale;
        public readonly float FeetToGrid;
        /// <summary>The last row and column, as a float</summary>
        public readonly float MapSize;
        /// <summary>Half of <see cref="MapSize"/>, which is the center of the map</summary>
        public readonly float Offset;

        public Grid(int samples, uint theaterSizeMeters)
        {
            Samples = samples;
            float samplesF = samples;
            MapSize = samplesF - 1.0f;
            Offset = MapSize / 2.0f;
            float meterRes = theaterSizeMeters / samplesF;
            Scale = meterRes * MetersToFeet;
            FeetToGrid = 1.0f / Scale;
        }
    }
}

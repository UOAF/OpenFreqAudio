using System.Globalization;

namespace OpenFreqAudio.TerrainSampling;

/// <summary>
/// The files that OpenFreq reads for the terrain of a BMS theater.
/// </summary>
/// <param name="HeightmapPath">The heightmap: square, int16 feet</param>
/// <param name="WaterMapPath">The water map, or null if it does not exist</param>
/// <param name="TheaterTxtPath">Theater.txt, or null if it does not exist</param>
/// <param name="LevelingDir">The folder with the terrain leveling files (TLD*.TPB), or null if unknown</param>
public sealed record TheaterTerrainFiles(
    string HeightmapPath, string? WaterMapPath, string? TheaterTxtPath, string? LevelingDir)
{
    /// <param name="newTerrainDir">The theater's NewTerrain folder</param>
    /// <param name="objectDir">The theater's objects folder, or null if unknown</param>
    public static TheaterTerrainFiles FromNewTerrainDir(string newTerrainDir, string? objectDir)
        => FromHeightmapPath(FindPath(newTerrainDir, "HeightMaps", "HeightMap.raw"), objectDir);

    /// <summary>
    /// Finds the other files next to a heightmap, which BMS keeps in NewTerrain\HeightMaps.
    /// </summary>
    /// <param name="objectDir">The theater's objects folder, or null if unknown</param>
    public static TheaterTerrainFiles FromHeightmapPath(string heightmapPath, string? objectDir)
    {
        string heightmapsDir = Path.GetDirectoryName(heightmapPath) ?? "";
        string newTerrainDir = Path.GetDirectoryName(heightmapsDir) ?? "";
        return new TheaterTerrainFiles(
            heightmapPath,
            ExistingFileOrNull(FindPath(heightmapsDir, "WaterHeightMap.raw")),
            ExistingFileOrNull(FindPath(newTerrainDir, "Theater.txt")),
            objectDir == null ? null : FindPath(objectDir, "TerrainRelatedData"));
    }

    /// <summary>
    /// Joins names to a folder. Where a name does not exist as written,
    /// it uses an existing entry whose name differs only in case.
    /// </summary>
    /// <remarks>
    /// Theaters write the same names with different case, such as "HeightMaps" and "Heightmaps".
    /// This matters only where paths depend on case, which is not true on Windows.
    /// </remarks>
    public static string FindPath(string dir, params string[] names)
    {
        string path = dir;
        foreach (var name in names)
        {
            string next = Path.Combine(path, name);
            if (!Path.Exists(next) && Directory.Exists(path))
            {
                next = Directory.EnumerateFileSystemEntries(path)
                    .FirstOrDefault(e => string.Equals(Path.GetFileName(e), name, StringComparison.OrdinalIgnoreCase))
                    ?? next;
            }
            path = next;
        }
        return path;
    }

    private static string? ExistingFileOrNull(string path) => File.Exists(path) ? path : null;
}

/// <summary>
/// The values that OpenFreq reads from a theater's NewTerrain\Theater.txt.
/// Each one is null if the file does not have it.
/// </summary>
public sealed record TheaterTxt(int? SizeKm, string? Projection, double? CenterLat, double? CenterLon)
{
    public static TheaterTxt Read(string path) => Parse(File.ReadAllLines(path));

    public static TheaterTxt Parse(IEnumerable<string> lines)
    {
        int? sizeKm = null;
        string? projection = null;
        double? centerLat = null, centerLon = null;

        foreach (var line in lines)
        {
            if (TryGetValue(line, "Theater size in KM", out var size))
            {
                // BMS reads the size as a whole number of km.
                var digits = new string(size.TakeWhile(char.IsAsciiDigit).ToArray());
                if (int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var km)) sizeKm = km;
            }
            else if (TryGetValue(line, "Projection string", out var proj))
            {
                projection = proj;
            }
            else if (TryGetValue(line, "Center latitude", out var lat))
            {
                if (double.TryParse(lat, CultureInfo.InvariantCulture, out var v)) centerLat = v;
            }
            else if (TryGetValue(line, "Center longitude", out var lon))
            {
                if (double.TryParse(lon, CultureInfo.InvariantCulture, out var v)) centerLon = v;
            }
        }

        return new TheaterTxt(sizeKm, projection, centerLat, centerLon);
    }

    private static bool TryGetValue(string line, string key, out string value)
    {
        value = "";
        if (!line.StartsWith(key + "=", StringComparison.Ordinal)) return false;
        value = line[(key.Length + 1)..].Trim();
        return true;
    }
}

using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace OpenFreqAudio.TerrainSampling;

/// <summary>
/// The terrain of a BMS theater, loaded as BMS loads it:
/// the heightmap, leveled under airbases, then raised to the water surface.
/// </summary>
public sealed class TheaterTerrain : IDisposable
{
    private const uint DefaultSizeKm = 1024;

    public HeightPyramid Pyramid { get; }

    /// <summary>Heightmap rows and columns</summary>
    public int Samples => Pyramid.Width;

    /// <summary>The width and height of the theater</summary>
    public uint SizeMeters { get; }

    public double CellSizeMeters => (double)SizeMeters / Samples;

    private TheaterTerrain(HeightPyramid pyramid, uint sizeMeters)
    {
        Pyramid = pyramid;
        SizeMeters = sizeMeters;
    }

    /// <summary>
    /// Loads the terrain. Without a water map, no cell is water.
    /// Without leveling files, or if they cannot be read, no cell is leveled.
    /// </summary>
    public static TheaterTerrain Load(TheaterTerrainFiles files, ILogger logger)
    {
        var stopwatch = Stopwatch.StartNew();
        logger.LogInformation(
            "Loading terrain: heightmap {Heightmap}, water map {WaterMap}, Theater.txt {TheaterTxt}, leveling folder {LevelingDir}",
            files.HeightmapPath, files.WaterMapPath ?? "none", files.TheaterTxtPath ?? "none", files.LevelingDir ?? "none");

        // Like BMS, get the map size from the heightmap file, and the theater size from Theater.txt.
        int samples = ReadSamples(files.HeightmapPath);
        uint sizeMeters = ReadSizeMeters(files, logger);

        if (files.WaterMapPath == null)
        {
            logger.LogWarning("Found no water map next to {Heightmap}. No terrain will be water.", files.HeightmapPath);
        }

        var leveling = LoadLeveling(files, samples, sizeMeters, logger);
        var pyramid = HeightPyramid.FromFile(files.HeightmapPath, samples, samples, files.WaterMapPath, leveling, logger);
        var (dry, allWater, mixed) = pyramid.CountWaterClasses();
        logger.LogInformation(
            "Loaded {Samples}x{Samples} terrain over {Km} km in {Ms} ms: {Blocks} leveled blocks, L1 cells {Dry} dry, {AllWater} water, {Mixed} mixed",
            samples, samples, sizeMeters / 1000, stopwatch.ElapsedMilliseconds, pyramid.OverlayBlockCount, dry, allWater, mixed);
        var (overlay, l1Words) = pyramid.LevelingAndWaterBytes;
        logger.LogInformation(
            "Leveling and water use {RamMiB:F1} MiB of RAM: overlay {OverlayMiB:F1} MiB, L1 words {L1MiB:F1} MiB",
            (overlay + l1Words) / (1024.0 * 1024), overlay / (1024.0 * 1024), l1Words / (1024.0 * 1024));
        return new TheaterTerrain(pyramid, sizeMeters);
    }

    public void Dispose() => Pyramid.Dispose();

    /// <summary>
    /// BMS heightmaps are square maps of int16 samples, so we get their size from the file size.
    /// </summary>
    private static int ReadSamples(string heightmapPath)
    {
        long samples = new FileInfo(heightmapPath).Length / 2;
        int width = (int)Math.Sqrt(samples);
        if ((long)width * width != samples)
        {
            throw new InvalidDataException($"{heightmapPath} is not a square map of int16 samples");
        }
        return width;
    }

    private static uint ReadSizeMeters(TheaterTerrainFiles files, ILogger logger)
    {
        int? km = files.TheaterTxtPath == null ? null : TheaterTxt.Read(files.TheaterTxtPath).SizeKm;
        if (km is not > 0)
        {
            logger.LogWarning("Found no theater size in {TheaterTxt}. Using {Km} km.",
                files.TheaterTxtPath ?? "Theater.txt", DefaultSizeKm);
            return DefaultSizeKm * 1000;
        }
        return (uint)km.Value * 1000;
    }

    /// <summary>
    /// Runs the BMS terrain leveling on the theater's leveling files.
    /// </summary>
    /// <returns>The leveled cells, or null to load the terrain without leveling</returns>
    private static List<LevelingRecord>? LoadLeveling(TheaterTerrainFiles files, int samples, uint sizeMeters,
        ILogger logger)
    {
        if (files.LevelingDir == null || !Directory.Exists(files.LevelingDir))
        {
            logger.LogWarning("Found no terrain leveling folder ({LevelingDir}). Loading terrain without leveling.",
                files.LevelingDir ?? "unknown");
            return null;
        }

        try
        {
            var stopwatch = Stopwatch.StartNew();
            using var raw = new DEMReader(files.HeightmapPath, samples, samples);
            var records = BmsTerrainLeveling.Load(files.LevelingDir, samples, sizeMeters, raw.Sample, logger);
            logger.LogInformation("Leveled {Count} terrain cells from {LevelingDir} in {Ms} ms",
                records.Count, files.LevelingDir, stopwatch.ElapsedMilliseconds);
            return records;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not level terrain from {LevelingDir}. Loading terrain without leveling.",
                files.LevelingDir);
            return null;
        }
    }
}

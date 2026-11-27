using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using OpenFreqAudio.TerrainSampling;

namespace OpenFreqAudio.Tests;

/// <summary>
/// Tests for loading a theater's terrain from its files.
/// </summary>
public class TheaterTerrainTests
{
    private const int Samples = 64;
    private const short GroundFeet = 100;
    private const short SeaFloorFeet = -20;

    /// <summary>
    /// Writes a theater like BMS keeps it: NewTerrain\HeightMaps\HeightMap.raw, and optional other files.
    /// The ground is 100 ft, except for a sea floor at -20 ft in the 8x8 cells at the top left.
    /// </summary>
    /// <returns>The heightmap path</returns>
    private static string WriteTheater(string dir, int width, int height, bool water = false,
        string? theaterTxt = null, string? levelingFile = null)
    {
        string heightmaps = Directory.CreateDirectory(Path.Combine(dir, "NewTerrain", "HeightMaps")).FullName;
        var ground = new short[width * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                ground[y * width + x] = x < 8 && y < 8 ? SeaFloorFeet : GroundFeet;
        string heightmapPath = Path.Combine(heightmaps, "HeightMap.raw");
        File.WriteAllBytes(heightmapPath, MemoryMarshal.AsBytes(ground.AsSpan()).ToArray());

        if (water)
        {
            // An 8x8 water map at 0 ft. Each water cell covers 8x8 heightmap cells.
            File.WriteAllBytes(Path.Combine(heightmaps, "WaterHeightMap.raw"), new byte[8 * 8 * sizeof(short)]);
        }
        if (theaterTxt != null)
        {
            File.WriteAllText(Path.Combine(dir, "NewTerrain", "Theater.txt"), theaterTxt);
        }
        if (levelingFile != null)
        {
            string levelingDir = Directory.CreateDirectory(Path.Combine(dir, "objects", "TerrainRelatedData")).FullName;
            File.WriteAllText(Path.Combine(levelingDir, "TLD_00001.TPB"), levelingFile);
        }
        return heightmapPath;
    }

    [Fact]
    public void Load_ReadsTheSizes_LevelsTheGround_AndAddsWater()
    {
        using var dir = new TempDir();
        // Over 2 km, a cell is 31.25 m. The polygon covers grid points 11 to 13 north and 21 to 23 east.
        const float s = 31.25f * (100f / 30.48f);
        string Point(float xi, float yi) => string.Create(CultureInfo.InvariantCulture,
            $"terrain_level_point {{ sim_grid_pos_x: {xi * s:R} sim_grid_pos_y: {yi * s:R} }}");
        string leveling =
            "terrain_level_data { terrain_level: 300 terrain_level_polygon { " +
            Point(10.5f, 20.5f) + Point(13.5f, 20.5f) + Point(13.5f, 23.5f) + Point(10.5f, 23.5f) + " } }";
        string heightmapPath = WriteTheater(dir.Path, Samples, Samples, water: true,
            theaterTxt: "Theater name=Test\r\nTheater size in KM=2\r\n", levelingFile: leveling);

        var files = TheaterTerrainFiles.FromHeightmapPath(heightmapPath, Path.Combine(dir.Path, "objects"));
        using var terrain = TheaterTerrain.Load(files, NullLogger.Instance);

        Assert.Equal(Samples, terrain.Samples);
        Assert.Equal(2000u, terrain.SizeMeters);
        Assert.Equal(31.25, terrain.CellSizeMeters);
        // Grid point (xi, yi) is row 63 - xi, column yi.
        Assert.Equal(300, terrain.Pyramid.SampleNativeFeet(22, Samples - 1 - 12));
        Assert.Equal(GroundFeet, terrain.Pyramid.SampleNativeFeet(40, 40));
        Assert.True(terrain.Pyramid.IsWater(3, 3));
        Assert.Equal(0, terrain.Pyramid.SampleNativeFeet(3, 3));
        Assert.False(terrain.Pyramid.IsWater(40, 40));
        // One 32x32 overlay block and 2x2 L1 words, 2 bytes per value
        Assert.Equal((2048L, 8L), terrain.Pyramid.LevelingAndWaterBytes);
    }

    [Fact]
    public void Load_WithOnlyAHeightmap_Uses1024Km_NoWater_AndNoLeveling()
    {
        using var dir = new TempDir();
        string heightmapPath = WriteTheater(dir.Path, Samples, Samples);

        using var terrain = TheaterTerrain.Load(TheaterTerrainFiles.FromHeightmapPath(heightmapPath, null),
            NullLogger.Instance);

        Assert.Equal(1_024_000u, terrain.SizeMeters);
        Assert.Equal(0, terrain.Pyramid.OverlayBlockCount);
        Assert.False(terrain.Pyramid.IsWater(3, 3));
        Assert.Equal(SeaFloorFeet, terrain.Pyramid.SampleNativeFeet(3, 3));
        Assert.Equal((0L, 8L), terrain.Pyramid.LevelingAndWaterBytes);
    }

    [Fact]
    public void Load_NonSquareHeightmap_Throws()
    {
        using var dir = new TempDir();
        string heightmapPath = WriteTheater(dir.Path, Samples, Samples / 2);

        Assert.Throws<InvalidDataException>(() =>
            TheaterTerrain.Load(TheaterTerrainFiles.FromHeightmapPath(heightmapPath, null), NullLogger.Instance));
    }
}

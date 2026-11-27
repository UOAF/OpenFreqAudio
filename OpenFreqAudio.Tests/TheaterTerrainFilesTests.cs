using OpenFreqAudio.TerrainSampling;

namespace OpenFreqAudio.Tests;

/// <summary>
/// Tests for finding a theater's terrain files, and reading Theater.txt.
/// </summary>
public class TheaterTerrainFilesTests
{
    [Fact]
    public void TheaterTxt_ReadsSize_WithoutMinOrMaxHeight()
    {
        // Balkans: CRLF line endings, and no "Min height" or "Max height" lines.
        const string text =
            "Theater name=Balkans\r\nTheater size in KM=1024\r\nMap size in pixels=32768\r\n" +
            "Center latitude=41.8327\r\nCenter longitude=16.4191\r\n" +
            "Projection string=+proj=tmerc +lon_0=16.4191 +ellps=WGS84 +k=0.9996 +units=m +x_0=512000 +y_0=-4.1192e+06";
        var txt = TheaterTxt.Parse(text.Split('\n'));

        Assert.Equal(1024, txt.SizeKm);
        Assert.Equal(41.8327, txt.CenterLat);
        Assert.Equal(16.4191, txt.CenterLon);
        Assert.StartsWith("+proj=tmerc", txt.Projection);
    }

    [Fact]
    public void TheaterTxt_MissingSize_IsNull()
    {
        Assert.Null(TheaterTxt.Parse(["Theater name=X"]).SizeKm);
    }

    [Fact]
    public void FromHeightmapPath_FindsSiblingFiles_WithoutRegardToCase()
    {
        using var dir = new TempDir();
        string heightmaps = Directory.CreateDirectory(Path.Combine(dir.Path, "NewTerrain", "Heightmaps")).FullName;
        File.WriteAllBytes(Path.Combine(heightmaps, "Heightmap.raw"), []);
        File.WriteAllBytes(Path.Combine(heightmaps, "WaterHeightmap.raw"), []);
        File.WriteAllText(Path.Combine(dir.Path, "NewTerrain", "Theater.txt"), "");

        var files = TheaterTerrainFiles.FromNewTerrainDir(Path.Combine(dir.Path, "NewTerrain"), null);

        Assert.True(File.Exists(files.HeightmapPath));
        Assert.NotNull(files.WaterMapPath);
        Assert.NotNull(files.TheaterTxtPath);
        Assert.Null(files.LevelingDir);
    }
}

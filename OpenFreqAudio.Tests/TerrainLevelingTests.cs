using OpenFreqAudio.TerrainSampling;

namespace OpenFreqAudio.Tests;

/// <summary>
/// Tests for the BMS terrain leveling files and algorithm.
/// </summary>
public class TerrainLevelingTests
{
    // A 64x64 map over 2 km has 31.25 m cells, like the stock theaters.
    private const int Samples = 64;
    private const uint SizeMeters = 2000;
    // BMS's cell size in feet, as a float
    private const float S = 31.25f * (100f / 30.48f);

    /// <summary>A polygon with corners at the given grid positions (in cells), as BMS sim feet</summary>
    private static TerrainLevelPolygon Polygon(float percentage, params (float xi, float yi)[] corners)
    {
        var polygon = new TerrainLevelPolygon { Percentage = percentage };
        foreach (var (xi, yi) in corners) polygon.Points.Add((xi * S, yi * S));
        return polygon;
    }

    private static TerrainLevelPolygon Rectangle(float percentage, float x0, float y0, float x1, float y1)
        => Polygon(percentage, (x0, y0), (x1, y0), (x1, y1), (x0, y1));

    private static TerrainLevelData Data(float level, params TerrainLevelPolygon[] polygons)
    {
        var data = new TerrainLevelData { LevelFeet = level };
        data.Polygons.AddRange(polygons);
        return data;
    }

    private static List<LevelingRecord> Build(Func<long, short> raw, params TerrainLevelData[][] files)
        => BmsTerrainLeveling.Build(files, Samples, SizeMeters, raw);

    [Fact]
    public void Square_LevelsTheCellsInside_InBmsOrder()
    {
        var records = Build(_ => 0, [Data(100, Rectangle(100, 10.5f, 20.5f, 13.5f, 23.5f))]);

        // North index xi is the outer loop, and row = 63 - xi. East index yi is the column.
        var expected = new List<LevelingRecord>();
        foreach (int xi in new[] { 11, 12, 13 })
            foreach (int yi in new[] { 21, 22, 23 })
                expected.Add(new LevelingRecord(yi, Samples - 1 - xi, 100));
        Assert.Equal(expected, records);
    }

    [Fact]
    public void PointsOnEdgesAndCorners_AreInside()
    {
        var records = Build(_ => 0, [Data(100, Rectangle(100, 10, 20, 12, 22))]);
        Assert.Equal(9, records.Count);
    }

    [Fact]
    public void PolygonWithFewerThan3Points_LevelsNothing()
    {
        var records = Build(_ => 0, [Data(100, Polygon(100, (10, 20), (12, 22)))]);
        Assert.Empty(records);
    }

    [Theory]
    [InlineData(100, 50, 41, 70)]   // 100 + (41 - 100) * 0.5 = 70.5, truncated
    [InlineData(-10, 50, -1, -5)]   // -10 + 9 * 0.5 = -5.5, truncated toward 0
    [InlineData(1180, 100, 900, 1180)]
    [InlineData(500, 0, 321, 321)]
    public void Height_MovesTowardTheLevel_AndTruncates(int level, int percentage, int raw, int expected)
    {
        var records = Build(_ => (short)raw, [Data(level, Rectangle(percentage, 10.5f, 20.5f, 11.5f, 21.5f))]);
        Assert.Equal(expected, Assert.Single(records).HeightFeet);
    }

    [Fact]
    public void InOneFile_TheFirstPolygonWins()
    {
        var records = Build(_ => 0,
            [Data(100, Rectangle(100, 10.5f, 20.5f, 13.5f, 23.5f)), Data(200, Rectangle(100, 10.5f, 20.5f, 13.5f, 23.5f))]);
        Assert.Equal(9, records.Count);
        Assert.All(records, r => Assert.Equal(100, r.HeightFeet));
    }

    [Fact]
    public void ALaterFile_LevelsAgainFromTheEarlierHeight()
    {
        var polygon = Rectangle(50, 10.5f, 20.5f, 13.5f, 23.5f);
        var records = Build(_ => 0, [Data(100, polygon)], [Data(100, polygon)]);

        Assert.Equal(18, records.Count);
        Assert.All(records.Take(9), r => Assert.Equal(50, r.HeightFeet));
        Assert.All(records.Skip(9), r => Assert.Equal(75, r.HeightFeet));
    }

    [Fact]
    public void LastRowAndColumn_AreSkipped()
    {
        // Covers xi 0 and 1 (rows 63 and 62), and yi 62 and 63 (columns 62 and 63).
        var records = Build(_ => 0, [Data(100, Rectangle(100, -0.5f, 61.5f, 1.5f, 63.5f))]);
        Assert.Equal(new LevelingRecord(62, 62, 100), Assert.Single(records));
    }

    [Fact]
    public void PolygonLargerThan500Cells_IsLeveledWhole()
    {
        // A polygon 600 cells long in xi and 2 cells wide in yi, on a map big enough to hold it.
        // BMS levels only xi 11 to 510, which is 500 cells past the minimum corner.
        const int samples = 2048;
        var polygon = Rectangle(100, 10.5f, 20.5f, 610.5f, 22.5f);
        var records = BmsTerrainLeveling.Build([[Data(100, polygon)]], samples, samples * 125 / 4, _ => 0);

        Assert.Equal(600 * 2, records.Count);
        Assert.Equal(samples - 1 - 610, records.Min(r => r.Y));
    }

    [Fact]
    public void PointInPolygon_HandlesConcaveShapesAndEdges()
    {
        // An L shape with its notch at the top right
        double[] xs = [0, 4, 4, 2, 2, 0];
        double[] ys = [0, 0, 2, 2, 4, 4];

        Assert.True(BmsTerrainLeveling.PointInPolygon(1, 1, xs, ys));
        Assert.True(BmsTerrainLeveling.PointInPolygon(1, 3, xs, ys));
        Assert.False(BmsTerrainLeveling.PointInPolygon(3, 3, xs, ys));
        Assert.False(BmsTerrainLeveling.PointInPolygon(5, 1, xs, ys));
        Assert.False(BmsTerrainLeveling.PointInPolygon(-1, 2, xs, ys));
        // Vertices and edges count as inside.
        Assert.True(BmsTerrainLeveling.PointInPolygon(2, 2, xs, ys));
        Assert.True(BmsTerrainLeveling.PointInPolygon(3, 2, xs, ys));
        Assert.True(BmsTerrainLeveling.PointInPolygon(4, 1, xs, ys));
        Assert.True(BmsTerrainLeveling.PointInPolygon(0, 4, xs, ys));
        // A point level with a vertex, but outside
        Assert.False(BmsTerrainLeveling.PointInPolygon(5, 2, xs, ys));
    }

    [Fact]
    public void Parser_ReadsTheSchema_WithDefaults()
    {
        const string text =
            "terrain_level_data {\r\n" +
            "  terrain_level: 1180\r\n" +
            "  terrain_level_polygon {\r\n" +
            "    terrain_level_point {\r\n" +
            "      sim_grid_pos_x: 3.22931e+06\r\n" +
            "      sim_grid_pos_y: -1189613.12\r\n" +
            "    }\r\n" +
            "    terrain_level_point { sim_grid_pos_y: 7 }\r\n" +
            "  }\r\n" +
            "  terrain_level_polygon { terrain_leveling_percentage: 66.67 }\r\n" +
            "}\r\n" +
            "# a comment\r\n" +
            "terrain_level_data {\r\n}\r\n";
        var data = TerrainLevelingParser.Parse(text, out var error);

        Assert.Null(error);
        Assert.Equal(2, data.Count);
        Assert.Equal(1180f, data[0].LevelFeet);
        Assert.Equal(2, data[0].Polygons.Count);
        Assert.Equal(100f, data[0].Polygons[0].Percentage);
        Assert.Equal(new List<(float, float)> { (3.22931e+06f, -1189613.12f), (0f, 7f) }, data[0].Polygons[0].Points);
        Assert.Equal(66.67f, data[0].Polygons[1].Percentage);
        Assert.Equal(0f, data[1].LevelFeet);
        Assert.Empty(data[1].Polygons);
    }

    [Fact]
    public void Parser_EmptyFile_HasNoEntries()
    {
        Assert.Empty(TerrainLevelingParser.Parse("", out var error));
        Assert.Null(error);
    }

    [Fact]
    public void Parser_StopsAtAnError_AndKeepsWhatItRead()
    {
        var data = TerrainLevelingParser.Parse(
            "terrain_level_data { terrain_level: 5 }\nterrain_level_data { bogus: 1 }\nterrain_level_data { }", out var error);

        Assert.NotNull(error);
        Assert.Equal(2, data.Count);
        Assert.Equal(5f, data[0].LevelFeet);
    }

    [Fact]
    public void ListFiles_TakesOnlyTldFiles_InNameOrderWithoutCase()
    {
        using var dir = new TempDir();
        foreach (var name in new[] { "TLD_00002.TPB", "tld_00001.tpb", "TLD_-0001.TPB", "ORD_00001.TPB", "SPD_1.TPB", "TLD_1.txt" })
        {
            File.WriteAllText(Path.Combine(dir.Path, name), "");
        }

        var files = BmsTerrainLeveling.ListFiles(dir.Path).Select(Path.GetFileName).ToArray();

        Assert.Equal(new[] { "TLD_-0001.TPB", "tld_00001.tpb", "TLD_00002.TPB" }, files);
    }
}

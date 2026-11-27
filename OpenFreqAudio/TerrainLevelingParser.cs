using System.Globalization;
using System.Text.RegularExpressions;

namespace OpenFreqAudio.TerrainSampling;

/// <summary>A terrain_level_data entry: a target height, and the polygons that level toward it</summary>
public sealed class TerrainLevelData
{
    public float LevelFeet { get; set; }
    public List<TerrainLevelPolygon> Polygons { get; } = [];
}

/// <summary>A terrain_level_polygon entry</summary>
public sealed class TerrainLevelPolygon
{
    /// <summary>How far to move each height toward the target, from 0 to 100</summary>
    public float Percentage { get; set; } = 100;

    /// <summary>The corners, in sim feet. X is north, and Y is east.</summary>
    public List<(float X, float Y)> Points { get; } = [];
}

/// <summary>
/// Parses BMS terrain leveling files (TLD*.TPB). They use the protobuf text format, with this schema:
/// <code>
/// terrain_level_data {                  // repeated
///   terrain_level: 1180                 // target height in feet, default 0
///   terrain_level_polygon {             // repeated
///     terrain_leveling_percentage: 100  // default 100
///     terrain_level_point {             // repeated
///       sim_grid_pos_x: 3048759.5       // sim north, feet
///       sim_grid_pos_y: 1189613.12      // sim east, feet
///     }
///   }
/// }
/// </code>
/// All values are 32-bit floats.
/// </summary>
public static partial class TerrainLevelingParser
{
    /// <summary>
    /// Parses one file. Like the protobuf parser, it stops at an error,
    /// and keeps what it read before the error.
    /// </summary>
    /// <param name="error">A description of the first error, or null if there is none</param>
    public static List<TerrainLevelData> Parse(string text, out string? error)
    {
        var result = new List<TerrainLevelData>();
        // The names of the messages that we are in
        var open = new Stack<string>();
        string[] tokens = Token().Matches(text).Select(m => m.Value).Where(t => t[0] != '#').ToArray();
        int i = 0;
        error = null;
        while (i < tokens.Length && error == null)
        {
            string name = tokens[i++];
            if (name == "}")
            {
                if (!open.TryPop(out _)) error = "Unexpected '}'";
                continue;
            }

            string parent = open.TryPeek(out var p) ? p : "";
            if (i < tokens.Length && tokens[i] == ":") i++;
            if (i < tokens.Length && tokens[i] == "{")
            {
                i++;
                switch (parent, name)
                {
                    case ("", "terrain_level_data"):
                        result.Add(new TerrainLevelData());
                        break;
                    case ("terrain_level_data", "terrain_level_polygon"):
                        result[^1].Polygons.Add(new TerrainLevelPolygon());
                        break;
                    case ("terrain_level_polygon", "terrain_level_point"):
                        result[^1].Polygons[^1].Points.Add((0, 0));
                        break;
                    default:
                        error = $"Unknown message \"{name}\" in \"{parent}\"";
                        continue;
                }
                open.Push(name);
                continue;
            }

            if (i >= tokens.Length || !TryParseFloat(tokens[i++], out float value))
            {
                error = $"\"{name}\" has no number";
                continue;
            }
            switch (parent, name)
            {
                case ("terrain_level_data", "terrain_level"):
                    result[^1].LevelFeet = value;
                    break;
                case ("terrain_level_polygon", "terrain_leveling_percentage"):
                    result[^1].Polygons[^1].Percentage = value;
                    break;
                case ("terrain_level_point", "sim_grid_pos_x"):
                    var points = result[^1].Polygons[^1].Points;
                    points[^1] = (value, points[^1].Y);
                    break;
                case ("terrain_level_point", "sim_grid_pos_y"):
                    points = result[^1].Polygons[^1].Points;
                    points[^1] = (points[^1].X, value);
                    break;
                default:
                    error = $"Unknown field \"{name}\" in \"{parent}\"";
                    break;
            }
        }
        if (error == null && open.Count > 0) error = $"\"{open.Peek()}\" has no '}}'";
        return result;
    }

    /// <summary>
    /// Like protobuf, parses a double, then rounds it to a float.
    /// A float can end with 'f'.
    /// </summary>
    private static bool TryParseFloat(string token, out float value)
    {
        bool ok = double.TryParse(token.TrimEnd('f', 'F'), NumberStyles.Float, CultureInfo.InvariantCulture, out var d);
        value = (float)d;
        return ok;
    }

    // A comment from '#' to the end of the line, a symbol, or a word (a name or a number).
    // Matches skip white space, and the ';' or ',' that can end a field.
    [GeneratedRegex(@"#[^\n]*|[{}:]|[^\s{}:;,#]+")]
    private static partial Regex Token();
}

using Microsoft.Extensions.Logging.Abstractions;
using OpenFreqAudio.TerrainSampling;

namespace OpenFreqAudio.Tests
{
    /// <summary>
    /// Builds a synthetic DEM on disk and wires up a <see cref="FastPathAudioSim"/> over it.
    /// Origin = (0,0) and cellSize defaults to 1 m, so by default world-x equals the
    /// DEM column and a horizontal path's along-track distance equals (sampleX - txX) in meters.
    /// Pass a larger cellSize for long paths.
    ///
    /// The DEM stores int16 feet; HeightPyramid/FastPathAudioSim convert with *0.3048, so
    /// elevations given in meters round-trip to within ~0.15 m of the requested meters.
    /// </summary>
    internal sealed class TerrainHarness : IDisposable
    {
        private const double FeetPerMeter = 1.0 / 0.3048;

        public FastPathAudioSim Sim { get; }
        public HeightPyramid Pyramid { get; }
        private readonly string _path;
        private readonly string? _waterPath;

        /// <summary>
        /// Terrain varies along columns/x, and is constant along rows/y.
        /// If <paramref name="waterMetersByCol"/> is given, the water map has the DEM's resolution,
        /// and the map is made square (BMS water maps are square).
        /// </summary>
        public TerrainHarness(int width, int height, Func<int, double> elevationMetersByCol,
            double cellSizeMeters = 1.0, Func<int, double>? waterMetersByCol = null)
            : this(width, waterMetersByCol == null ? height : Math.Max(width, height),
                (col, _) => ToFeet(elevationMetersByCol(col)), cellSizeMeters,
                waterMetersByCol == null ? null : (col, _) => ToFeet(waterMetersByCol(col)),
                waterRatio: 1)
        {
        }

        /// <param name="groundFeet">Raw heightmap feet at (col, row)</param>
        /// <param name="waterFeet">Water map feet at (water col, water row), or null for no water map</param>
        /// <param name="waterRatio">Base cells per water map pixel, on each axis</param>
        /// <param name="leveling">Leveled heights to apply over the raw heightmap</param>
        public TerrainHarness(int width, int height, Func<int, int, short> groundFeet, double cellSizeMeters = 1.0,
            Func<int, int, short>? waterFeet = null, int waterRatio = 1, IReadOnlyList<LevelingRecord>? leveling = null)
        {
            // HeightPyramid requires a DEM at least 32×32 (its first level is a 32× max-pool).
            // The 1-D constructor varies terrain only along columns, so padding rows is behaviourally inert.
            width = Math.Max(width, 32);
            height = Math.Max(height, 32);

            _path = WriteMap(width, height, groundFeet);
            if (waterFeet != null)
            {
                _waterPath = WriteMap(width / waterRatio, height / waterRatio, waterFeet);
            }

            Pyramid = HeightPyramid.FromFile(_path, width, height, _waterPath, leveling);
            Sim = new FastPathAudioSim(Pyramid, originX: 0.0, originY: 0.0, cellSizeMeters: cellSizeMeters,
                NullLogger<FastPathAudioSim>.Instance);
        }

        private static short ToFeet(double meters) => (short)Math.Round(meters * FeetPerMeter);

        private static string WriteMap(int width, int height, Func<int, int, short> feetAt)
        {
            string path = Path.Combine(Path.GetTempPath(), $"ofa_dem_{Guid.NewGuid():N}.bin");
            var bytes = new byte[(long)width * height * 2];
            for (int row = 0; row < height; row++)
            {
                for (int col = 0; col < width; col++)
                {
                    short raw = feetAt(col, row);
                    long idx = ((long)row * width + col) * 2;
                    bytes[idx] = (byte)(raw & 0xFF);
                    bytes[idx + 1] = (byte)((raw >> 8) & 0xFF);
                }
            }
            File.WriteAllBytes(path, bytes);
            return path;
        }

        public void Dispose()
        {
            Pyramid.Dispose();
            try { File.Delete(_path); } catch { /* temp file best-effort */ }
            if (_waterPath != null)
            {
                try { File.Delete(_waterPath); } catch { /* temp file best-effort */ }
            }
        }
    }
}

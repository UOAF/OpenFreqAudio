using OpenFreqAudio.TerrainSampling;

namespace OpenFreqAudio.Tests
{
    /// <summary>
    /// Tests for the ground surface between the heightmap samples.
    /// Like BMS, <see cref="HeightPyramid"/> interpolates between the 4 corners of each cell (bilinear).
    /// The pyramid and the profile must agree with that surface.
    /// </summary>
    public class TerrainSurfaceTests
    {
        private const int Size = 64;
        private const double FreqHz = 120e6;

        // Cell (10, 10) is a saddle: its corners A and D are 0 ft, and B and C are 100 ft.
        private static short Saddle(int x, int y) => (x, y) is (11, 10) or (10, 11) ? (short)100 : (short)0;

        [Fact]
        public void SampleFeet_AtSamples_IsTheSample()
        {
            using var h = new TerrainHarness(Size, Size, (x, y) => (short)(x * 3 - y * 7));
            var p = h.Pyramid;
            Assert.Equal(p.SampleNativeFeet(5, 9), p.SampleFeet(5, 9));
            Assert.Equal(p.SampleNativeFeet(40, 33), p.SampleFeet(40, 33));
        }

        [Theory]
        [InlineData(0.5, 0.5, 50)]
        [InlineData(0.25, 0.0, 25)]
        [InlineData(0.0, 0.75, 75)]
        [InlineData(0.25, 0.5, 50)]
        [InlineData(0.25, 0.75, 62.5)]
        public void SampleFeet_InACell_IsBilinear(double s, double t, double expectedFeet)
        {
            using var h = new TerrainHarness(Size, Size, Saddle);
            Assert.Equal(expectedFeet, h.Pyramid.SampleFeet(10 + s, 10 + t), 9);
        }

        [Fact]
        public void SampleFeet_OnEastAndSouthEdges_IsTheEdgeSample()
        {
            using var h = new TerrainHarness(Size, Size, (x, y) => (short)(10 + x + 100 * y));
            var p = h.Pyramid;
            Assert.Equal(p.SampleNativeFeet(Size - 1, 20), p.SampleFeet(Size - 1, 20));
            Assert.Equal(p.SampleNativeFeet(20, Size - 1), p.SampleFeet(20, Size - 1));
            Assert.Equal(p.SampleNativeFeet(Size - 1, Size - 1), p.SampleFeet(Size - 1, Size - 1));
        }

        [Fact]
        public void SampleFeet_OffTheMap_KeepsTheEdgeHeights()
        {
            using var h = new TerrainHarness(Size, Size, (x, y) => (short)(10 + x + 100 * y));
            var p = h.Pyramid;
            Assert.Equal(p.SampleNativeFeet(0, 10), p.SampleFeet(-3.5, 10));
            Assert.Equal(p.SampleNativeFeet(12, 0), p.SampleFeet(12, -0.25));
            // Halfway between rows 10 and 11 of the last column
            double expected = 0.5 * (p.SampleNativeFeet(Size - 1, 10) + p.SampleNativeFeet(Size - 1, 11));
            Assert.Equal(expected, p.SampleFeet(Size + 5.2, 10.5), 9);
            Assert.Equal(p.SampleNativeFeet(Size - 1, Size - 1), p.SampleFeet(Size + 1, Size + 2));
        }

        [Theory]
        // The first row of the block below, the first column of the block to the right,
        // and the first sample of the block below and to the right are corners of block (0, 0)'s cells.
        [InlineData(10, 32, 1000)]
        [InlineData(31, 32, 1000)]
        [InlineData(32, 10, 1000)]
        [InlineData(32, 31, 1000)]
        [InlineData(32, 32, 1000)]
        // These are not.
        [InlineData(33, 10, 100)]
        [InlineData(10, 33, 100)]
        [InlineData(33, 32, 100)]
        public void L1_IncludesCornersInTheNextBlocks(int x, int y, short expectedFeet)
        {
            using var h = new TerrainHarness(Size, Size, (sx, sy) => (sx, sy) == (x, y) ? (short)1000 : (short)100);
            Assert.Equal(expectedFeet, h.Pyramid.MaxAt(0, 0, 0));
        }

        [Fact]
        public void L1_IncludesLeveledAndWaterCornersInTheNextBlocks()
        {
            // Leveling raises sample (32, 10), in block (1, 0).
            // Water at 500 ft covers the water pixel at (4, 4), which holds samples (32..39, 32..39).
            // So sample (32, 32) is 500 ft, and it is a corner of cells in blocks (0, 0), (1, 0) and (0, 1).
            using var h = new TerrainHarness(Size, Size, (_, _) => 100,
                waterFeet: (wx, wy) => (wx, wy) == (4, 4) ? (short)500 : (short)-100, waterRatio: 8,
                leveling: [new LevelingRecord(32, 10, 1000)]);
            var p = h.Pyramid;
            Assert.Equal(1000, p.MaxAt(0, 0, 0));
            Assert.Equal(500, p.MaxAt(0, 0, 32));
            Assert.Equal(1000, p.MaxAt(0, 32, 0));
            Assert.Equal(500, p.MaxAt(0, 32, 32));
        }

        [Fact]
        public void Profile_AlongTheLastRowOfCellsInABlock_SeesTheBlockBelow()
        {
            // Block row 0 is 100 ft. Block row 1 starts at row 32, and is 1000 ft.
            // Along row 31.5, the ground is 550 ft, but the path stays in block row 0.
            // The antennas at 500 ft are far above 100 ft, so a block max of 100 ft would call the path clear.
            const double antennaMeters = 500 * HeightPyramid.FeetToMeters;
            using var h = new TerrainHarness(1100, Size, (_, y) => y < 32 ? (short)100 : (short)1000);
            var (profile, allClear) = h.Sim.SampleProfile(50, 31.5, 1050, 31.5, antennaMeters, antennaMeters, FreqHz);

            Assert.False(allClear, "the ground at 550 ft is above the antennas");
            Assert.All(profile, p => Assert.Equal(550 * HeightPyramid.FeetToMeters, p.elev, 9));
        }

        [Fact]
        public void Profile_DiagonalThroughASaddle_FindsTheHighestPointInTheCell()
        {
            // On the diagonal from A to D, the height is 0 ft at both corners and 50 ft at the center.
            using var h = new TerrainHarness(Size, Size, Saddle);
            var (profile, allClear) = h.Sim.SampleProfile(5, 5, 16, 16, 10, 10, FreqHz);

            Assert.False(allClear);
            var top = profile.MaxBy(p => p.elev);
            Assert.Equal(50 * HeightPyramid.FeetToMeters, top.elev, 9);
            Assert.Equal(5.5 * Math.Sqrt(2), top.dist, 9);
        }

        [Fact]
        public void SampleElevation_InterpolatesBetweenSamples()
        {
            using var h = new TerrainHarness(Size, Size, Saddle, cellSizeMeters: 30);
            Assert.Equal(50 * HeightPyramid.FeetToMeters, h.Sim.SampleElevation(10.5 * 30, 10.5 * 30), 9);
        }
    }
}

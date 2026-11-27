using OpenFreqAudio.TerrainSampling;
using static OpenFreqAudio.TerrainSampling.HeightPyramid;

namespace OpenFreqAudio.Tests
{
    /// <summary>
    /// Tests for the leveling overlay and the water merge in <see cref="HeightPyramid"/>.
    /// BMS levels the ground under airbases, then raises each cell to the water surface.
    /// The pyramid must sample the same merged heights without changing the file.
    /// </summary>
    public class TerrainOverlayTests
    {
        // 64x64 base cells = 2x2 L1 cells. With a water ratio of 8, each L1 cell covers 4x4 water pixels.
        private const int Size = 64;
        private const int Ratio = 8;

        private static TerrainHarness Map(Func<int, int, short> ground, Func<int, int, short>? water = null,
            params LevelingRecord[] leveling)
            => new(Size, Size, ground, waterFeet: water, waterRatio: Ratio, leveling: leveling);

        [Fact]
        public void Leveling_ReplacesHeightsInsideItsBlock_Only()
        {
            using var h = Map((_, _) => 100, null, new LevelingRecord(5, 5, 50), new LevelingRecord(6, 5, 60));
            var p = h.Pyramid;

            Assert.Equal(1, p.OverlayBlockCount);
            Assert.Equal(50, p.SampleNativeFeet(5, 5));
            Assert.Equal(60, p.SampleNativeFeet(6, 5));
            // In the block, but not leveled: the block copies the raw height.
            Assert.Equal(100, p.SampleNativeFeet(7, 5));
            Assert.Equal(100, p.SampleNativeFeet(31, 31));
            // Outside the block: the raw map.
            Assert.Equal(100, p.SampleNativeFeet(40, 40));
        }

        [Fact]
        public void Leveling_LaterRecordWins()
        {
            using var h = Map((_, _) => 100, null, new LevelingRecord(5, 5, 50), new LevelingRecord(5, 5, 70));
            Assert.Equal(70, h.Pyramid.SampleNativeFeet(5, 5));
        }

        [Fact]
        public void Leveling_PartialEdgeBlock_CopiesRawCells()
        {
            // 40x40 has partial L1 cells on its right and bottom edges.
            using var h = new TerrainHarness(40, 40, (x, y) => (short)(x + 100 * y),
                leveling: [new LevelingRecord(39, 39, -7)]);
            Assert.Equal(-7, h.Pyramid.SampleNativeFeet(39, 39));
            Assert.Equal(38 + 100 * 39, h.Pyramid.SampleNativeFeet(38, 39));
            Assert.Equal(32 + 100 * 32, h.Pyramid.SampleNativeFeet(32, 32));
        }

        [Theory]
        [InlineData(0, (int)WaterClass.Dry)]
        [InlineData(1, (int)WaterClass.AllWater)]
        [InlineData(1234, (int)WaterClass.Mixed)]
        [InlineData(MaxOverlayBlocks, (int)WaterClass.Mixed)]
        [InlineData(MaxOverlayBlocks, (int)WaterClass.AllWater)]
        public void L1Word_PacksAndUnpacks(int block, int water)
        {
            ushort word = L1Word.Pack(block, (WaterClass)water);
            Assert.Equal(block, L1Word.Block(word));
            Assert.Equal((WaterClass)water, L1Word.Water(word));
        }

        [Fact]
        public void WaterClasses_FollowLeveledGround()
        {
            // Ground is 10 ft everywhere.
            // L1 (0,0): water at 20 ft everywhere -> all water.
            // L1 (1,0): water far below the ground -> dry.
            // L1 (0,1): one water pixel at 20 ft -> mixed.
            // L1 (1,1): water at 5 ft, below the raw ground,
            //           but leveling lowers one cell under it -> mixed.
            static short Water(int wx, int wy) => (wx / 4, wy / 4) switch
            {
                (0, 0) => 20,
                (0, 1) when wx == 1 && wy == 5 => 20,
                (1, 1) => 5,
                _ => -500,
            };
            using var h = Map((_, _) => 10, Water, new LevelingRecord(50, 50, 0));
            var p = h.Pyramid;

            Assert.Equal(WaterClass.AllWater, p.WaterClassAt(0, 0));
            Assert.Equal(WaterClass.Dry, p.WaterClassAt(32, 0));
            Assert.Equal(WaterClass.Mixed, p.WaterClassAt(0, 32));
            Assert.Equal(WaterClass.Mixed, p.WaterClassAt(32, 32));
            Assert.Equal((1, 1, 2), p.CountWaterClasses());

            Assert.True(p.IsWater(50, 50));
            Assert.Equal(5, p.SampleNativeFeet(50, 50));
            Assert.False(p.IsWater(51, 50));
            Assert.Equal(10, p.SampleNativeFeet(51, 50));
        }

        [Fact]
        public void Leveling_AboveRawMax_RaisesEveryLevel_AndTheProfile()
        {
            // A flat 0 ft map with one cell leveled up to 3000 ft (914 m).
            const short raised = 3000;
            using var h = new TerrainHarness(256, 256, (_, _) => 0, leveling: [new LevelingRecord(128, 128, raised)]);
            var p = h.Pyramid;
            for (int level = 0; level < p.LevelCount; level++)
            {
                Assert.Equal(raised, p.MaxAt(level, 128, 128));
            }

            // Antennas at 300 m see flat ground far below, unless they see the raised cell.
            var (profile, allClear) = h.Sim.SampleProfile(10.0, 128.0, 250.0, 128.0, 300.0, 300.0, 120e6);
            Assert.False(allClear, "the raised cell must force a native walk");
            Assert.Equal(raised * HeightPyramid.FeetToMeters, profile.Max(s => s.elev), 3);
        }

        [Fact]
        public void Water_RaisesSeaCellsToTheSurface()
        {
            // A sea floor at -41 ft under a 0 ft sea.
            using var h = Map((_, _) => -41, (_, _) => 0);
            var p = h.Pyramid;

            Assert.Equal(0, p.SampleNativeFeet(10, 10));
            for (int level = 0; level < p.LevelCount; level++)
            {
                Assert.Equal(0, p.MaxAt(level, 10, 10));
            }
            Assert.Equal((0, 4, 0), p.CountWaterClasses());
        }

        [Fact]
        public void MixedCell_WaterTestMatchesTheGround()
        {
            // The left half of L1 (0,0) is land at 10 ft, and the right half is a lake bed at -5 ft.
            // The water surface is 3 ft everywhere.
            using var h = Map((x, _) => (short)(x < 16 ? 10 : -5), (_, _) => 3);
            var p = h.Pyramid;
            Assert.Equal(WaterClass.Mixed, p.WaterClassAt(0, 0));

            Assert.False(p.TryGetWaterSurface(8, 8, out short land));
            Assert.Equal(0, land);
            Assert.Equal(10, p.SampleNativeFeet(8, 8));

            Assert.True(p.TryGetWaterSurface(24, 8, out short surface));
            Assert.Equal(3, surface);
            Assert.Equal(3, p.SampleNativeFeet(24, 8));
        }

        [Fact]
        public void WaterAtGroundHeight_IsWater()
        {
            using var h = Map((x, _) => (short)(x < 16 ? 4 : 3), (_, _) => 3);
            Assert.False(h.Pyramid.IsWater(8, 8));
            Assert.True(h.Pyramid.IsWater(24, 8));
        }

        [Fact]
        public void DryLandBelowSeaLevel_IsNotWater()
        {
            // Like the Po delta: ground below 0 ft, and a dry water map pixel far below it.
            using var h = Map((_, _) => -20, (_, _) => -250);
            Assert.False(h.Pyramid.IsWater(10, 10));
            Assert.Equal(-20, h.Pyramid.SampleNativeFeet(10, 10));
            Assert.Equal((4, 0, 0), h.Pyramid.CountWaterClasses());
        }

        [Fact]
        public void NoWaterMap_NothingIsWater()
        {
            using var h = new TerrainHarness(64, 64, (_, _) => -20);
            Assert.False(h.Pyramid.IsWater(10, 10));
            Assert.Equal(-20, h.Pyramid.SampleNativeFeet(10, 10));
        }
    }
}

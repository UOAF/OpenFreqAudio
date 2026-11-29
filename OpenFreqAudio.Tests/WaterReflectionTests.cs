using OpenFreqAudio.TerrainSampling;

namespace OpenFreqAudio.Tests
{
    /// <summary>
    /// Tests for the two-ray reflection over water in <see cref="FastPathAudioSim.CalculateAudioParams"/>.
    /// The model reflects off any water (the sea, lakes, rivers, lagoons),
    /// and measures antenna heights from the water's surface.
    /// </summary>
    public class WaterReflectionTests
    {
        // A 2 km path at 300 MHz (lambda = 1 m), with antennas 100 m and 60 m above the water.
        // The reflected ray is about 6 wavelengths longer than the direct ray,
        // so the two rays nearly cancel.
        // The first Fresnel zone clears the water by about 38 m, so there is no diffraction loss.
        private const int FrequencyKhz = 300_000;
        private const double Cell = 10.0;
        private const int Width = 256;
        private const double TxX = 100.0, RxX = 2100.0, PathY = 1280.0;
        private const double TxHeight = 100.0, RxHeight = 60.0;
        // The specular point is 62.5% of the way from TX to RX.
        private const double SpecularX = TxX + 0.625 * (RxX - TxX);
        // CalculateAudioParams' default TX power, in dBm.
        private const double TxPowerDbm = 40.0;

        private static double Meters(short feet) => feet * HeightPyramid.FeetToMeters;

        private static TerrainHarness Map(short groundFeet, Func<double, short>? waterFeetAtX)
            => Map(_ => groundFeet, waterFeetAtX);

        private static TerrainHarness Map(Func<double, short> groundFeetAtX, Func<double, short>? waterFeetAtX)
            => new(Width, Width, (col, _) => groundFeetAtX(col * Cell), Cell,
                waterFeetAtX == null ? null : (col, _) => waterFeetAtX(col * Cell));

        /// <summary>The path, with antennas at the given heights above surfaceMeters</summary>
        private static AudioParams Calculate(TerrainHarness h, double surfaceMeters) =>
            h.Sim.CalculateAudioParams(TxX, PathY, surfaceMeters + TxHeight, RxX, PathY, surfaceMeters + RxHeight,
                FrequencyKhz, txAltitudeIsMSL: true, rxAltitudeIsMSL: true);

        /// <summary>The two-ray gain, in dB, over a path whose antennas are the given heights above surfaceMeters</summary>
        private static double TwoRayDb(TerrainHarness h, double surfaceMeters)
        {
            var ap = Calculate(h, surfaceMeters);
            Assert.Equal(0f, ap.TerrainLossDb);
            double gain = ap.ReceivedDb - (TxPowerDbm - FastPathAudioSim.SystemLossDb - ap.FreeSpaceLossDb);
            Assert.Equal(gain, ap.WaterReflectionDb ?? 0.0, 3);
            return gain;
        }

        [Fact]
        public void Sea_GivesTheSameResultAsBeforeTheWaterMerge()
        {
            // Before the water merge, the sea was the raw sea floor below 0 ft, and its surface was 0 m.
            // This is the result of that code for the same path, with the sea floor at -10 m.
            const double before = -18.3443;
            using var h = Map(-41, _ => 0);
            Assert.Equal(before, TwoRayDb(h, 0.0), 4);
            Assert.NotNull(Calculate(h, 0.0).WaterReflectionDb);
        }

        [Fact]
        public void Lake_MeasuresHeightsFromItsSurface()
        {
            const short lakeFeet = 984; // 300 m
            double sea;
            using (var h = Map(-41, _ => 0)) sea = TwoRayDb(h, 0.0);
            Assert.True(sea < -10.0, $"the sea path should be near a null, got {sea:F2} dB");

            using var lake = Map(lakeFeet - 30, _ => lakeFeet);
            Assert.Equal(sea, TwoRayDb(lake, Meters(lakeFeet)), 1);

            // The same heights over dry land at 300 m give no reflection.
            using var land = Map(lakeFeet, null);
            Assert.Equal(0.0, TwoRayDb(land, Meters(lakeFeet)), 3);
        }

        [Fact]
        public void LagoonBelowSeaLevel_MeasuresHeightsFromItsSurface()
        {
            const short lagoonFeet = -16;
            double sea;
            using (var h = Map(-41, _ => 0)) sea = TwoRayDb(h, 0.0);

            using var lagoon = Map(lagoonFeet - 10, _ => lagoonFeet);
            Assert.Equal(sea, TwoRayDb(lagoon, Meters(lagoonFeet)), 1);
        }

        [Fact]
        public void NarrowRiver_GivesAWeakerReflection()
        {
            // Land at 10 ft, with a 200 m wide river at 0 ft across the specular point.
            // The river covers some of the reflection footprint, but not all of it.
            static bool InRiver(double x) => Math.Abs(x - SpecularX) <= 100.0;
            static short Ground(double x) => InRiver(x) ? (short)-10 : (short)10;
            static short River(double x) => InRiver(x) ? (short)0 : (short)-500;

            double river, lake;
            using (var h = Map(Ground, River)) river = TwoRayDb(h, 0.0);
            using (var h = Map(-10, _ => 0)) lake = TwoRayDb(h, 0.0);

            Assert.True(lake < river - 3.0, $"lake {lake:F2} dB should be well below river {river:F2} dB");
            Assert.True(river < -1.0, $"the river should still reflect, got {river:F2} dB");
        }

        [Fact]
        public void SpecularPointOnLand_GivesNoReflection()
        {
            // Water everywhere except a strip of land under the specular point.
            static short Water(double x) => Math.Abs(x - SpecularX) <= 50.0 ? (short)-500 : (short)0;
            using var h = Map(10, Water);
            Assert.Equal(0.0, TwoRayDb(h, 0.0), 3);
            Assert.Null(Calculate(h, 0.0).WaterReflectionDb);
        }
    }
}

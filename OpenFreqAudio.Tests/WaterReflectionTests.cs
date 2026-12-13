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

        /// <summary>
        /// The two-ray gain at the start of a transmission, in dB,
        /// over a path whose antennas are the given heights above surfaceMeters
        /// </summary>
        private static double TwoRayDb(TerrainHarness h, double surfaceMeters)
        {
            var ap = Calculate(h, surfaceMeters);
            Assert.Equal(0f, ap.TerrainLossDb);
            // The mixer applies the two-ray gain, so the received level leaves it out.
            Assert.Equal(TxPowerDbm - FastPathAudioSim.SystemLossDb - ap.FreeSpaceLossDb, ap.ReceivedDb, 0.001);
            return 20.0 * Math.Log10(ReflectionFader.TwoRayGain(ap.ReflectionAmplitude, ap.ReflectionPhase));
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
            Assert.Equal(0f, Calculate(h, 0.0).ReflectionAmplitude);
        }

        [Fact]
        public void ReflectionPhase_IsThePathLengthExcessInWavelengths()
        {
            using var h = Map(-41, _ => 0);
            var ap = Calculate(h, 0.0);

            double rEff = FastPathAudioSim.CalculateKAvg(TxHeight, RxHeight) * FastPathAudioSim.EarthRadius;
            var (delta, _, _, _) = FastPathAudioSim.TwoRaySpecularGeometry(TxHeight, RxHeight, RxX - TxX, rEff);
            double wavelength = 299792458.0 / (FrequencyKhz * 1e3);
            double expected = (2.0 * Math.PI * delta / wavelength) % (2.0 * Math.PI);

            Assert.Equal(expected, ap.ReflectionPhase, 1e-5);
            // Seawater inverts the phase, and the reflection is weaker than the direct ray.
            Assert.InRange(ap.ReflectionAmplitude, -0.95f, -0.01f);
        }

        /// <summary>
        /// A sea path in <see cref="RateCell"/> cells, long enough for <see cref="RatePathMeters"/>.
        /// </summary>
        private static TerrainHarness RateMap(Func<double, short>? waterFeetAtX = null) =>
            new(Width, Width, (_, _) => -41, RateCell, (col, _) => (waterFeetAtX ?? (_ => 0))(col * RateCell));

        private const double RateCell = 100.0;
        private const double RatePathMeters = 5000.0;

        /// <summary>The 5 km rate path, with the given velocities</summary>
        private static AudioParams CalculateRate(TerrainHarness h, double txAlt, double rxAlt,
            (double, double, double)? txVelocity, (double, double, double)? rxVelocity) =>
            h.Sim.CalculateAudioParams(1000.0, 1000.0, txAlt, 1000.0 + RatePathMeters, 1000.0, rxAlt,
                FrequencyKhz, txAltitudeIsMSL: true, rxAltitudeIsMSL: true,
                txVelocity: txVelocity, rxVelocity: rxVelocity);

        [Fact]
        public void ReflectionRate_OnAShortPath_MatchesTheFlatEarthExcess()
        {
            // On a flat earth, the excess is sqrt(d² + (ht + hr)²) - sqrt(d² + (ht - hr)²).
            // A climb of the receiver changes it at this rate.
            const double txHeight = 1000.0, rxHeight = 500.0, climb = 10.0;
            const double d = RatePathMeters;
            double dDeltaDhr = (txHeight + rxHeight) / Math.Sqrt(d * d + Math.Pow(txHeight + rxHeight, 2)) +
                               (txHeight - rxHeight) / Math.Sqrt(d * d + Math.Pow(txHeight - rxHeight, 2));
            double wavelength = 299792458.0 / (FrequencyKhz * 1e3);
            double expectedHz = climb * dDeltaDhr / wavelength;

            using var h = RateMap();
            var ap = CalculateRate(h, txHeight, rxHeight, (0.0, 0.0, 0.0), (0.0, 0.0, climb));

            Assert.NotEqual(0f, ap.ReflectionAmplitude);
            Assert.Equal(expectedHz, ap.ReflectionRateHz, Math.Abs(expectedHz) * 0.005);
        }

        [Fact]
        public void ReflectionRate_ClosingSpeedMovesThePhaseToo()
        {
            // Closing at 250 m/s shortens the path, which makes the excess grow.
            using var h = RateMap();
            var ap = CalculateRate(h, 1000.0, 500.0, (250.0, 0.0, 0.0), (0.0, 0.0, 0.0));
            Assert.True(ap.ReflectionRateHz > 1f, $"expected a fade from the closure, got {ap.ReflectionRateHz} Hz");
        }

        [Fact]
        public void ReflectionRate_IsZeroWithoutMotionOrWithoutVelocities()
        {
            using var h = RateMap();
            var still = CalculateRate(h, 1000.0, 500.0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0));
            Assert.NotEqual(0f, still.ReflectionAmplitude);
            Assert.Equal(0f, still.ReflectionRateHz);

            var noTxVelocity = CalculateRate(h, 1000.0, 500.0, null, (0.0, 0.0, 10.0));
            Assert.Equal(0f, noTxVelocity.ReflectionRateHz);

            var noRxVelocity = CalculateRate(h, 1000.0, 500.0, (0.0, 0.0, 10.0), null);
            Assert.Equal(0f, noRxVelocity.ReflectionRateHz);
        }

        [Fact]
        public void NoWater_GivesNoReflectionAndNoRate()
        {
            using var h = RateMap(_ => -500);
            var ap = CalculateRate(h, 1000.0, 500.0, (0.0, 0.0, 0.0), (0.0, 0.0, 10.0));
            Assert.Equal(0f, ap.ReflectionAmplitude);
            Assert.Equal(0f, ap.ReflectionRateHz);
            Assert.Equal(0f, ap.ReflectionPhase);
        }

        // An AWACS and a fighter over the sea, near the limit of line of sight
        private const double HorizonHigh = 9147.0, HorizonLow = 300.0;

        /// <summary>A 1024 km sea, so the reflection footprint stays on the map near the horizon</summary>
        private static TerrainHarness HorizonMap() => new(512, 512, (_, _) => -41, 2000.0, (_, _) => 0);

        /// <summary>The given share of the limit of line of sight, in meters</summary>
        private static double HorizonDistance(double share)
        {
            double rEff = FastPathAudioSim.CalculateKAvg(HorizonHigh, HorizonLow) * FastPathAudioSim.EarthRadius;
            return share * rEff * (Math.Acos(rEff / (rEff + HorizonHigh)) + Math.Acos(rEff / (rEff + HorizonLow)));
        }

        private static AudioParams CalculateHorizon(TerrainHarness h, double dist2D, double txAlt, double rxAlt,
            (double, double, double)? txVelocity = null, (double, double, double)? rxVelocity = null) =>
            h.Sim.CalculateAudioParams(10000.0, 10000.0, txAlt, 10000.0 + dist2D, 10000.0, rxAlt,
                FrequencyKhz, txAltitudeIsMSL: true, rxAltitudeIsMSL: true,
                txVelocity: txVelocity, rxVelocity: rxVelocity);

        [Fact]
        public void PastTheLimitOfLineOfSight_GivesNoReflection()
        {
            using var h = HorizonMap();
            var inside = CalculateHorizon(h, HorizonDistance(0.95), HorizonHigh, HorizonLow);
            Assert.NotEqual(0f, inside.ReflectionAmplitude);

            var past = CalculateHorizon(h, HorizonDistance(1.01), HorizonHigh, HorizonLow,
                (0.0, 0.0, 0.0), (0.0, 0.0, 10.0));
            Assert.Equal(0f, past.ReflectionAmplitude);
            Assert.Equal(0f, past.ReflectionPhase);
            Assert.Equal(0f, past.ReflectionRateHz);
        }

        [Fact]
        public void NearTheLimitOfLineOfSight_TheReflectionIsTheSameInBothDirections()
        {
            // At 90% of the limit, the flat-earth split gave a -6.5 dB null when the AWACS transmitted,
            // and a -18.9 dB null when the fighter transmitted.
            using var h = HorizonMap();
            double dist2D = HorizonDistance(0.9);
            var there = CalculateHorizon(h, dist2D, HorizonHigh, HorizonLow);
            var back = CalculateHorizon(h, dist2D, HorizonLow, HorizonHigh);

            Assert.Equal(there.ReflectionAmplitude, back.ReflectionAmplitude, 1e-5f);
            Assert.Equal(there.ReflectionPhase, back.ReflectionPhase, 1e-3f);
            double nullDb = 20.0 * Math.Log10(1.0 - Math.Abs(there.ReflectionAmplitude));
            Assert.Equal(-5.2, nullDb, 0.3);
        }
    }
}

namespace OpenFreqAudio.Tests
{
    /// <summary>
    /// Tests for <see cref="ExternalNoise"/>, the noise floor from ITU-R P.372-18, and for its use in
    /// <see cref="FastPathAudioSim"/> and <see cref="BackgroundNoiseGenerator"/>.
    /// </summary>
    public class ExternalNoiseTests
    {
        // kT0B in the 8 kHz IF bandwidth: -174 dBm/Hz + 10·log10(8000 Hz).
        private const double KtbDbm = -134.969;

        /// <summary>
        /// The noise floor and the impulsive share for the aircraft (NF 10 dB) and GCI (NF 5 dB)
        /// receivers, on aviation VHF, low UHF and the log's AWACS frequency. These are the values in
        /// the plan for this model, computed by hand from P.372-18.
        /// </summary>
        [Theory]
        [InlineData(121500, 10.0, -120.91, 0.347)]
        [InlineData(243000, 10.0, -122.69, 0.077)]
        [InlineData(340000, 10.0, -122.93, 0.032)]
        [InlineData(121500, 5.0, -123.32, 0.604)]
        [InlineData(243000, 5.0, -127.14, 0.213)]
        [InlineData(340000, 5.0, -127.86, 0.099)]
        public void NoiseFloorAndImpulsiveShare(int khz, double noiseFigureDb, double floorDbm, double impulsiveShare)
        {
            Assert.Equal(floorDbm, ExternalNoise.NoiseFloorDbm(khz, noiseFigureDb), 0.01);

            var factors = ExternalNoise.Factors(khz, noiseFigureDb);
            Assert.Equal(impulsiveShare, factors.Impulsive / factors.Total, 0.001);
        }

        [Fact]
        public void NoiseFloorIsKtbTimesTheSystemNoiseFactor()
        {
            foreach (int khz in new[] { 30000, 121500, 251000, 399975 })
            {
                double total = ExternalNoise.Factors(khz, 8.0).Total;
                Assert.Equal(KtbDbm + 10.0 * Math.Log10(total), ExternalNoise.NoiseFloorDbm(khz, 8.0), 0.001);
            }
        }

        [Fact]
        public void ManMadeNoiseFollowsTheRuralLineAboveItsLimit()
        {
            // P.372-18 gives the Rural line up to 250 MHz. The model extends it, so at 340 MHz man-made
            // noise is 67.2 - 27.7·log10(340) = -2.92 dB, not the value at 250 MHz.
            double manMadeDb = 10.0 * Math.Log10(ExternalNoise.Factors(340000, 10.0).Impulsive);
            Assert.Equal(-2.92, manMadeDb, 0.01);
        }

        [Fact]
        public void ReceiveFeederAddsToTheNoiseFigureWhenTheReceiverDominates()
        {
            // With NF 30 dB at UHF, the external noise is negligible, so the system noise figure is
            // NF plus the feeder loss.
            Assert.Equal(KtbDbm + 30.0 + ExternalNoise.RxFeederLossDb, ExternalNoise.NoiseFloorDbm(340000, 30.0), 0.01);
        }

        [Fact]
        public void LobbyUsesTheNoiseAtTheBottomOfTheVhfBand()
        {
            // The BMS lobby (1.234 MHz) is not a real channel. At its frequency, P.372 gives man-made
            // noise 52 dB above aviation VHF, which would make the lobby unusable.
            Assert.Equal(ExternalNoise.NoiseFloorDbm(30000, 10.0), ExternalNoise.NoiseFloorDbm(1234, 10.0));
        }

        [Fact]
        public void SnrIsTheSignalAfterSystemLossOverTheNoiseFloor()
        {
            // Flat land at 0 m and no water, so the path has no terrain loss and no two-ray term.
            const int khz = 251000;
            using var h = new TerrainHarness(256, 4, _ => 0.0, cellSizeMeters: 100.0);
            double floorDbm = ExternalNoise.NoiseFloorDbm(khz, 5.0);

            var ap = h.Sim.CalculateAudioParams(1000.0, 150.0, 3000.0, 21000.0, 150.0, 3000.0, khz,
                txPowerWatts: 10.0, noiseFloorDbm: floorDbm, txAltitudeIsMSL: true, rxAltitudeIsMSL: true);

            Assert.Equal(0f, ap.TerrainLossDb);
            Assert.Equal(0f, ap.ReflectionAmplitude);
            Assert.Equal(40.0 - FastPathAudioSim.SystemLossDb - ap.FreeSpaceLossDb, ap.ReceivedDb, 0.001);
            Assert.Equal(ap.ReceivedDb - floorDbm, ap.ReceivedSnrDb, 0.001);

            // With no floor given, the default receiver is an aircraft.
            var defaulted = h.Sim.CalculateAudioParams(1000.0, 150.0, 3000.0, 21000.0, 150.0, 3000.0, khz,
                txPowerWatts: 10.0, txAltitudeIsMSL: true, rxAltitudeIsMSL: true);
            Assert.Equal(ap.ReceivedDb - ExternalNoise.NoiseFloorDbm(khz, ExternalNoise.DefaultNoiseFigureDb),
                defaulted.ReceivedSnrDb, 0.001);
        }

        [Fact]
        public void GeneratorFromANoiseFigureIsUnitPower()
        {
            // The impulsive share now comes from the receiver's NF. Unit power must hold at every share,
            // from the GCI at VHF (60% impulsive) to an aircraft at UHF (3%).
            foreach (var (khz, noiseFigureDb) in new[] { (121500, 5.0), (121500, 10.0), (340000, 10.0) })
            {
                var gen = new BackgroundNoiseGenerator(AudioFormat.SampleRate, khz, noiseFigureDb, seed: 5);
                for (int n = 0; n < AudioFormat.SampleRate / 10; ++n) gen.Next(out _, out _);

                double power = 0.0;
                int count = AudioFormat.SampleRate * 4;
                for (int n = 0; n < count; ++n)
                {
                    gen.Next(out float i, out float q);
                    power += i * i + q * q;
                }
                Assert.InRange(power / count, 0.92, 1.08);
            }
        }
    }
}

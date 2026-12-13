namespace OpenFreqAudio.Tests
{
    /// <summary>
    /// Tests for <see cref="ReflectionFader"/>, which applies the two-ray fading to a carrier per sample.
    /// </summary>
    public class ReflectionFaderTests
    {
        // One 10 ms DSP callback.
        private const int Callback = AudioFormat.SampleRate / 100;

        private const double R = -0.85;

        // 20·log10(1 - 0.85)
        private const double NullDb = -16.478;

        // 20 dB C/N over unit noise.
        private const double CarrierAmplitude = 10.0;

        private static CarrierState Carrier(double r, double rateHz) => new(CarrierAmplitude, 0.0, r, rateHz);

        private static double Db(double amplitude) => 20.0 * Math.Log10(amplitude);

        /// <summary>
        /// One callback, as the mixer runs it, with the gains in <paramref name="gains"/>.
        /// </summary>
        private static void RunCallback(ReflectionFader fader, Span<double> gains, CarrierState start, CarrierState end)
        {
            fader.BeginCallback(start, end, gains.Length);
            for (int n = 0; n < gains.Length; ++n)
            {
                gains[n] = fader.Next(CarrierAmplitude);
            }
        }

        /// <summary>
        /// Run the fader for <paramref name="seconds"/> at a constant carrier, and return every gain.
        /// </summary>
        private static double[] Run(ReflectionFader fader, double seconds, double r, double rateHz)
        {
            int callbacks = (int)Math.Round(seconds * AudioFormat.SampleRate / Callback);
            var gains = new double[callbacks * Callback];
            for (int c = 0; c < callbacks; ++c)
            {
                RunCallback(fader, gains.AsSpan(c * Callback, Callback), Carrier(r, rateHz), Carrier(r, rateHz));
            }

            return gains;
        }

        private static List<int> LocalMinima(double[] gains)
        {
            var minima = new List<int>();
            for (int n = 1; n < gains.Length - 1; ++n)
            {
                if (gains[n] < gains[n - 1] && gains[n] <= gains[n + 1]) minima.Add(n);
            }

            return minima;
        }

        [Theory]
        [InlineData(0.5)]
        // Krieger's climb at 229 km from an AWACS over the sea.
        // The 10 Hz position poll and the smoothed SNR kept about half of this null.
        [InlineData(0.855)]
        // A 50 m/s descent at 130 km, which the 10 Hz poll aliased into slow pulses.
        [InlineData(0.134)]
        public void ConstantRate_GivesNullsAtTheRateAndTheModelDepth(double periodSeconds)
        {
            const double seconds = 2.0;
            var fader = new ReflectionFader();
            // Start at a peak, so the first null is half a period in.
            fader.Start((float)Math.PI);

            var gains = Run(fader, seconds, R, 1.0 / periodSeconds);

            var minima = LocalMinima(gains);
            Assert.Equal((int)Math.Floor(seconds / periodSeconds + 0.5), minima.Count);
            for (int i = 1; i < minima.Count; ++i)
            {
                double spacing = (double)(minima[i] - minima[i - 1]) / AudioFormat.SampleRate;
                Assert.Equal(periodSeconds, spacing, 0.001);
            }

            Assert.All(minima, n => Assert.Equal(NullDb, Db(gains[n]), 0.1));
        }

        [Fact]
        public void TheGainIsCappedAtOne()
        {
            var fader = new ReflectionFader();
            fader.Start(0f);

            var gains = Run(fader, 1.0, R, 3.0);

            Assert.All(gains, g => Assert.InRange(g, 0.0, 1.0));
            // Without the cap, the peak would be 1 + 0.85.
            Assert.Equal(1.0, gains.Max());
        }

        [Fact]
        public void ThePhaseIsContinuousAcrossCallbacksAndRateChanges()
        {
            var fader = new ReflectionFader();
            fader.Start(1f);

            // One callback at 2 Hz, then one that ramps the rate from 2 Hz to 5 Hz.
            var gains = new double[2 * Callback];
            RunCallback(fader, gains.AsSpan(0, Callback), Carrier(R, 2.0), Carrier(R, 2.0));
            RunCallback(fader, gains.AsSpan(Callback, Callback), Carrier(R, 2.0), Carrier(R, 5.0));

            // Integrate the same per-sample steps independently.
            double phi = 1.0;
            for (int n = 0; n < gains.Length; ++n)
            {
                Assert.Equal(ReflectionFader.TwoRayGain(R, phi), gains[n], 1e-9);
                double rateHz = n < Callback ? 2.0 : 2.0 + 3.0 * (n - Callback + 1) / Callback;
                phi += 2.0 * Math.PI * rateHz / AudioFormat.SampleRate;
            }

            Assert.Equal(phi % (2.0 * Math.PI), fader.Phase, 1e-9);
        }

        [Fact]
        public void NoReflection_GivesExactlyOne()
        {
            var fader = new ReflectionFader();
            fader.Start(0f);

            var gains = Run(fader, 0.1, 0.0, 2.0);

            Assert.All(gains, g => Assert.Equal(1.0, g));
            Assert.False(fader.HadReflection);
            Assert.Equal(1.0, fader.MinGain);
        }

        [Fact]
        public void MinGain_AfterAFullFade_IsTheNullDepth()
        {
            var fader = new ReflectionFader();
            fader.Start((float)Math.PI);

            Run(fader, 1.0, R, 2.0);

            Assert.True(fader.HadReflection);
            Assert.Equal(NullDb, Db(fader.MinGain), 0.1);
            // The carrier is at 20 dB C/N, so the null takes it down by the null depth.
            Assert.Equal(20.0 + NullDb, Db(fader.MinCarrier), 0.1);
        }

        [Fact]
        public void MinGain_OfAShortCallInASlowFade_IsSmallerThanTheNull()
        {
            // A 10 s fade, and a 1 s call that starts a quarter cycle from the null.
            // The phase moves from 90° to 54°, so the deepest gain is at the end of the call.
            const double rateHz = -0.1;
            const double startPhase = Math.PI / 2;
            var fader = new ReflectionFader();
            fader.Start((float)startPhase);

            Run(fader, 1.0, R, rateHz);

            double expected = ReflectionFader.TwoRayGain(R, (float)startPhase + 2.0 * Math.PI * rateHz * 1.0);
            Assert.Equal(Db(expected), Db(fader.MinGain), 0.01);
            Assert.InRange(Db(fader.MinGain), -3.0, -0.5);
        }

        [Fact]
        public void NoReflection_StillMovesThePhaseAtTheRate()
        {
            // So the phase is continuous if R comes back, for example at a coast.
            var fader = new ReflectionFader();
            fader.Start(0f);

            Run(fader, 0.1, 0.0, 2.0);

            Assert.Equal(2.0 * Math.PI * 2.0 * 0.1, fader.Phase, 1e-9);
        }

        [Fact]
        public void MinCarrier_WithoutAReflection_IsTheLowestCarrier()
        {
            var fader = new ReflectionFader();
            fader.Start(0f);

            fader.BeginCallback(Carrier(0.0, 0.0), Carrier(0.0, 0.0), 3);
            fader.Next(10.0);
            fader.Next(8.0);
            fader.Next(9.0);

            Assert.Equal(8.0, fader.MinCarrier);
            Assert.False(fader.HadReflection);
        }

        [Fact]
        public void Start_ForgetsTheLastCall()
        {
            var fader = new ReflectionFader();
            fader.Start((float)Math.PI);
            Run(fader, 1.0, R, 2.0);
            Assert.True(fader.HadReflection);

            fader.Start(2f);

            Assert.Equal(2.0, fader.Phase, 1e-6);
            Assert.Equal(1.0, fader.MinGain);
            Assert.Equal(double.PositiveInfinity, fader.MinCarrier);
            Assert.False(fader.HadReflection);
        }

        [Fact]
        public void NonFiniteInputs_GiveNoFade()
        {
            var fader = new ReflectionFader();
            fader.Start(float.NaN);
            Assert.Equal(0.0, fader.Phase);

            var gains = Run(fader, 0.1, double.NaN, 2.0);
            Assert.All(gains, g => Assert.Equal(1.0, g));

            gains = Run(fader, 0.1, R, double.PositiveInfinity);
            Assert.All(gains, g => Assert.Equal(1.0, g));
            Assert.True(double.IsFinite(fader.Phase));
        }
    }
}

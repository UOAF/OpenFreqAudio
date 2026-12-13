namespace OpenFreqAudio.Tests
{
    /// <summary>
    /// Geometry tests for the two-ray specular path (FastPathAudioSim.TwoRaySpecularGeometry).
    /// The curved-earth path-length excess should approach the flat-earth two-ray limit
    /// delta ≈ 2·h1·h2/d for short paths, fall with distance, and yield a shallow grazing
    /// angle for low antennas over a long path.
    /// </summary>
    public class TwoRayTests
    {
        private const double REff = 8504000.0; // k = 4/3 * 6378 km

        [Fact]
        public void SpecularDelta_EqualHeights_MatchesFlatEarthLimit()
        {
            var (delta, _, _, _) = FastPathAudioSim.TwoRaySpecularGeometry(100.0, 100.0, 10000.0, REff);
            // Flat-earth two-ray: delta ≈ 2·h1·h2/d = 2.0 m; curved earth a touch less.
            Assert.InRange(delta, 1.8, 2.05);
        }

        [Fact]
        public void SpecularDelta_UnequalHeights_MatchesFlatEarthLimit()
        {
            var (delta, _, _, _) = FastPathAudioSim.TwoRaySpecularGeometry(100.0, 50.0, 10000.0, REff);
            // delta ≈ 2·h1·h2/d = 1.0 m.
            Assert.InRange(delta, 0.85, 1.05);
        }

        [Fact]
        public void SpecularDelta_DecreasesWithDistance()
        {
            double near = FastPathAudioSim.TwoRaySpecularGeometry(100.0, 100.0, 10000.0, REff).delta;
            double far = FastPathAudioSim.TwoRaySpecularGeometry(100.0, 100.0, 20000.0, REff).delta;
            Assert.True(far < near, $"delta should fall with distance: near={near:F3}, far={far:F3}");
            Assert.True(far > 0.0);
        }

        [Fact]
        public void GrazingAngle_IsSmallForLowGrazing()
        {
            var (_, _, _, sinPsi) = FastPathAudioSim.TwoRaySpecularGeometry(100.0, 100.0, 50000.0, REff);
            // 100 m antennas over a 50 km path → shallow grazing.
            Assert.InRange(sinPsi, 0.0, 0.05);
        }

        // An AWACS call over the sea from a log: 10061 m and 1819 m, 229 km apart.
        private const double AwacsTop = 10061.0, FighterTop = 1819.0, AwacsDist = 229000.0;

        private static double EffectiveRadius(double txTop, double rxTop) =>
            FastPathAudioSim.CalculateKAvg(txTop, rxTop) * FastPathAudioSim.EarthRadius;

        /// <summary>
        /// The exact specular fraction, by bisection on the slope of the reflected path length
        /// </summary>
        /// <remarks>
        /// The slope is 0 where the two rays meet the sphere at equal angles.
        /// The legs use the half-angle form h² + 4·a·R·sin²(phi/2) of the law of cosines.
        /// That form keeps short legs accurate near a low antenna.
        /// </remarks>
        private static double ExactFraction(double txTop, double rxTop, double dist2D, double rEff)
        {
            double theta = dist2D / rEff;
            double lo = 0.0;
            double hi = theta;
            for (int i = 0; i < 100; i++)
            {
                double mid = (lo + hi) / 2.0;
                if (PathSlope(mid) < 0.0)
                {
                    lo = mid;
                }
                else
                {
                    hi = mid;
                }
            }
            return (lo + hi) / 2.0 / theta;

            double PathSlope(double phi)
            {
                double a = rEff + txTop;
                double b = rEff + rxTop;
                double half1 = Math.Sin(phi / 2.0);
                double half2 = Math.Sin((theta - phi) / 2.0);
                double l1 = Math.Sqrt(txTop * txTop + 4.0 * a * rEff * half1 * half1);
                double l2 = Math.Sqrt(rxTop * rxTop + 4.0 * b * rEff * half2 * half2);
                return a * rEff * Math.Sin(phi) / l1 - b * rEff * Math.Sin(theta - phi) / l2;
            }
        }

        [Fact]
        public void SpecularFraction_OnALongHighPath_IsNearTheExactPoint()
        {
            double rEff = EffectiveRadius(AwacsTop, FighterTop);
            double exact = ExactFraction(AwacsTop, FighterTop, AwacsDist, rEff);
            // 41.72 km from the fighter. The flat-earth split (0.84689) is 6.7 km closer to it.
            Assert.Equal(0.817834, exact, 1e-6);

            double fraction = FastPathAudioSim.SpecularFraction(AwacsTop, FighterTop, AwacsDist, rEff);
            Assert.InRange(Math.Abs(fraction - exact) * AwacsDist, 0.0, 100.0);

            // The flat-earth split gives 114.574 m.
            var (delta, _, _, _) = FastPathAudioSim.TwoRaySpecularGeometry(AwacsTop, FighterTop, AwacsDist, rEff);
            Assert.Equal(113.074, delta, 0.01);
        }

        [Fact]
        public void SpecularGeometry_IsTheSameInBothDirections()
        {
            double rEff = EffectiveRadius(AwacsTop, FighterTop);
            double there = FastPathAudioSim.SpecularFraction(AwacsTop, FighterTop, AwacsDist, rEff);
            double back = FastPathAudioSim.SpecularFraction(FighterTop, AwacsTop, AwacsDist, rEff);
            Assert.Equal(1.0 - there, back, 1e-9);

            var thereGeometry = FastPathAudioSim.TwoRaySpecularGeometry(AwacsTop, FighterTop, AwacsDist, rEff);
            var backGeometry = FastPathAudioSim.TwoRaySpecularGeometry(FighterTop, AwacsTop, AwacsDist, rEff);
            Assert.Equal(thereGeometry.delta, backGeometry.delta, thereGeometry.delta * 1e-6);
            Assert.Equal(thereGeometry.sinPsi, backGeometry.sinPsi, thereGeometry.sinPsi * 1e-6);
        }

        [Fact]
        public void SpecularFraction_OnAShortPath_IsTheFlatEarthSplit()
        {
            // Not 10 km: there, the curve already moves the point 28 m from the split.
            double fraction = FastPathAudioSim.SpecularFraction(100.0, 50.0, 1000.0, REff);
            Assert.Equal(2.0 / 3.0, fraction, 1e-4);
        }

        [Theory]
        [InlineData(9147.0, 300.0)]
        [InlineData(300.0, 9147.0)]
        public void GrazingAngle_ReachesZeroAtTheLimitOfLineOfSight(double txTop, double rxTop)
        {
            double rEff = EffectiveRadius(txTop, rxTop);
            double limit = (Math.Acos(rEff / (rEff + txTop)) + Math.Acos(rEff / (rEff + rxTop))) * rEff;

            double inside = FastPathAudioSim.TwoRaySpecularGeometry(txTop, rxTop, 0.995 * limit, rEff).sinPsi;
            Assert.True(inside > 0.0 && inside < 0.0002, $"sinPsi at 99.5% of the limit: {inside}");

            double past = FastPathAudioSim.TwoRaySpecularGeometry(txTop, rxTop, 1.01 * limit, rEff).sinPsi;
            Assert.True(past < 0.0, $"sinPsi at 101% of the limit: {past}");
        }

        [Theory]
        [InlineData(30.0, 1000.0)]
        [InlineData(30.0, 20000.0)]
        [InlineData(300.0, 60000.0)]
        [InlineData(3000.0, 60000.0)]
        [InlineData(10000.0, 60000.0)]
        public void SpecularFraction_NearALowAntenna_IsNearTheExactPoint(double highTop, double dist2D)
        {
            const double lowTop = 0.5;
            double rEff = EffectiveRadius(highTop, lowTop);
            double exact = ExactFraction(highTop, lowTop, dist2D, rEff);
            Assert.Equal(exact, FastPathAudioSim.SpecularFraction(highTop, lowTop, dist2D, rEff), 0.05 / dist2D);
            Assert.Equal(1.0 - exact, FastPathAudioSim.SpecularFraction(lowTop, highTop, dist2D, rEff), 0.05 / dist2D);
        }

        [Fact]
        public void AntennaAtZero_ReflectsAtThatAntenna()
        {
            const double highTop = 3000.0, dist2D = 20000.0;
            Assert.Equal(1.0, FastPathAudioSim.SpecularFraction(highTop, 0.0, dist2D, REff), 1e-12);
            Assert.Equal(0.0, FastPathAudioSim.SpecularFraction(0.0, highTop, dist2D, REff), 1e-12);

            var there = FastPathAudioSim.TwoRaySpecularGeometry(highTop, 0.0, dist2D, REff);
            var back = FastPathAudioSim.TwoRaySpecularGeometry(0.0, highTop, dist2D, REff);
            foreach (var (delta, l1, l2, sinPsi) in new[] { there, back })
            {
                Assert.True(double.IsFinite(l1) && double.IsFinite(l2), $"legs {l1} m and {l2} m");
                Assert.Equal(0.0, delta, 1e-6);
                // The angle from the higher antenna, so the reflection stays in both directions.
                Assert.True(sinPsi > 0.0, $"sinPsi {sinPsi}");
            }
            Assert.Equal(there.sinPsi, back.sinPsi, 1e-12);
        }
    }
}

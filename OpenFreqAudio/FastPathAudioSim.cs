using Microsoft.Extensions.Logging;
using OpenFreqAudio.TerrainSampling;

// ReSharper disable InconsistentNaming

namespace OpenFreqAudio
{
    // ================================================================
    // Radio modulation and band configuration
    // ================================================================

    /// <summary>
    /// Radio modulation type - affects bandwidth, noise characteristics, and future capture/threshold modeling
    /// </summary>
    public enum ModulationType
    {
        AM,
        FM
    }

    /// <summary>
    /// Configuration for a radio band's physical characteristics
    /// </summary>
    public class RadioBandConfig
    {
        public string BandName { get; init; }
        public int FrequencyMin_KHz { get; init; }
        public int FrequencyMax_KHz { get; init; }
        public float VoiceBandwidth_Hz { get; init; }
        public double DiffractionCorrection_dB { get; init; }
        public ModulationType Modulation { get; init; }

        public RadioBandConfig(string bandName, int freqMinKhz, int freqMaxKhz,
            float bandwidth, double diffractionDb, ModulationType modulation)
        {
            BandName = bandName;
            FrequencyMin_KHz = freqMinKhz;
            FrequencyMax_KHz = freqMaxKhz;
            VoiceBandwidth_Hz = bandwidth;
            DiffractionCorrection_dB = diffractionDb;
            Modulation = modulation;
        }
    }


    // ================================================================
    public class AudioParams
    {
        // Decibels of received power (before AGC)
        public float ReceivedDb;

        // C/N: the received power over the receiver's noise floor (ExternalNoise.NoiseFloorDbm),
        // in the IF bandwidth.
        public float ReceivedSnrDb;

        // Free-space path loss (dB, >= 0) over the slant range. Already folded into ReceivedDb;
        // kept so the receive path can log the budget. Zero when we had no positions to work with.
        public float FreeSpaceLossDb;

        // Delta-Bullington terrain diffraction loss (dB, >= 0). Also already folded into ReceivedDb.
        // Zero when the first Fresnel zone was proven clear, or the path was too short to profile.
        public float TerrainLossDb;

        // Params for two-ray reflection off of water.
        // The nulls are often faster than physics updates,
        // so two-ray interference is applied per sample, like AM effects.
        // (see ReflectionFader).

        // The signed amplitude R of the reflected ray, relative to the direct ray.
        // 0 when the path has no water reflection.
        public float ReflectionAmplitude;

        // How fast the reflection phase turns, in Hz: (d delta / dt) / wavelength,
        // where delta is how much longer the reflected path is than the direct path.
        // 0 when a velocity is missing.
        public float ReflectionRateHz;

        // The reflection phase 2π · delta / wavelength, wrapped to [0, 2π).
        // The positions are not exact to a wavelength, so the mixer reads this only at the start
        // of a transmission. After that, only ReflectionRateHz moves the phase.
        public float ReflectionPhase;

        public int RadioFrequencyKHz;

        // Tune offset of the radio in parts per million.
        public float TuneOffsetPPM;

        // Debug/visualization data
        public List<(double dist, double elev)>? TerrainProfile;

        public override string ToString()
        {
            return $"ReceivedDb: {ReceivedDb}, ReceivedSnrDb: {ReceivedSnrDb}, FreeSpaceLossDb: {FreeSpaceLossDb}, TerrainLossDb: {TerrainLossDb}, ReflectionAmplitude: {ReflectionAmplitude}, ReflectionRateHz: {ReflectionRateHz}, ReflectionPhase: {ReflectionPhase}, TuneOffsetPPM: {TuneOffsetPPM}";
        }
    }

    // ================================================================
    // Main audio-path propagation simulator
    // ================================================================
    public class FastPathAudioSim
    {
        // Physical constants
        internal const double EarthRadius = 6378000.0; // meters
        private const double SpeedOfLight = 299792458.0; // m/s
        private const double FourPi = 12.566370614359172; // 4 * π (precomputed)
        private const double FT_TO_M = HeightPyramid.FeetToMeters; // 0.3048; pyramid stores raw int16 feet

        /// <summary>
        /// The loss of the transmit feeder (about 2 dB) and of the two antennas (about 1 dB each,
        /// for average airframe blocking), on the signal.
        /// The receive feeder is in the noise floor instead (<see cref="ExternalNoise.RxFeederLossDb"/>).
        /// </summary>
        public const double SystemLossDb = 4.0;

        // Default radio band configurations
        public static List<RadioBandConfig> bandConfigs = new()
        {
            new RadioBandConfig(
                bandName: "BMS Lobby",
                freqMinKhz: 1234,
                freqMaxKhz: 1234,
                bandwidth: 4000.0f,
                diffractionDb: 3.0,
                modulation: ModulationType.AM),

            new RadioBandConfig(
                bandName: "VHF",
                freqMinKhz: 30000,
                freqMaxKhz: 199999,
                bandwidth: 3000.0f,
                diffractionDb: 3.0, // Better diffraction than UHF
                modulation: ModulationType.AM
            ),

            new RadioBandConfig(
                bandName: "UHF",
                freqMinKhz: 200000,
                freqMaxKhz: 520000,
                bandwidth: 3000.0f,
                diffractionDb: -7.0, // More LOS-dependent
                modulation: ModulationType.AM
            )
        };

        private readonly HeightPyramid pyramid;
        private readonly double originX, originY, cellSizeMeters;
        private readonly ILogger<FastPathAudioSim> _logger;

        public FastPathAudioSim(HeightPyramid pyramid, double originX, double originY, double cellSizeMeters,
            ILogger<FastPathAudioSim> logger)
        {
            this.pyramid = pyramid;
            this.originX = originX;
            this.originY = originY;
            this.cellSizeMeters = cellSizeMeters;
            _logger = logger;
        }

        /// <summary>
        /// Determine which radio band configuration to use for a given frequency
        /// </summary>
        public static RadioBandConfig GetBandConfig(int frequencyKhz)
        {
            foreach (var config in bandConfigs)
            {
                if (frequencyKhz >= config.FrequencyMin_KHz && frequencyKhz <= config.FrequencyMax_KHz)
                {
                    return config;
                }
            }

            // Default fallback to VHF-like characteristics if frequency doesn't match any band
            return bandConfigs[0];
        }

        public double PixelsToMeters(double pixelDistance)
        {
            return pixelDistance * cellSizeMeters;
        }


        /// <summary>
        /// The height of the ground at the given location, in meters.
        /// Like BMS, this interpolates between the samples around the location (see <see cref="HeightPyramid.SampleFeet"/>).
        /// </summary>
        public double SampleElevation(double xMeters, double yMeters)
        {
            var (x, y) = ToGrid(xMeters, yMeters);
            return pyramid.SampleFeet(x, y) * FT_TO_M;
        }

        /// <summary>
        /// Tells if the given location is water (the sea, a lake, a river, or a lagoon),
        /// and gives the height of the water surface.
        /// </summary>
        /// <param name="surfaceMeters">The height of the water surface, or 0 if the location is not water</param>
        public bool TryGetWaterSurface(double xMeters, double yMeters, out double surfaceMeters)
        {
            var (col, row) = ToCell(xMeters, yMeters);
            bool isWater = pyramid.TryGetWaterSurface(col, row, out short surfaceFeet);
            surfaceMeters = surfaceFeet * FT_TO_M;
            return isWater;
        }

        /// <summary>Tells if the given location is water.</summary>
        /// <seealso cref="TryGetWaterSurface"/>
        public bool IsWater(double xMeters, double yMeters)
        {
            var (col, row) = ToCell(xMeters, yMeters);
            return pyramid.IsWater(col, row);
        }

        // Convert world coordinates → the fractional DEM column and row
        private (double x, double y) ToGrid(double xMeters, double yMeters)
            => ((xMeters - originX) / cellSizeMeters, (yMeters - originY) / cellSizeMeters);

        // Convert world coordinates → the nearest DEM pixel
        private (int col, int row) ToCell(double xMeters, double yMeters)
        {
            var (x, y) = ToGrid(xMeters, yMeters);
            return ((int)Math.Round(x), (int)Math.Round(y));
        }

        // Free-space path loss (dB)
        private static double FSPL_dB(double distanceMeters, double freqHz)
        {
            if (distanceMeters < 1.0) distanceMeters = 1.0;
            double lambda = SpeedOfLight / freqHz;
            return 20.0 * Math.Log10(FourPi * distanceMeters / lambda);
        }

        // Knife-edge diffraction loss (dB) - ITU-R P.526
        internal static double KnifeEdgeLoss_dB(double v)
        {
            if (v < -0.78) return 0.0;
            double term = Math.Sqrt((v - 0.1) * (v - 0.1) + 1.0) + (v - 0.1);
            return 6.9 + 20.0 * Math.Log10(term);
        }

        private static void SetTerrainProfile(AudioParams ap,
            List<(double dist, double elev)> profile, bool includeTerrainProfile)
        {
            if (includeTerrainProfile)
                ap.TerrainProfile = profile;
        }

        // Sample the terrain profile along the path via the conservative max-pyramid
        // traversal (HeightPyramid.SampleProfile). Returns the profile (dist meters from
        // TX, ASL meters; dense at native resolution where terrain nears the first
        // Fresnel zone, sparse where it clears) plus an all-clear verdict (true => terrain
        // is below the zone everywhere, so the diffraction model can be skipped).
        internal (List<(double dist, double elev)> profile, bool allClear) SampleProfile(
            double txX, double txY, double rxX, double rxY,
            double txAlt, double rxAlt, double freqHz)
        {
            double wavelength = SpeedOfLight / freqHz;
            double rEff = CalculateKAvg(txAlt, rxAlt) * EarthRadius;
            double cell = cellSizeMeters;
            return pyramid.SampleProfile(
                (txX - originX) / cell, (txY - originY) / cell,
                (rxX - originX) / cell, (rxY - originY) / cell,
                txAlt, rxAlt, wavelength, rEff, cell);
        }

        /// <summary>
        /// Calculates the Audio Parameters for a receiver
        /// </summary>
        public AudioParams CalculateAudioParams(
            double? txX, double? txY, double? txAlt,
            double? rxX, double? rxY, double? rxAlt,
            int frequencyKhz,
            float ppm = 0.0f,
            double txPowerWatts = 10.0,
            double? noiseFloorDbm = null, // Optional: uses the floor for a default receiver if not provided
            bool includeTerrainProfile = false,
            bool txAltitudeIsMSL = false,
            bool rxAltitudeIsMSL = false,
            (double x, double y, double z)? txVelocity = null,
            (double x, double y, double z)? rxVelocity = null)
        {
            var ap = GetDefaultAudioParams(frequencyKhz, ppm);
            if (txX == null || txY == null || txAlt == null || rxX == null || rxY == null || rxAlt == null)
            {
                return ap;
            }

            // Stupid C# does not recognize null-safety with the early return;
            double txXVal = txX.Value;
            double txYVal = txY.Value;
            double txAltVal = txAlt.Value;
            double rxXVal = rxX.Value;
            double rxYVal = rxY.Value;
            double rxAltVal = rxAlt.Value;

            // Convert transmit power from watts to dBm
            // Formula: dBm = 10 * log10(powerWatts * 1000)
            double txPowerDbm = 10.0 * Math.Log10(txPowerWatts * 1000.0);

            // Convert AGL to MSL
            if (!rxAltitudeIsMSL)
            {
                rxAltVal += SampleElevation(rxXVal, rxYVal);
            }

            if (!txAltitudeIsMSL)
            {
                txAltVal += SampleElevation(txXVal, txYVal);
            }

            // Distance between transmitter and receiver
            double dx = rxXVal - txXVal;
            double dy = rxYVal - txYVal;
            double dz = rxAltVal - txAltVal;
            double dist2D = Math.Sqrt(dx * dx + dy * dy);
            double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);

            // Free-space path loss
            double freqHz = frequencyKhz * 1e3; // kHz to Hz
            double fspl = FSPL_dB(dist, freqHz);
            ap.FreeSpaceLossDb = (float)fspl;

            // Atmospheric refraction (effective Earth radius)
            double kAvg = CalculateKAvg(txAltVal, rxAltVal);
            double effectiveEarthRadius = kAvg * EarthRadius;

            // No atmospheric absorption: per ITU-R P.676/P.838 it's under ~1 dB even at the radio horizon.

            double noiseFloor = noiseFloorDbm ??
                                ExternalNoise.NoiseFloorDbm(frequencyKhz, ExternalNoise.DefaultNoiseFigureDb);

            // Received power before terrain effects, at the input of a lossless receive antenna.
            // ExternalNoise references the noise floor to the same point.
            ap.ReceivedDb = (float)(txPowerDbm - SystemLossDb - fspl);

            // Sample terrain profile
            var (profile, allClear) = SampleProfile(txXVal, txYVal, rxXVal, rxYVal,
                txAltVal, rxAltVal, freqHz);
            // Bail now if there's not any terrain to obstruct us.
            // This should only fire for very short paths, so assume no additional losses.
            if (profile.Count < 2)
            {
                ap.ReceivedSnrDb = ap.ReceivedDb - (float)noiseFloor;
                SetTerrainProfile(ap, profile, includeTerrainProfile);
                return ap;
            }

            // Wavelength (used by the two-ray model and the delta-Bullington diffraction below).
            double wavelength = SpeedOfLight / freqHz;

            // **Two-Ray (Water) Reflection**
            // The simplest multipath model - a ray from TX -> RX,
            // and one bouncing off of the Earth and coming back up to the receiver.
            // Only apply this over water - assume the ground is mostly diffuse,
            // scattering the waves that bounce off of it.
            // Only apply this model when the specular point (where the waves would bounce)
            // is over water: the sea, a lake, a river, or a lagoon, at any surface height.
            // Antenna heights are measured from that water's surface.
            // Reflection strength is set by the surface around that bounce point.
            //
            // TODO: Model a weak ground reflection too.
            // Diffuse scatter lowers the specular reflection coefficient over land,
            // but smooth terrain still returns a coherent ray.
            // Flat farmland, a dry lake bed, and an airfield are examples.
            // So this model leaves an over-land path with no lobing, which is too clean.
            // A first stab might scale R by a land coefficient
            // (though modeling terrain roughness from BMS theater data would be a fun challenge).
            //
            // Calculate R, the phase, and the fade rate.
            // The mixer applies the two-ray gain per sample (see ReflectionFader).
            if (dist2D > 1.0 && TryFindWaterReflection(txXVal, txYVal, txAltVal, rxXVal, rxYVal, rxAltVal,
                    effectiveEarthRadius, out double txTop, out double rxTop, out double specX, out double specY))
            {
                // Sea values. Lakes, rivers and lagoons use them too, for now.
                const double seaR0 = 0.95;           // baseline seawater reflection magnitude
                const double sigmaSeaDefault = 0.25; // sea-surface rms roughness (m), moderate swell

                double R_eff = effectiveEarthRadius;

                // Curved-earth geometry: specular path-length excess,
                // reflected legs L1/L2, and the grazing-angle sine.
                var (delta, L1, L2, sinPsi) = TwoRaySpecularGeometry(txTop, rxTop, dist2D, R_eff);

                // Past the limit of line of sight, no point on the sphere is visible from both antennas.
                if (sinPsi > 0.0)
                {
                    // Ament/Miller-Brown specular roughness factor (power form → amplitude).
                    double roughPow = Math.Exp(-Math.Pow(4.0 * Math.PI * sigmaSeaDefault * sinPsi / wavelength, 2.0));
                    double roughAmp = Math.Sqrt(Math.Max(1e-8, roughPow));

                    // Divergence factor: the convex earth spreads the reflected ray, lowering its
                    // amplitude. Full ITU-R P.528-5 §8 eq (59).
                    // This holds at steeper reflection angles, not just grazing ones.
                    // (The classic form from "Propagation of Short Radio Waves" (Kerr, 1951) is its sin²ψ→0 limit).
                    // Rr is the reduced reflected-ray length r1·r2/(r1+r2)
                    // (eqs 57-58, with our exact slant legs L1/L2 in place of D1,2/cosψ)
                    // aa = effective Earth radius.
                    // Replaces the old ad-hoc range fade.
                    double sinPsiSafe = Math.Max(sinPsi, 1e-6);
                    double rr = L1 * L2 / Math.Max(L1 + L2, 1.0);
                    double divTerm2 = 2.0 * rr * (1.0 + sinPsi * sinPsi) / (R_eff * sinPsiSafe);
                    double divTerm3 = 2.0 * rr / R_eff;
                    double divergence = 1.0 / Math.Sqrt(1.0 + divTerm2 + divTerm3 * divTerm3);

                    // Local water fraction over the projected first-Fresnel footprint around the
                    // specular point (elongated along the path at grazing) — handles coastlines,
                    // and rivers narrower than the footprint.
                    double f1Spec = Math.Sqrt(wavelength * L1 * L2 / Math.Max(L1 + L2, 1.0));
                    double halfLen = f1Spec / Math.Max(sinPsi, 1e-3);
                    double ux = (rxXVal - txXVal) / dist2D, uy = (rxYVal - txYVal) / dist2D;
                    const int footprintSamples = 7;
                    int waterHits = 0;
                    for (int s = 0; s < footprintSamples; s++)
                    {
                        double frac = (s - (footprintSamples - 1) / 2.0) / ((footprintSamples - 1) / 2.0);
                        double off = frac * halfLen;
                        if (IsWater(specX + ux * off, specY + uy * off)) waterHits++;
                    }
                    double waterFraction = (double)waterHits / footprintSamples;

                    // Ray-length factor (ITU-R P.528-5 §8 eq (60)/(61): Fr = min(r0/r12, 1)). The
                    // reflected ray is longer than the direct ray (r12 = L1+L2; r0 = r12 − delta),
                    // so it spreads more and arrives weaker: Fr = 1 − delta/(L1+L2). Bites only when
                    // the direct ray dominates — both terminals high and close (two aircraft).
                    double rayLengthFactor = Math.Min(1.0 - delta / Math.Max(L1 + L2, 1.0), 1.0);

                    // Effective reflection amplitude (P.528 RTg = Rg·Dv·Fr). Negative: grazing
                    // seawater inverts phase.
                    double R = -seaR0 * roughAmp * waterFraction * divergence * rayLengthFactor;
                    ap.ReflectionAmplitude = (float)R;

                    double phase = (2.0 * Math.PI * delta / wavelength) % (2.0 * Math.PI);
                    if (phase < 0.0) phase += 2.0 * Math.PI;
                    ap.ReflectionPhase = (float)phase;

                    if (txVelocity.HasValue && rxVelocity.HasValue)
                    {
                        ap.ReflectionRateHz = (float)ReflectionRateHz(
                            txXVal, txYVal, txAltVal, txTop, txVelocity.Value,
                            rxXVal, rxYVal, rxAltVal, rxTop, rxVelocity.Value,
                            wavelength);
                    }

                    #if DEBUG
                    _logger.LogDebug($"Two-Ray Model:");
                    _logger.LogDebug($"  specFrac={SpecularFraction(txTop, rxTop, dist2D, R_eff):F3}, waterFraction={waterFraction:F3}");
                    _logger.LogDebug($"  delta={delta:F2}m, sinPsi={sinPsi:F4}, divergence={divergence:F3}");
                    _logger.LogDebug($"  R={R:F4}, phase={phase:F3} rad, rate={ap.ReflectionRateHz:F3} Hz");
                    #endif
                }
            }

            // Doppler shift
            if (txVelocity.HasValue && rxVelocity.HasValue)
            {
                double ux = dx / dist, uy = dy / dist, uz = dz / dist;
                var (tvx, tvy, tvz) = txVelocity.Value;
                var (rvx, rvy, rvz) = rxVelocity.Value;

                // u points TX→RX, so closing speed = (v_tx - v_rx)·u (positive when approaching).
                // Clamp against weird velocity vectors from BMS lag.
                double closingSpeed = (tvx - rvx) * ux + (tvy - rvy) * uy + (tvz - rvz) * uz;
                closingSpeed = Math.Clamp(closingSpeed, -10000.0, 10000.0); // max ~Mach 29

                double shiftPpm = closingSpeed / SpeedOfLight * 1e6;
                ap.TuneOffsetPPM += (float)shiftPpm;
            }

            // **Terrain Diffraction**
            // Skipped entirely when the pyramid proved the first Fresnel zone is clear,
            // otherwise see DeltaBullington for details.
            if (!allClear)
            {
                ap.TerrainLossDb = (float)DeltaBullington.Loss(profile, txAltVal, rxAltVal, wavelength, effectiveEarthRadius);
                ap.ReceivedDb -= ap.TerrainLossDb;
            }
            ap.ReceivedSnrDb = ap.ReceivedDb - (float)noiseFloor;
            SetTerrainProfile(ap, profile, includeTerrainProfile);
            return ap;
        }

        /// <summary>
        /// Finds where a two-ray reflection bounces, if it bounces off water.
        /// </summary>
        /// <remarks>
        /// We first find the specular point with antenna heights above 0 m.
        /// If that point is water with its surface at Hw (a lake at 300 m, or a lagoon below 0 m),
        /// we measure the heights from Hw instead, and find the specular point again.
        /// For water at 0 m, this is the same as measuring from 0 m.
        /// </remarks>
        /// <param name="rEff">The effective earth radius, in meters</param>
        /// <param name="txTop">TX antenna height above the water surface, in meters</param>
        /// <param name="rxTop">RX antenna height above the water surface, in meters</param>
        /// <param name="specX">X of the specular point, in meters</param>
        /// <param name="specY">Y of the specular point, in meters</param>
        private bool TryFindWaterReflection(
            double txX, double txY, double txAltMsl, double rxX, double rxY, double rxAltMsl, double rEff,
            out double txTop, out double rxTop, out double specX, out double specY)
        {
            double dist2D = Math.Sqrt((rxX - txX) * (rxX - txX) + (rxY - txY) * (rxY - txY));
            txTop = Math.Max(0.0, txAltMsl);
            rxTop = Math.Max(0.0, rxAltMsl);
            (specX, specY) = (txX, txY);
            if (txTop + rxTop <= 0.0) return false;

            (specX, specY) = SpecularPoint(txTop, rxTop);
            if (!TryGetWaterSurface(specX, specY, out double surface)) return false;
            if (surface == 0.0) return true;

            txTop = Math.Max(0.0, txAltMsl - surface);
            rxTop = Math.Max(0.0, rxAltMsl - surface);
            if (txTop + rxTop <= 0.0) return false;
            (specX, specY) = SpecularPoint(txTop, rxTop);
            return IsWater(specX, specY);

            (double x, double y) SpecularPoint(double txHeight, double rxHeight)
            {
                double specFrac = SpecularFraction(txHeight, rxHeight, dist2D, rEff);
                return (txX + specFrac * (rxX - txX), txY + specFrac * (rxY - txY));
            }
        }

        /// <summary>
        /// The fraction of the ground distance from the transmitter to the two-ray specular point.
        /// </summary>
        /// <remarks>
        /// The specular point is where two rays meet the sphere of radius R (rEff) at equal angles.
        /// The split txTop / (txTop + rxTop) gives that point on a flat earth,
        /// but a sphere curves down in all directions from a given point,
        /// making each antenna relatively lower.
        ///
        /// Let h1 >= h2 be the two antenna heights, and d the ground distance.
        /// Let d1 be the ground distance from the higher antenna to the specular point.
        /// When the heights are small compared with R, the heights above the tangent plane are
        /// h1 - d1²/(2R) and h2 - (d - d1)²/(2R).
        /// Equal angles on that plane give this cubic:
        ///     2·d1³ - 3·d·d1² + (d² - 2·R·(h1 + h2))·d1 + 2·R·h1·d = 0
        /// We use its trigonometric solution.
        /// It is within about 100 m of the exact point, even near LOS limits.
        /// That error changes the path-length excess very little,
        /// because the excess is stationary at the exact point.
        /// </remarks>
        internal static double SpecularFraction(double txTop, double rxTop, double dist2D, double rEff)
        {
            double hHigh = Math.Max(txTop, rxTop);
            double hLow = Math.Min(txTop, rxTop);
            if (hHigh <= 0.0 || dist2D <= 0.0)
            {
                return 0.5;
            }

            double p = 2.0 / Math.Sqrt(3.0) * Math.Sqrt(rEff * (hHigh + hLow) + dist2D * dist2D / 4.0);
            double acosArg = Math.Clamp(2.0 * rEff * (hHigh - hLow) * dist2D / (p * p * p), -1.0, 1.0);
            double fromHigh = dist2D / 2.0 + p * Math.Cos((Math.Acos(acosArg) + Math.PI) / 3.0);
            // Rounding can put the point just past an antenna at 0 m.
            double highFraction = Math.Clamp(fromHigh / dist2D, 0.0, 1.0);
            return txTop >= rxTop ? highFraction : 1.0 - highFraction;
        }

        /// <summary>
        /// Two-ray specular geometry on a curved Earth. Returns the reflected-vs-direct path
        /// length excess (delta, m), the reflected leg lengths L1/L2 (m), and the grazing-angle
        /// sine. The specular point is the point of equal angles (see <see cref="SpecularFraction"/>).
        /// The grazing-angle sine is negative past the limit of line of sight,
        /// where no point on the sphere is visible from both antennas.
        /// For a flat earth (large rEff) the excess tends to 2·txTop·rxTop/dist.
        /// </summary>
        internal static (double delta, double L1, double L2, double sinPsi) TwoRaySpecularGeometry(
            double txTop, double rxTop, double dist2D, double rEff)
        {
            double theta = dist2D / rEff;
            double phi = theta * SpecularFraction(txTop, rxTop, dist2D, rEff);
            double a = rEff + txTop, b = rEff + rxTop;
            // The law of cosines, with 1 - cos x = 2·sin²(x/2):
            //     a² + b² - 2·a·b·cos x = (a - b)² + 4·a·b·sin²(x/2)
            // The plain form subtracts terms near 5e13 m², so it has a rounding error near 0.03 m².
            // Near an antenna a few cm above the water, that gives a NaN or a wrong leg.
            // In this form, neither term is negative, and no large numbers are subtracted.
            double sinHalfTheta = Math.Sin(theta / 2.0);
            double sinHalf1 = Math.Sin(phi / 2.0);
            double sinHalf2 = Math.Sin((theta - phi) / 2.0);
            double Ld = Math.Sqrt((txTop - rxTop) * (txTop - rxTop) + 4.0 * a * b * sinHalfTheta * sinHalfTheta);
            double L1 = Math.Sqrt(txTop * txTop + 4.0 * a * rEff * sinHalf1 * sinHalf1);
            double L2 = Math.Sqrt(rxTop * rxTop + 4.0 * b * rEff * sinHalf2 * sinHalf2);
            double delta = (L1 + L2) - Ld;
            // The two legs meet the sphere at almost the same angle.
            // Use the leg of the higher antenna, because the other leg has no length at 0 m.
            // This also makes the result the same in both directions.
            // The same identity gives a·cos(phi) - rEff = txTop - 2·a·sin²(phi/2).
            double sinPsi = txTop >= rxTop
                ? (txTop - 2.0 * a * sinHalf1 * sinHalf1) / Math.Max(1e-6, L1)
                : (rxTop - 2.0 * b * sinHalf2 * sinHalf2) / Math.Max(1e-6, L2);
            return (delta, L1, L2, sinPsi);
        }

        /// <summary>
        /// How fast the two-ray phase rotates, in Hz
        /// </summary>
        /// <remarks>
        /// The path-length excess is how much longer the reflected path (transmitter to specular point
        /// to receiver) is than the direct path. The phase is 2π · excess / wavelength.
        ///
        /// This is a central difference over <see cref="ReflectionRateStepSeconds"/> (50 ms).
        /// We move the transmitter and the receiver along their velocities to 25 ms before now
        /// and 25 ms after now.
        /// <see cref="TwoRaySpecularGeometry"/> gives the excess at each of these two times,
        /// and the rate is their difference divided by the 50 ms between them.
        /// Error falls as a square of that time.
        /// An analytic derivative would have to change with each change to that geometry.
        /// The effective earth radius changes with altitude, so each of the two times gets its own.
        /// The heights stay above the same water surface,
        /// and we do not test for water again, since the specular point moves very little in 50 ms.
        /// But <see cref="TwoRaySpecularGeometry"/> finds the specular point again at each of the two times.
        /// </remarks>
        /// <param name="txAltMsl">The transmitter altitude above mean sea level, in meters</param>
        /// <param name="txTop">The transmitter height above the water surface, in meters</param>
        /// <param name="rxAltMsl">The receiver altitude above mean sea level, in meters</param>
        /// <param name="rxTop">The receiver height above the water surface, in meters</param>
        internal static double ReflectionRateHz(
            double txX, double txY, double txAltMsl, double txTop, (double x, double y, double z) txVelocity,
            double rxX, double rxY, double rxAltMsl, double rxTop, (double x, double y, double z) rxVelocity,
            double wavelength)
        {
            /// Chosen arbitrarily based on how rapidly geometry changes in typical scenarios.
            /// (Based on a weekend event log, provides << 1% error
            /// from the actual derivative in almost all cases).
            const double ReflectionRateStepSeconds = 0.05;
            const double halfStep = ReflectionRateStepSeconds / 2.0;
            double rate = (Delta(halfStep) - Delta(-halfStep)) / ReflectionRateStepSeconds / wavelength;
            /// Clamp the rate to avoid absurd values from lag.
            return Math.Clamp(rate, -2000.0, 2000.0);

            double Delta(double t)
            {
                double dx = rxX + rxVelocity.x * t - (txX + txVelocity.x * t);
                double dy = rxY + rxVelocity.y * t - (txY + txVelocity.y * t);
                double rEff = CalculateKAvg(txAltMsl + txVelocity.z * t, rxAltMsl + rxVelocity.z * t) * EarthRadius;
                return TwoRaySpecularGeometry(
                    Math.Max(0.0, txTop + txVelocity.z * t),
                    Math.Max(0.0, rxTop + rxVelocity.z * t),
                    Math.Sqrt(dx * dx + dy * dy),
                    rEff).delta;
            }
        }

        // Refractivity model constants (SAND2012-10690 §3.1, eqs 23-25)
        private const double GlobalSurfaceRefractivity = 324.8; // N_s: average global surface refractivity (Altshuler)
        private const double RefractivityBreakpointAltitude = 12192.0; // h_b: 40 kft, chosen for the 0-50 kft range
        private const double BreakpointRefractivity = 66.65; // N_b: Bean & Thayer's upper segment evaluated at h_b

        /// <summary>
        /// Average effective Earth radius factor k for a path between two altitudes (m MSL),
        /// used as R_eff = k * EarthRadius. Symmetric in its arguments.
        /// </summary>
        /// <remarks>
        /// SAND2012-10690 §3.2.3, "Method 2 - Average Radius of Curvature", which the report
        /// recommends as the best single formula (§3.5). Refractivity decays exponentially above
        /// the surface h_s: N(h) = N_s e^{-(h - h_s)/H_b}, with H_b = (h_b - h_s) / ln(N_s / N_b)
        /// (eqs 23-24). That makes a ray's radius of curvature
        /// rho(h) = H_b e^{(h - h_s)/H_b} / (1e-6 N_s cos psi) (eq 30), and k = 1 / (1 - R_e / rho_avg) (eq 37).
        ///
        /// The report derives this for a radar looking down at a target on the ground, averaging
        /// rho from h_s up to the aircraft. We need any two antennas, so:
        /// - h_s is sea level. N_s stays anchored to the ground instead of either antenna,
        ///   and elevated sites still see thinner air (N ≈ 267 at 1500 m), consistent with the
        ///   report's note that high terrain has lower surface refractivity.
        /// - rho is averaged over the altitudes the path spans, [lo, hi]. With lo = 0 this is exactly
        ///   eq 37. It ignores long paths sagging below the lower antenna, which underestimates k a bit.
        /// - cos psi = 1, as the report allows for shallow angles. Steep paths are short enough that
        ///   Earth curvature barely matters for them.
        ///
        /// This previously used the receiver's altitude as h_s, which drove H_b to zero as the receiver
        /// approached h_b: k went negative, and the two-ray divergence term produced NaN.
        /// </remarks>
        public static double CalculateKAvg(double altitudeA, double altitudeB)
            => CalculateKAvg(altitudeA, altitudeB, GlobalSurfaceRefractivity);

        /// <summary>
        /// <see cref="CalculateKAvg(double, double)"/> with a given surface refractivity N_s, in N-units.
        /// </summary>
        internal static double CalculateKAvg(double altitudeA, double altitudeB, double surfaceRefractivity)
        {
            double lo = Math.Max(0.0, Math.Min(altitudeA, altitudeB));
            double hi = Math.Max(0.0, Math.Max(altitudeA, altitudeB));

            // H_b, the height over which refractivity decays by a factor of e (eq 24, h_s = 0)
            double scaleHeight = RefractivityBreakpointAltitude / Math.Log(surfaceRefractivity / BreakpointRefractivity);
            // R_e / rho at sea level
            double surfaceCurvatureRatio = 1e-6 * surfaceRefractivity * EarthRadius / scaleHeight;

            // Averaging rho over [lo, hi] gives rho(lo) * (e^u - 1) / u, where u = (hi - lo) / H_b.
            // We need the reciprocal, u / (e^u - 1), which goes to 1 as the altitudes meet.
            // Use its series there instead of dividing 0 by 0.
            double u = (hi - lo) / scaleHeight;
            double spanFactor = u < 1e-6 ? 1.0 - 0.5 * u : u / (Math.Exp(u) - 1.0);

            return 1.0 / (1.0 - surfaceCurvatureRatio * Math.Exp(-lo / scaleHeight) * spanFactor);
        }

        public static AudioParams GetDefaultAudioParams(int frequencyKhz, float ppm = 0f)
        {
            var ap = new AudioParams
            {
                RadioFrequencyKHz = frequencyKhz,
                TuneOffsetPPM = ppm,
                ReceivedDb = 0f, // no losses
                ReceivedSnrDb = 50 // Clear as day.
            };
            return ap;
        }
    }
}

namespace OpenFreqAudio;

/// <summary>
/// The receiver noise floor, and how much of that noise is impulsive, from ITU-R P.372-18
/// ("Radio noise"). All values are noise factors: a power as a ratio to kT0B, with T0 = 290 K.
/// <list type="bullet">
/// <item>Sky and Earth noise is Gaussian. Galactic (cosmic) noise comes from very many distant
/// sources, which is the condition for Gaussian noise in P.372-18 Part 6. P.372-18 §6.1.1 shows
/// the galactic curve with its AWGN curves (Fig. 39).</item>
/// <item>Man-made noise is impulsive. NTIA found impulses in man-made noise at 112.5–402.5 MHz
/// (TR-02-390 §3.1, TR-11-478).</item>
/// <item>The noise of the receiver and its feeder is Gaussian.</item>
/// </list>
/// The model uses only the frequency and the receiver's noise figure (NF). It does not use the
/// antenna's height above the ground or the land under it, so it gives no more man-made noise to
/// an aircraft over a city than to a ground antenna.
/// </summary>
public static class ExternalNoise
{
    /// <summary>The NF of a receiver that has no preset. This is the aircraft value.</summary>
    public const double DefaultNoiseFigureDb = 10.0;

    /// <summary>
    /// The loss of the receive feeder, the cable from the antenna to the receiver.
    /// The cable attenuates external noise as well as the signal, and adds its own thermal noise.
    /// So this loss is in the noise floor (P.372-18 eq. (5)), not on the signal.
    /// </summary>
    public const double RxFeederLossDb = 2.0;

    // kT0, with T0 = 290 K.
    private const double ThermalNoiseDbmPerHz = -174.0;

    // The BMS lobby is on 1.234 MHz, which is not a real channel. At 1.234 MHz P.372 gives 65 dB of
    // man-made noise, and the lobby would be unusable. So below the VHF band, use the noise at the
    // bottom of the VHF band.
    private const double MinimumMhz = 30.0;

    // P.372-18 eq. (15), galactic noise: F = c - d·log10(f in MHz).
    // P.372 gives the equation up to about 100 MHz. Fig. 3 curve B continues above 100 MHz, and the
    // two differ by 1-3 dB at 120-340 MHz.
    private const double GalacticC = 52.0;
    private const double GalacticD = 23.0;

    // P.372-18 eq. (17) and Table 1, Rural man-made noise. P.372 gives this line from 0.3 to
    // 250 MHz. We extend it through the military UHF band. NTIA measured UHF man-made noise at or
    // below the extended line (TR-11-478 Table 4 at 401 MHz, TR-02-390 at 402.5 MHz).
    private const double ManMadeC = 67.2;
    private const double ManMadeD = 27.7;

    // The sky fills half of the view of an omnidirectional antenna, and the Earth fills the other
    // half. At 25,000 ft the horizon is only 2.8° below level, so this is true for aircraft too.
    private const double SkyFraction = 0.5;

    // Ground at 290 K.
    private const double EarthNoiseFactor = 1.0;

    /// <param name="Gaussian">The receiver, its feeder, and sky and Earth noise</param>
    /// <param name="Impulsive">Man-made noise</param>
    public readonly record struct NoiseFactors(double Gaussian, double Impulsive)
    {
        /// <summary>The system noise factor</summary>
        public double Total => Gaussian + Impulsive;
    }

    /// <summary>
    /// The Gaussian and impulsive parts of the system noise factor, referenced to the input of a
    /// lossless antenna. This is P.372-18 eq. (5), f = f_a - 1 + f_c·f_t·f_r, with a lossless
    /// antenna circuit (f_c = 1) and a feeder at 290 K (f_t = l_rx, by eq. (4)).
    /// </summary>
    public static NoiseFactors Factors(int frequencyKhz, double noiseFigureDb)
    {
        double logMhz = Math.Log10(Math.Max(frequencyKhz / 1000.0, MinimumMhz));

        double galactic = FromDb(GalacticC - GalacticD * logMhz);
        double skyAndEarth = SkyFraction * galactic + (1.0 - SkyFraction) * EarthNoiseFactor;
        double manMade = FromDb(ManMadeC - ManMadeD * logMhz);

        // A noise factor includes the kT0B of a reference source at the input. The antenna noise
        // takes the place of that source, so subtract it once.
        double receiver = FromDb(RxFeederLossDb) * FromDb(noiseFigureDb) - 1.0;

        return new NoiseFactors(receiver + skyAndEarth, manMade);
    }

    /// <summary>
    /// The noise power in the IF bandwidth, in dBm, referenced to the input of a lossless antenna.
    /// <see cref="AudioParams.ReceivedSnrDb"/> is the carrier power over this.
    /// </summary>
    public static double NoiseFloorDbm(int frequencyKhz, double noiseFigureDb) =>
        ThermalNoiseDbmPerHz + 10.0 * Math.Log10(BackgroundNoiseGenerator.IfBandwidthHz)
                             + 10.0 * Math.Log10(Factors(frequencyKhz, noiseFigureDb).Total);

    private static double FromDb(double db) => Math.Pow(10.0, db / 10.0);
}

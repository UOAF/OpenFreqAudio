namespace OpenFreqAudio;

/// <summary>
/// Calculates two-ray interference each sample
/// (from phase-shift between line-of-sight and a reflection off water).
/// </summary>
/// <remarks>
/// The phase starts from <see cref="AudioParams.ReflectionPhase"/> at the start of a transmission
/// and is integrated from there using <see cref="AudioParams.ReflectionRateHz"/>.
/// The two ends poll their positions at different times, and the path-length excess
/// is hundreds of wavelengths, so each new phase from physics updates could jump
/// by tens of degrees or more.
///
/// It also keeps the deepest fade of the current transmission, for logging.
/// /// </remarks>
internal class ReflectionFader
{
    private const double TwoPi = 2.0 * Math.PI;

    /// <summary>
    /// Below this |R|, the two-ray gain is within 0.001 dB of 1, so we skip the math.
    /// </summary>
    internal const double MinReflectionAmplitude = 1e-4;

    // See BeginCallback.
    private bool _reflects;
    private double _r;
    private double _rSlope;
    private double _step;
    private double _stepSlope;

    public double Phase { get; private set; }

    /// <summary>
    /// The lowest two-ray gain since <see cref="Start"/>, as an amplitude ratio.
    /// </summary>
    public double MinGain { get; private set; } = 1.0;

    /// <summary>
    /// The lowest carrier amplitude with the two-ray gain since <see cref="Start"/>,
    /// or infinity if <see cref="Next"/> did not run.
    /// Relative to unit noise,
    /// so 20·log10 of this is the lowest C/N.
    /// </summary>
    public double MinCarrier { get; private set; } = double.PositiveInfinity;

    /// <summary>
    /// True if the carrier had a water reflection at any time since <see cref="Start"/>.
    /// </summary>
    public bool HadReflection { get; private set; }

    /// <summary>
    /// The two-ray gain |1 + R·e^jφ|, capped at 1.
    /// </summary>
    /// <remarks>
    /// The cap follows ITU-R P.528-5 §8 eq (64), WRL = min(|1 + R|, 1).
    /// P.528 treats the line-of-sight two-ray region as loss only.
    /// One value at the carrier frequency is sufficient for the whole voice band,
    /// because the two-ray coherence bandwidth is much wider than a few kHz.
    /// </remarks>
    /// <param name="r">The signed reflection amplitude, relative to the direct ray</param>
    /// <param name="phi">The reflection phase, in radians</param>
    internal static double TwoRayGain(double r, double phi) =>
        Math.Min(1.0, Math.Sqrt(Math.Max(0.0, 1.0 + r * r + 2.0 * r * Math.Cos(phi))));

    /// <summary>
    /// Start a new transmission at <paramref name="phase"/>, and forget the fades of the last one.
    /// </summary>
    public void Start(float phase)
    {
        Phase = float.IsFinite(phase) ? Wrap(phase) : 0.0;
        MinGain = 1.0;
        MinCarrier = double.PositiveInfinity;
        HadReflection = false;
    }

    /// <summary>
    /// Get ready for one callback of <paramref name="samples"/> samples.
    /// R and the rate ramp linearly from <paramref name="start"/> to <paramref name="end"/>,
    /// as the mixer ramps the carrier.
    /// Call <see cref="Next"/> once for each sample of the callback after this,
    /// so the last sample lands on the end values, where the next callback starts.
    /// </summary>
    public void BeginCallback(CarrierState start, CarrierState end, int samples)
    {
        double stepStart = TwoPi * start.ReflectionRateHz / AudioFormat.SampleRate;
        double stepEnd = TwoPi * end.ReflectionRateHz / AudioFormat.SampleRate;
        bool finite = double.IsFinite(start.ReflectionAmplitude) && double.IsFinite(end.ReflectionAmplitude) &&
                      double.IsFinite(stepStart) && double.IsFinite(stepEnd);
        if (!finite || samples <= 0)
        {
            _reflects = false;
            _r = 0.0;
            _rSlope = 0.0;
            _step = 0.0;
            _stepSlope = 0.0;
            return;
        }

        _r = start.ReflectionAmplitude;
        _rSlope = (end.ReflectionAmplitude - start.ReflectionAmplitude) / samples;
        _step = stepStart;
        _stepSlope = (stepEnd - stepStart) / samples;
        _reflects = Math.Abs(start.ReflectionAmplitude) >= MinReflectionAmplitude ||
                    Math.Abs(end.ReflectionAmplitude) >= MinReflectionAmplitude;
        if (_reflects) HadReflection = true;
    }

    public double Next(double carrier)
    {
        // Step first, as the mixer does with n + 1, so the last sample lands on the end values.
        _r += _rSlope;
        _step += _stepSlope;

        double gain = _reflects ? TwoRayGain(_r, Phase) : 1.0;
        // Compare instead of Math.Min, so a non-finite carrier does not stay in the minimum.
        if (gain < MinGain) MinGain = gain;
        double heard = carrier * gain;
        if (heard < MinCarrier) MinCarrier = heard;

        // The phase keeps moving with no reflection, so it is continuous if R comes back.
        double phi = Phase + _step;
        if (phi >= TwoPi) phi -= TwoPi;
        else if (phi < 0) phi += TwoPi;
        Phase = phi;

        return gain;
    }

    private static double Wrap(double phase)
    {
        double wrapped = phase % TwoPi;
        return wrapped < 0 ? wrapped + TwoPi : wrapped;
    }
}

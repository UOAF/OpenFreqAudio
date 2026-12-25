using NWaves.Filters.BiQuad;

namespace OpenFreqAudio;

/// <summary>
/// What a radio handset's microphone picks up of the sound around the operator.
///
/// Modelled on the H-250/U handset of the AN/PRC-117F: a noise-cancelling dynamic microphone for
/// 300–3500 Hz, held at the mouth. Close gunfire, sharp cracks and big explosions come through. Wind,
/// footsteps and distant fire don't.
///
/// Only for the surroundings: don't run the operator's own voice through it.
/// Not thread-safe.
/// </summary>
public sealed class HandsetMicrophone
{
    private const double LowHz = 300;
    private const double HighHz = 3500;

    // Noise cancelling: distant sound against the voice at the mouth. No curve for the H-250/U is public, so this is
    // the conventional noise-cancelling microphone in patent US 7,162,041: about -10 dB at 300 Hz, -8 dB at 1 kHz and
    // -2 dB at 3 kHz.
    private const double CancelHz = 1500;
    private const double CancelQ = 0.85; // as NWaves defines it
    private const double CancelDb = -9;
    private const double CancelOverallDb = -1;

    /// <summary>
    /// Below this peak level, after the microphone's own filtering, sound fades out. Beside a voice at the mouth,
    /// wind and footsteps are far too quiet to be heard, but a game plays them only some 20 dB below a blast. This
    /// restores the difference. Set from the levels of a game's sounds, not from microphone data.
    /// </summary>
    private const float Threshold = 0.1f;

    /// <summary>Each dB below the threshold comes out as this many.</summary>
    private const float ExpansionRatio = 3;

    /// <summary>The highest output level: -12 dBFS, which leaves room for the voice.</summary>
    public const float Ceiling = 0.25f;

    private const double ReleaseSeconds = 0.25;
    private const double OpenSeconds = 0.001;

    private readonly BiQuadFilter[] _filters;
    private readonly float _overall = (float)Math.Pow(10, CancelOverallDb / 20);
    private readonly float _release;
    private readonly FirstOrderFilter _gate;
    private float _envelope;

    public HandsetMicrophone(int sampleRate)
    {
        // Each pair makes a 4th-order Butterworth filter. NWaves' own, as one section with float coefficients, is too
        // imprecise at 300 Hz: it lets bass through.
        _filters =
        [
            new HighPassFilter(LowHz / sampleRate, 0.541), new HighPassFilter(LowHz / sampleRate, 1.307),
            new LowPassFilter(HighHz / sampleRate, 0.541), new LowPassFilter(HighHz / sampleRate, 1.307),
            new LowShelfFilter(CancelHz / sampleRate, CancelQ, CancelDb)
        ];
        _release = (float)Math.Exp(-1 / (sampleRate * ReleaseSeconds));
        _gate = FirstOrderFilter.MakeFirstOrderFilter(OpenSeconds, sampleRate, 0);
    }

    /// <summary>Filters mono samples in place.</summary>
    public void Process(Span<float> samples)
    {
        foreach (ref var sample in samples)
        {
            // A NaN would stay in the filters for good.
            var x = float.IsFinite(sample) ? sample : 0;
            foreach (var filter in _filters) x = filter.Process(x);
            x *= _overall;

            _envelope = Math.Max(Math.Abs(x), _envelope * _release);
            var gate = _gate.Apply(_envelope < Threshold
                ? MathF.Pow(_envelope / Threshold, ExpansionRatio - 1)
                : 1);
            sample = gate * (_envelope > Ceiling ? x * Ceiling / _envelope : x);
        }
    }
}

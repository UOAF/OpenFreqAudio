namespace OpenFreqAudio.Tests;

public class HandsetMicrophoneTests
{
    private const int Fs = AudioFormat.SampleRate;

    /// <summary>One second of a tone through the microphone.</summary>
    private static float[] Tone(double hz, float amplitude)
    {
        var samples = Enumerable.Range(0, Fs)
            .Select(n => amplitude * (float)Math.Sin(2 * Math.PI * hz * n / Fs)).ToArray();
        new HandsetMicrophone(Fs).Process(samples);
        return samples;
    }

    /// <summary>RMS of the second half, once the filters have settled.</summary>
    private static double SettledRms(float[] samples) =>
        Math.Sqrt(samples.Skip(samples.Length / 2).Average(s => (double)s * s));

    [Theory]
    [InlineData(300, 0.6f, -13)] // -10 dB noise cancelling, -3 dB at the edge of the band
    [InlineData(1000, 0.5f, -8)]
    [InlineData(2500, 0.25f, -3)]
    public void CancelsDistantSound_LikeANoiseCancellingMicrophone(double hz, float amplitude, double expectedDb)
    {
        var gain = SettledRms(Tone(hz, amplitude)) / (amplitude / Math.Sqrt(2));
        Assert.Equal(expectedDb, 20 * Math.Log10(gain), tolerance: 0.5);
    }

    [Theory]
    [InlineData(80, 0.9f)] // outside the band
    [InlineData(12000, 0.9f)]
    [InlineData(1000, 0.03f)] // too quiet beside a voice at the mouth
    public void RemovesWhatItWouldNotPickUp(double hz, float amplitude) =>
        Assert.True(SettledRms(Tone(hz, amplitude)) < 0.001);

    [Fact]
    public void LetsACrackThroughAtOnce_OutOfSilence()
    {
        var samples = new float[Fs / 2];
        for (var n = 0; n < 480; n++) samples[Fs / 4 + n] = (float)Math.Sin(2 * Math.PI * 2000 * n / Fs);
        new HandsetMicrophone(Fs).Process(samples);
        Assert.True(samples.Skip(Fs / 4).Take(144).Max(Math.Abs) > 0.2f); // within 3 ms
    }

    [Fact]
    public void HoldsBlastsBelowTheCeiling() =>
        Assert.True(Tone(1000, 1f).Max(Math.Abs) <= HandsetMicrophone.Ceiling * 1.0001f);

    [Fact]
    public void RecoversFromNaN()
    {
        var microphone = new HandsetMicrophone(Fs);
        microphone.Process([float.NaN, float.PositiveInfinity]);
        var after = Enumerable.Repeat(0.1f, 100).ToArray();
        microphone.Process(after);
        Assert.All(after, s => Assert.True(float.IsFinite(s)));
    }

    [Fact]
    public void SilenceStaysSilent()
    {
        // The filters are float IIR: make sure they die away after a blast instead of ringing on.
        var microphone = new HandsetMicrophone(Fs);
        microphone.Process(Enumerable.Range(0, Fs).Select(n => (float)Math.Sin(n * 0.1)).ToArray());
        var silence = new float[Fs * 5];
        microphone.Process(silence);
        Assert.All(silence.Skip(Fs * 4), s => Assert.True(Math.Abs(s) < 1e-6f));
    }
}

namespace OpenFreqAudio.Tests;

public class HandsetAmbientEffectTests
{
    private const int Fs = AudioFormat.SampleRate;

    private static float[] Apply(float[] samples, float volume = 1f)
    {
        AmbientNoiseEffectFactory.Create(AmbientNoiseType.Handset, Fs).ApplyPreFade(samples, 0, samples.Length, volume);
        return samples;
    }

    private static float[] Tone(double hz) =>
        Enumerable.Range(0, Fs).Select(n => 0.5f * (float)Math.Sin(2 * Math.PI * hz * n / Fs)).ToArray();

    [Theory]
    [InlineData(300, -0.1)]
    [InlineData(1000, -1.0)]
    [InlineData(2000, -3.0)]
    [InlineData(3000, -5.1)]
    public void MufflesHighFrequencies(double hz, double expectedDb)
    {
        var gain = Apply(Tone(hz)).Skip(Fs / 2).Max() / 0.5;
        Assert.Equal(expectedDb, 20 * Math.Log10(gain), tolerance: 0.3);
    }

    [Fact]
    public void AddsNoNoise() => Assert.All(Apply(new float[Fs]), s => Assert.Equal(0f, s));

    [Fact]
    public void AtZeroVolume_LeavesTheVoiceAlone() => Assert.Equal(Tone(3000), Apply(Tone(3000), volume: 0f));

    [Fact]
    public void KeepsTheNumbersThatClientsSend()
    {
        Assert.Equal(5, (int)AmbientNoiseType.Stationary);
        Assert.Equal(6, (int)AmbientNoiseType.Handset);
    }
}

namespace OpenFreqAudio.Tests;

public class ClearVoiceMixerTests
{
    private const int Frame = AudioFormat.OpusSamplesPerFrame;

    private static short[] Constant(int samples, float value) =>
        Enumerable.Repeat((short)(value * short.MaxValue), samples).ToArray();

    private static float[] Mix(ClearVoiceMixer mixer, int frames, float volume = 1)
    {
        var stereo = new float[frames * 2];
        mixer.Mix(stereo, volume);
        return stereo;
    }

    [Fact]
    public void StartsOnceItHasEnough_AndGivesEachEarItsLevel()
    {
        var mixer = new ClearVoiceMixer();
        mixer.Push("a", Constant(Frame, 0.5f), 0.8f, 0.2f);
        Assert.All(Mix(mixer, 480), s => Assert.Equal(0, s));

        mixer.Push("a", Constant(Frame, 0.5f), 0.8f, 0.2f);
        var stereo = Mix(mixer, 480, volume: 0.5f);
        Assert.Equal(0.5f * 0.8f * 0.5f, stereo[^2], 3);
        Assert.Equal(0.5f * 0.2f * 0.5f, stereo[^1], 3);
    }

    [Fact]
    public void AddsVoicesToWhatIsThere()
    {
        var mixer = new ClearVoiceMixer();
        mixer.Push("a", Constant(2 * Frame, 0.2f), 1, 1);
        mixer.Push("b", Constant(2 * Frame, 0.3f), 1, 1);
        var stereo = Enumerable.Repeat(0.1f, 960).ToArray();
        mixer.Mix(stereo, 1);
        Assert.Equal(0.6f, stereo[^1], 3);
    }

    [Fact]
    public void NeverStepsAbruptly_AtTheStart_TheEnd_OrWhenTheSpeakerMoves()
    {
        var mixer = new ClearVoiceMixer();
        mixer.Push("a", Constant(2 * Frame, 1), 1, 0);
        var left = new List<float>();
        void Listen()
        {
            var stereo = Mix(mixer, 480);
            for (var i = 0; i < stereo.Length; i += 2) left.Add(stereo[i]);
        }

        Listen();
        mixer.Push("a", Constant(Frame, 1), 0.2f, 0);
        for (var i = 0; i < 10; i++) Listen();

        Assert.Equal(0, left[^1]);
        Assert.True(left.Max() > 0.99f);
        for (var i = 1; i < left.Count; i++) Assert.InRange(Math.Abs(left[i] - left[i - 1]), 0, 0.01f);
    }

    /// <summary>A sound device can ask for more at once than a voice buffers to start.</summary>
    [Theory]
    [InlineData(480)]
    [InlineData(1024)]
    [InlineData(4800)]
    public void PlaysWithoutGaps_WhateverLengthTheDeviceAsksFor(int frames)
    {
        var mixer = new ClearVoiceMixer();
        var heard = new List<float>();
        var pushed = 0;
        for (var played = 0; played < AudioFormat.SampleRate * 2; played += frames)
        {
            while (pushed < played + frames)
            {
                mixer.Push("a", Constant(Frame, 0.5f), 1, 1);
                pushed += Frame;
            }

            heard.AddRange(Mix(mixer, frames));
        }

        var voice = heard.SkipWhile(s => s == 0).Skip(1000).ToList();
        Assert.True(voice.Count > AudioFormat.SampleRate * 3);
        Assert.All(voice, s => Assert.InRange(s, 0.49f, 0.51f));
    }

    [Fact]
    public void DropsTheOldestAudio_WhenItFallsBehind()
    {
        var mixer = new ClearVoiceMixer();
        mixer.Push("a", Constant(ClearVoiceMixer.MaxSamples, 0.1f), 1, 1);
        mixer.Push("a", Constant(2 * Frame, 0.5f), 1, 1);
        Assert.Equal(0.5f, Mix(mixer, 480)[^1], 3);
    }

    [Fact]
    public void ForgetsASpeakerWhoLeft()
    {
        var mixer = new ClearVoiceMixer();
        mixer.Push("a", Constant(3 * Frame, 0.5f), 1, 1);
        mixer.Remove("a");
        Assert.All(Mix(mixer, 480), s => Assert.Equal(0, s));
    }
}

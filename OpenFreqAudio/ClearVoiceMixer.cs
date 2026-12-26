namespace OpenFreqAudio;

/// <summary>
/// Voices heard in person instead of over a radio: no radio effects, only a level for each ear, and a low-pass
/// for what stands in between, such as a car's body. The caller works both out from where the speaker is.
///
/// <see cref="Push"/> and <see cref="Mix"/> can run on different threads.
/// </summary>
public sealed class ClearVoiceMixer
{
    /// <summary>What a voice buffers before it starts, so that it doesn't stutter: two Opus frames.</summary>
    public const int StartSamples = 2 * AudioFormat.OpusSamplesPerFrame;

    /// <summary>The most a voice buffers. Past this, the oldest audio goes.</summary>
    public const int MaxSamples = AudioFormat.SampleRate / 4;

    /// <summary>A voice fades in and out over this, so that it never clicks: 5 ms.</summary>
    private const int FadeSamples = AudioFormat.SampleRate / 200;

    private sealed class Voice
    {
        public readonly Queue<float> Samples = new(MaxSamples);
        public bool Playing;
        public float Fade;
        public (float Left, float Right) Gain;
        public (float Left, float Right) TargetGain;

        // Two one-pole low-passes in a row. At 1 they let everything through.
        public float Smoothing;
        public float TargetSmoothing;
        public float Low1, Low2;
    }

    private readonly Dictionary<string, Voice> _voices = [];
    private readonly Lock _lock = new();

    /// <summary>Queues a speaker's audio (mono, 16-bit).</summary>
    /// <param name="left">Level for the left ear. The mix moves to it smoothly.</param>
    /// <param name="right">Level for the right ear.</param>
    /// <param name="cutoffHz">Muffles the voice above this. Infinite for a voice in the open.</param>
    public void Push(string speakerId, ReadOnlySpan<short> audio, float left, float right,
        float cutoffHz = float.PositiveInfinity)
    {
        lock (_lock)
        {
            if (!_voices.TryGetValue(speakerId, out var voice))
                _voices[speakerId] = voice = new Voice();

            voice.TargetGain = (left, right);
            voice.TargetSmoothing = 1 - MathF.Exp(-2 * MathF.PI * cutoffHz / AudioFormat.SampleRate);
            foreach (var sample in audio) voice.Samples.Enqueue(sample / (float)short.MaxValue);

            if (voice.Samples.Count <= MaxSamples) return;
            while (voice.Samples.Count > StartSamples) voice.Samples.Dequeue();
            voice.Fade = 0;
        }
    }

    /// <summary>Adds every voice to interleaved stereo audio.</summary>
    public void Mix(Span<float> stereo, float volume)
    {
        var frames = stereo.Length / 2;
        if (frames == 0) return;
        lock (_lock)
        {
            foreach (var voice in _voices.Values) MixVoice(voice, stereo, frames, volume);
        }
    }

    private static void MixVoice(Voice voice, Span<float> stereo, int frames, float volume)
    {
        if (!voice.Playing)
        {
            // Enough for this call and the next frame's arrival, whatever length the sound device asks for.
            var needed = Math.Clamp(frames + AudioFormat.OpusSamplesPerFrame, StartSamples, MaxSamples);
            if (voice.Samples.Count < needed) return;
            voice.Playing = true;
            voice.Fade = 0;
            voice.Gain = voice.TargetGain;
            voice.Smoothing = voice.TargetSmoothing;
            voice.Low1 = voice.Low2 = 0;
        }

        var count = Math.Min(frames, voice.Samples.Count);
        var stepLeft = (voice.TargetGain.Left - voice.Gain.Left) / frames;
        var stepRight = (voice.TargetGain.Right - voice.Gain.Right) / frames;
        var stepSmoothing = (voice.TargetSmoothing - voice.Smoothing) / frames;
        for (var i = 0; i < count; i++)
        {
            voice.Gain.Left += stepLeft;
            voice.Gain.Right += stepRight;
            voice.Smoothing += stepSmoothing;
            // Down as the last buffered samples go out: more may never come.
            var fadeLimit = Math.Min(1, voice.Samples.Count / (float)FadeSamples);
            voice.Fade = Math.Min(fadeLimit, voice.Fade + 1f / FadeSamples);
            voice.Low1 += voice.Smoothing * (voice.Samples.Dequeue() - voice.Low1);
            voice.Low2 += voice.Smoothing * (voice.Low1 - voice.Low2);
            var sample = voice.Low2 * voice.Fade * volume;
            stereo[i * 2] += sample * voice.Gain.Left;
            stereo[i * 2 + 1] += sample * voice.Gain.Right;
        }

        // The voice ended or its audio is late. Either way it fades in again.
        if (voice.Samples.Count == 0) voice.Playing = false;
    }

    /// <summary>Forgets a speaker who left.</summary>
    public void Remove(string speakerId)
    {
        lock (_lock) _voices.Remove(speakerId);
    }

    public void Clear()
    {
        lock (_lock) _voices.Clear();
    }
}

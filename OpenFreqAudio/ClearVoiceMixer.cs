namespace OpenFreqAudio;

/// <summary>
/// Voices heard in person instead of over a radio: no radio effects, only a level for each ear, which the caller
/// works out from where the speaker stands.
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
    }

    private readonly Dictionary<string, Voice> _voices = [];
    private readonly Lock _lock = new();

    /// <summary>Queues a speaker's audio (mono, 16-bit).</summary>
    /// <param name="left">Level for the left ear. The mix moves to it smoothly.</param>
    /// <param name="right">Level for the right ear.</param>
    public void Push(string speakerId, ReadOnlySpan<short> audio, float left, float right)
    {
        lock (_lock)
        {
            if (!_voices.TryGetValue(speakerId, out var voice))
                _voices[speakerId] = voice = new Voice();

            voice.TargetGain = (left, right);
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
        }

        var count = Math.Min(frames, voice.Samples.Count);
        var stepLeft = (voice.TargetGain.Left - voice.Gain.Left) / frames;
        var stepRight = (voice.TargetGain.Right - voice.Gain.Right) / frames;
        for (var i = 0; i < count; i++)
        {
            voice.Gain.Left += stepLeft;
            voice.Gain.Right += stepRight;
            // Down as the last buffered samples go out: more may never come.
            var fadeLimit = Math.Min(1, voice.Samples.Count / (float)FadeSamples);
            voice.Fade = Math.Min(fadeLimit, voice.Fade + 1f / FadeSamples);
            var sample = voice.Samples.Dequeue() * voice.Fade * volume;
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

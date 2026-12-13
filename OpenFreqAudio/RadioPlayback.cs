using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using ManagedBass;
using ManagedBass.Mix;
using Microsoft.Extensions.Logging;
using NWaves.Filters.Butterworth;
using static OpenFreqAudio.AudioFormat;

// ReSharper disable InconsistentNaming

namespace OpenFreqAudio;

/// <summary>
/// RadioPlayback
/// - Push (WebRTC) streams use a per-stream circular float ring buffer.
/// - File-based streams are decoded by a background reader task that fills the same ring buffer,
/// - PushAudioData converts incoming bytes (16-bit PCM or 32-bit float) into floats and writes into the ring buffer.
/// </summary>
public class RadioPlayback : IDisposable
{
    // AGC attack and decay are exponential functions -
    // for a time constant tau, if Fs is our sample rate,
    // AGC ramps down each sample at e^(-1/tau * Fs).
    // This means we ramp about 95% of the way in 3 tau,
    // 99% of the way in 4.6 tau, etc.
    // See: https://en.wikipedia.org/wiki/RC_circuit
    //
    // Radio specifications I found suggest AGC should attack
    // (ramp up) in about ~3ms, and decay (ramp down) in ~100ms;
    // published figures for AM put the decay at 0.1-0.3 s.
    // (We want to quickly attenuate as someone starts talking,
    // then hold their level constant-ish, not crank the gain if they pause.)
    // Pick time constants which are about a third of those.
    // (Feel free to tune these by ear!)
    public const double AgcAttack = 0.003f / 3;
    public const double AgcDecay = 0.1f / 3;

    // Time constant of the squelch detector that opens the gate. It is deliberately
    // separate from the AGC and about ten times slower.
    //
    // The AGC needs a fast attack, but this makes it a peak tracker,
    // and VHF background noise is impulsive — along with a constant Gaussian "hiss"
    // from the receiver and from cosmic noise, it has a crackle that comes from
    // Poisson-distributed spikes of man-made noise. (See BackgroundNoiseGenerator for more details.)
    // Driving the gate from the AGC therefore lets these sudden peaks break squelch even
    // with nobody transmitting. Their short duration (~125 us based on the passband) means
    // they're too fast for AGC to respond, which makes them quite loud as well.
    //
    // A real noise-operated or RSSI squelch instead averages over tens of ms, where a 125 us
    // impulse is worth about 1% of the window. Measured over 295 s of noise at 127 MHz, at
    // the same threshold: 1.01 breaks/s from the AGC, 0.25/s at tau = 3 ms, none at 10 ms.
    public const double SquelchTau = 0.010;

    // Time constant of the second squelch detector, which only ever closes the gate.
    //
    // One detector and one threshold make the close time grow with signal strength.
    // The detector decays from the received power P down through the threshold, which
    // takes SquelchTau · ln((P - 1) / 3). That is 35 ms at 20 dB C/N but 171 ms at
    // 78 dB, and the link budget hands us 78 dB for an aircraft a kilometre away.
    // Every strong transmitter therefore leaves a long noise tail when it stops.
    //
    // A second, faster detector cuts that tail without letting impulses through,
    // because it can only close a gate that SquelchTau has already opened. Impulse
    // immunity stays entirely with the slow detector. Measured close times at
    // 20/40/60/78 dB C/N: 8/18/27/35 ms, against 35/82/128/171 ms from SquelchTau alone.
    public const double SquelchReleaseTau = 0.002;

    // Hysteresis: the gate closes at this fraction of the power that opens it, so 3 dB.
    //
    // One threshold for both directions chatters whenever the received power sits on
    // it. Measured at 4 dB C/N: 148 open/close cycles per second, with the gate open
    // 27% of the time. Real squelch circuits put hysteresis around the comparator for
    // exactly this reason.
    public const float SquelchCloseRatio = 0.5f;

    // Warn about stream gaps at most this often per stream, since drifting clocks
    // repeat the same gap on every cycle.
    private const double StreamGapLogIntervalSeconds = 5.0;

    // Real aircraft radios don't have 100% modulation.
    // A bunch of the standards are paywalled, but those I've found
    // suggest minimum specs are 85% modulation, with 90-95% being common.
    // https://www.etsi.org/deliver/etsi_i_ets/300600_300699/300676/01_20_91/ets_300676e01c.pdf
    // https://avweb.com/avionics/vhf-nav-comm-basics/
    public const double ModIndex = 0.95;

    private class RadioStream
    {
        public string StreamId { get; set; } = "";
        public int FrequencyKHz { get; set; }
        public int BassStreamHandle { get; set; } // 0 for push streams
        public int BassMixerHandle { get; set; } // 0 if no mixer (push streams)
        public bool IsPush { get; set; } // true for WebRTC / pushed audio
        public required RadioEffect RadioEffect { get; set; }
        public required AudioParams CurrentParams { get; set; }

        // The carrier from CurrentParams, smoothed over time so it never steps.
        // Only touched on the DSP thread.
        public required CarrierSmoother CarrierSmoother { get; init; }

        // The carrier from CarrierSmoother at the start and end of this callback.
        // The mixer ramps linearly between them.
        // (We could step the smoother every audio sample, but this would be a lot more math
        // for negligible gain - given a physics update rate of 5-10 Hz, this approach
        // is only ever off by thousandths of a Hz in Doppler or dB in SNR.)
        // Only ever touched on the DSP thread.
        public CarrierState CarrierStart;
        public CarrierState CarrierEnd;

        // Phase of this stream's carrier, relative to the channel frequency,
        // in radians, wrapped to [0, 2π). Integrated per sample in so that a change
        // in carrier frequency (e.g. Doppler shift) doesn't cause audible phase jumps.
        // Only ever touched on the DSP thread.
        public double CarrierPhase;

        // The two-ray fading from the reflection off water, which multiplies the carrier per sample.
        // It also keeps the deepest fade of the current transmission, for the RX end line.
        // Only touched on the DSP thread, except for the last RX end line in StopStreamInternal.
        public ReflectionFader ReflectionFader { get; } = new();

        // Audio to play is pushed here and pulled by playback.
        public SyncRope<float> Buffer { get; } = new();
        // Scratch space for decoding and FX application
        public float[] Scratch { get; set; } = [];
        // A view of Scratch that contains valid samples.
        // (Should we have some method fill scratch and set this?)
        public Memory<float> Samples { get; set; }

        // For file-based streams we run a reader task that decodes and pushes into the ring
        public CancellationTokenSource? FileReaderCts { get; set; }
        public Task? FileReaderTask { get; set; }

        // Transmission state (separate from stream lifecycle)
        public AmbientNoiseType AmbientNoise { get; set; } = AmbientNoiseType.None;

        // Tracking for the mid-transmission gap warning. A callback that finds Buffer
        // empty drops this stream's carrier, which notches the envelope and can close
        // the squelch. See BeginStreamGap and EndStreamGap. DSP thread only.
        public long LastAudioTicks;
        public long GapStartTicks;
        public long LastGapLogTicks;

        // The current transmission, for the RX end line. See LogTalkspurtEnd. DSP thread only,
        // except for StopStreamInternal.
        public long TalkspurtStartTicks;
        public bool TalkspurtOpen;

        public void StopFileReader()
        {
            try
            {
                FileReaderCts?.Cancel();
                FileReaderTask?.Wait(100);
            }
            catch
            {
                // we don't care for any errors here
            }
            finally
            {
                FileReaderCts = null;
                FileReaderTask = null;
            }
        }
    }

    // Can a guy get a Complex<T> around here?
    struct IQ<T>
    {
        public T I;
        public T Q;
    }

    /// <summary>
    /// Per-slot radio state: one instance per (frequency, slotId) pair.
    /// Each slot is its own receiver — it owns the full signal-processing chain
    /// (noise, AGC, band-pass filters, squelch) as well as its output params (volume, pan).
    /// </summary>
    internal class RadioConfig
    {
        // Which slot this is, for logs.
        public Guid SlotId { get; init; }

        // True while this slot's receiver state is non-finite and being reset,
        // so that's logged once per run instead of every callback. DSP thread only.
        public bool WasNonFinite { get; set; }

        public bool IsTuned { get; set; }
        public float Volume { get; set; } = 1.0f;
        /// <summary>Pan position: -100 = full left, 0 = center (both), +100 = full right.</summary>
        public int Pan { get; set; } = 0;
        /// <summary>Squelch threshold: 0 = always open (hear noise), 1 = normal gate (only signals break squelch).</summary>
        public float SquelchLevel { get; set; } = 1.0f;
        public bool WasSquelchOpen { get; set; }

        /// <summary>The receiver's noise figure, which sets how much of the noise is Gaussian.</summary>
        public double NoiseFigureDb { get; set; } = ExternalNoise.DefaultNoiseFigureDb;

        public BackgroundNoiseGenerator? NoiseGenerator { get; set; }

        // Regardless of our sample rate, we want to band-pass between ~300 and 3000 khz
        // to get our radio sound. Chain two filters
        // (a high-pass to remove low freqs & DC, then a low-pass).
        // This fits our needs better than alternatives:
        //
        // - A single-Butterworth bandpass either has to be relatively low-order
        //   with mediocre rolloff, or else it gets very unstable when we pass
        //   it only positive values from our envelope.
        //
        // - An equivalent FIR filter needs > 512 taps, adding delays of 5ms and up.
        public HighPassFilter HighPass { get; } =
            new HighPassFilter(300.0 / SampleRate, 3);
        public LowPassFilter LowPass { get; } =
            new LowPassFilter(3000.0 / SampleRate, 6);

        // AGC gain; varies as a low-pass of the received signal
        // according to attack and decay params below.
        public AttackDecayFilter Agc = AttackDecayFilter.MakeAttackDecayFilter(AgcAttack, AgcDecay, SampleRate);

        // The gate runs two detectors on the same mean power. Only SquelchDetector
        // opens it, so an impulse too short to move that slow detector can never break
        // squelch. Only SquelchReleaseDetector closes it, so the tail after a
        // transmitter stops doesn't grow with how strong that transmitter was.
        public FirstOrderFilter SquelchDetector =
            FirstOrderFilter.MakeFirstOrderFilter(SquelchTau, SampleRate, 1.0);

        public FirstOrderFilter SquelchReleaseDetector =
            FirstOrderFilter.MakeFirstOrderFilter(SquelchReleaseTau, SampleRate, 1.0);

        /// <summary>
        /// Whether the gate is open. This has to survive across callbacks, since the
        /// hysteresis means each threshold only applies in one direction. DSP thread only.
        /// </summary>
        public bool SquelchOpen;

        /// <summary>
        /// The mean powers this slot's gate opens and closes at.
        /// Typical squelch is at +6 dB, which is a factor of 2x on the envelope.
        /// The detectors track mean power, so square that.
        /// </summary>
        public (float Open, float Close) SquelchPowers()
        {
            float threshold = SquelchLevel * 2.0f;
            float open = threshold * threshold;
            return (open, open * SquelchCloseRatio);
        }

        /// <summary>
        /// Advance both detectors with one sample's mean power, then return whether the
        /// gate is open. The slow detector only opens the gate and the fast one only
        /// closes it, so an impulse can cut a tail short but can never break squelch.
        /// A NaN loses both comparisons and so closes the gate, which is the safe way
        /// round: an open gate is how a NaN would reach the shared mix.
        /// </summary>
        public bool StepSquelch(float power, float openPower, float closePower)
        {
            SquelchDetector.Apply(power);
            SquelchReleaseDetector.Apply(power);
            SquelchOpen = SquelchOpen
                ? SquelchReleaseDetector.D1 >= closePower
                : SquelchDetector.D1 >= openPower;
            return SquelchOpen;
        }

        /// <summary>
        /// False if the detectors or the band-pass have gone NaN or infinite.
        /// Every sample passes through all of them, and they all latch a bad value,
        /// so checking once per callback catches one anywhere in it.
        /// </summary>
        /// <param name="output">This callback's band-passed output. The band-pass state isn't
        /// visible, but a bad value in it shows up in the last sample.</param>
        public bool IsFinite(ReadOnlySpan<float> output) =>
            float.IsFinite(Agc.D1) && float.IsFinite(SquelchDetector.D1) &&
            float.IsFinite(SquelchReleaseDetector.D1) &&
            (output.IsEmpty || float.IsFinite(output[^1]));

        public void ResetReceiver()
        {
            Agc.D1 = 1;
            SquelchDetector.D1 = 1;
            SquelchReleaseDetector.D1 = 1;
            SquelchOpen = false;
            HighPass.Reset();
            LowPass.Reset();
        }
    }


    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<RadioPlayback> _logger;

    // All incoming streams
    private readonly Dictionary<string, RadioStream> _streams = new();

    // Per-slot radio state (full signal-processing chain + output params), keyed by (frequency, slotId)
    private readonly Dictionary<(int freq, Guid slotId), RadioConfig> _slots = new();

    // Frequencies were we are currently transmitting and which are therefore muted
    private readonly HashSet<int> _transmittingFrequencies = new();

    private readonly object _lock = new();

    private int _masterStream;
    private DSPProcedure? _dspProc;

    /// <summary>
    /// Fired on errors that are meaningful to the user (device switch failures, playback loss).
    /// Message is already human-readable; no stack trace. Raised on the calling thread.
    /// Subscribe in OpenFreqService; do not subscribe from UI layers directly.
    /// </summary>
    public event Action<string>? UserFacingError;

    private void RaiseUserFacingError(string message)
    {
        UserFacingError?.Invoke(message);
        _logger.LogError("{UserMessage}", message);
    }

    // True after Initialize() — used to distinguish "no master stream yet" from
    // "master stream died after a failed device switch". ChangeOutputDevice always
    // attempts to (re)start the master stream when this is true, even if _masterStream == 0.
    private bool _isInitialized;

    // The BASS device index the current (or last successfully started) master stream ran on.
    // Populated in Initialize() and updated on each successful ChangeOutputDevice.
    // Used as the fallback target when a new device switch fails.
    private int _currentDeviceIndex = -1;
    private float[] _dspScratch = [];
    private float[] _stereoBuffer = [];

    // Summed carrier I/Q for one frequency, built once per callback and shared by every slot
    // tuned to it - all those slots hear the same transmitters, only the noise floor differs.
    //
    // TODO: With memory latency being what it is, we should compare perf of
    // - Quantizing to IQ<Int16>
    // - Just recalculating this each time.
    private IQ<float>[] _mixIQ = [];

    private const double TwoPi = 2.0 * Math.PI;

    private static readonly Lock _bassInitLock = new();

    private int _masterDspProcHandle;

    // Sidetone (own-voice loopback): mic samples pushed here from the recording callback,
    // drained and mixed in the DSP callback with both sides on separate BASS audio threads,
    // so we use a lock-free SPSC ring buffer instead of SyncRope to avoid any lock on the hot path.
    private readonly SidetoneSpscBuffer _sidetoneBuffer = new(8192); // 8192 floats ≈ 170ms @ 48kHz
    private float[] _sidetoneScratch = [];
    public bool SidetoneEnabled { get; set; }
    public float SidetoneVolume { get; set; } = 0.4f;
    public float MasterVolume { get; set; } = 1.0f;

    public void PushSidetone(ReadOnlySpan<float> samples) => _sidetoneBuffer.Write(samples);
    public void ClearSidetone() => _sidetoneBuffer.Clear();

    // --- Session capture (one combined stereo mix: incoming as heard with pan + own voice centered,
    //     with the radio tone of OwnVoiceRadioRenderer). The mix can be written to an Ogg Opus file
    //     OR streamed to a separate playback device (e.g. a virtual cable). Exclusive in practice,
    //     but both sinks are supported independently here. ---
    private bool _recording;        // file sink active
    private OggOpusRecorder? _recorder;
    private bool _monitoring;       // device sink active
    private int _monitorStream;     // push stream on the monitor output device
    private OwnVoiceRadioRenderer? _ownVoiceRenderer;
    // Keeps the capture mix under full scale. Reset when a capture starts, so it doesn't start
    // with the last 2 ms of the previous one. Both are used only on the DSP thread.
    private readonly PeakLimiter _captureLimiter = new(SampleRate, channels: 2);
    private bool _wasCapturing;
    private float[] _recordStereo = [];
    private float[] _ownVoiceScratch = [];
    // Own mic samples pushed here from the recording callback (producer), drained on the
    // DSP thread (consumer). Same SPSC buffer used for sidetone.
    private readonly SidetoneSpscBuffer _recordOwnVoiceBuffer = new(8192);

    private bool Capturing => _recording || _monitoring;

    /// <summary>Feed own mic samples (mono, 48kHz, [-1,1]) for the outgoing side of the capture.</summary>
    public void PushOwnVoiceForRecording(ReadOnlySpan<float> samples)
    {
        if (Capturing) _recordOwnVoiceBuffer.Write(samples);
    }

    /// <summary>
    /// Transmitter ambient SFX for own voice in the capture. The SFX run for the whole capture,
    /// so set this before it starts. A capture that starts later picks up the current value.
    /// </summary>
    public AmbientNoiseType OwnVoiceAmbient
    {
        get;
        set
        {
            // Under the lock, so a renderer that EnsureCaptureRenderer creates at the same time
            // can't miss the new value.
            lock (_lock)
            {
                field = value;
                if (_ownVoiceRenderer != null) _ownVoiceRenderer.AmbientNoise = value;
            }
        }
    }

    public bool IsRecording => _recording;
    public bool IsMonitoring => _monitoring;
    public bool IsCapturing => Capturing;

    /// <summary>
    /// Wet/dry blend (0..1) of the ambient SFX on own voice in the capture.
    /// The band-pass runs at any setting, so own voice keeps the radio tone even at 0.
    /// </summary>
    public float OwnVoiceSfxVolume { get; set; } = 1.0f;

    /// <summary>
    /// True: own-voice ambient SFX (cockpit, mask, …) run for the whole capture, so the recording
    /// has them between transmissions too. False: the own-voice chain is heard only while PTT is
    /// keyed, faded in and out over a few ms so key-down/up don't click.
    /// </summary>
    public bool OwnVoiceSfxBetweenTransmissions { get; set; } = true;

    // Fade time of the own-voice gate when OwnVoiceSfxBetweenTransmissions is off.
    private const float OwnVoiceGateFadeSeconds = 0.010f;
    // Current own-voice gate gain (0..1). DSP thread only.
    private float _ownVoiceGate = 1f;

    public bool Apply3dEffects { get; set; }

    // Wet/dry blend (0..1) for the transmitter-side ambient noise layer.
    // 0 bypasses ambient SFX entirely; 1 applies them at full strength.
    public float AmbientNoiseVolume { get; set; } = 1.0f;

    public RadioPlayback(ILoggerFactory loggerFactory, int playbackDeviceIndex = -1)
    {
        _logger = loggerFactory.CreateLogger<RadioPlayback>();
        _loggerFactory = loggerFactory;
        lock (_bassInitLock)
        {
            // Just use the default device - BASS doesnt like any checks on that
            if (playbackDeviceIndex == -1)
            {
                Bass.Init(playbackDeviceIndex);
            }
            else
            {
                var deviceInfo = Bass.GetDeviceInfo(playbackDeviceIndex);
                if (!deviceInfo.IsInitialized)
                {
                    // Initialize the new device
                    if (!Bass.Init(playbackDeviceIndex, SampleRate, DeviceInitFlags.Default, IntPtr.Zero))
                    {
                        _logger.LogError($"Failed to initialize device {playbackDeviceIndex}: {Bass.LastError}");
                        return;
                    }
                }

                Bass.CurrentDevice = playbackDeviceIndex;
            }

            // Capture the actual BASS device index after init so we know the fallback target.
            // For default device (-1), Bass.CurrentDevice resolves to the real index after init.
            _currentDeviceIndex = Bass.CurrentDevice;

            // Configure BASS for low-latency operation
            Bass.Configure(Configuration.UpdatePeriod, 5);
            Bass.Configure(Configuration.PlaybackBufferLength, 10);
            Bass.Configure(Configuration.DeviceBufferLength, 10);
            Bass.Configure(Configuration.UpdateThreads, 1);

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // Use explicit path on non-Windows to avoid strange .NET lib*.so wrangling issues
                // We don't need to free it explicitly, this is covered by BASS
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "libbassmix.so"));
            }
        }
    }

    public void StartStream(string streamId, string filePath, AudioParams audioParams,
        AmbientNoiseType ambientNoise = AmbientNoiseType.None)
    {
        _logger.LogInformation($"Starting stream '{streamId} with Ambient {ambientNoise}");
        int bassStream;
        ChannelInfo info;

        lock (_lock)
        {
            if (_streams.ContainsKey(streamId)) StopStreamInternal(streamId);

            // Create BASS decode stream (float)
            bassStream = Bass.CreateStream(filePath, 0, 0, BassFlags.Loop | BassFlags.Float | BassFlags.Decode);
            if (bassStream == 0) throw new Exception($"BASS error creating stream '{streamId}': {Bass.LastError}");

            info = Bass.ChannelGetInfo(bassStream);

            _logger.LogInformation("File info: NativeRate={NativeRate}, Channels={Channels}, ResampledTo={InputRate}",
                info.Frequency, info.Channels, SampleRate);
        }

        lock (_lock)
        {
            // Create a BassMix mixer to resample from native rate to SampleRate
            int mixer = BassMix.CreateMixerStream(SampleRate, info.Channels,
                BassFlags.Decode | BassFlags.Float);
            if (mixer == 0)
                throw new Exception($"BASS error creating mixer for '{streamId}': {Bass.LastError}");
            if (!BassMix.MixerAddChannel(mixer, bassStream, BassFlags.Default))
                throw new Exception($"BASS error adding channel to mixer for '{streamId}': {Bass.LastError}");
            if (info.Channels != 1)
                throw new Exception($"BASS error: expected mono, got {info.Channels} channels");

            var stream = new RadioStream
            {
                StreamId = streamId,
                FrequencyKHz = audioParams.RadioFrequencyKHz,
                BassStreamHandle = bassStream,
                BassMixerHandle = mixer,
                IsPush = false,
                RadioEffect = new RadioEffect(SampleRate, info.Channels,
                        _loggerFactory.CreateLogger<RadioEffect>())
                    { AmbientNoise = ambientNoise },
                CurrentParams = audioParams,
                CarrierSmoother = new CarrierSmoother(audioParams),
                AmbientNoise = ambientNoise
            };

            // Start a background task that pulls resampled floats from the mixer and pushes them into the ring buffer.
            stream.FileReaderCts = new CancellationTokenSource();
            var token = stream.FileReaderCts.Token;
            int streamSampleRate = SampleRate;
            stream.FileReaderTask = Task.Run(() =>
            {
                try
                {
                    // Read in larger chunks for better throughput (8192 frames = ~185ms at 44.1kHz)
                    int chunkFrames = 8192;
                    int chunkSamples = chunkFrames;
                    int consecutiveNoData = 0;
                    int totalFramesRead = 0;

                    while (!token.IsCancellationRequested)
                    {
                        float[] readBuffer = new float[chunkSamples];
                        int bytesRequested = chunkSamples * sizeof(float);
                        int bytesRead = Bass.ChannelGetData(mixer, readBuffer, bytesRequested);

                        if (bytesRead <= 0)
                        {
                            // If we consistently get no data, sleep briefly to avoid CPU spin
                            consecutiveNoData++;
                            if (consecutiveNoData > 10)
                            {
                                Thread.Sleep(1);
                            }

                            if (consecutiveNoData == 1)
                            {
                                _logger.LogDebug(
                                    "Reached end of stream after reading {TotalFrames} total frames ({Duration:F2}s) at {Time:HH:mm:ss.fff} (StreamId: {StreamId})",
                                    totalFramesRead, (float)totalFramesRead / streamSampleRate, DateTime.Now, streamId);
                            }

                            continue;
                        }

                        consecutiveNoData = 0;

                        int samplesRead = bytesRead / sizeof(float);
                        totalFramesRead += samplesRead;

                        if (samplesRead > 0)
                        {
                            stream.Buffer.Fill(readBuffer.AsMemory()[..samplesRead]);

                            // Throttle reading to prevent flooding the ring buffer
                            // Dynamically adjust sleep time based on how full the buffer is

                            var currentFill = stream.Buffer.Available;
                            // Fill up to a second
                            var fillPercent = (float)currentFill / streamSampleRate;

                            // Calculate base sleep time (80% of audio duration)
                            int baseSleepMs = (int)((float)currentFill / streamSampleRate * 1000 * 0.8);

                            // Adjust sleep based on buffer fill level:
                            // - If buffer is >70% full, sleep extra to let DSP catch up
                            // - If buffer is <30% full, skip sleep to fill faster
                            // - Otherwise, use base sleep time
                            int adjustedSleepMs;
                            if (fillPercent > 0.70f)
                            {
                                // Buffer getting full - sleep longer (up to 2x base)
                                float multiplier = 1.0f + (fillPercent - 0.70f) / 0.30f; // 1.0 to 2.0
                                adjustedSleepMs = (int)(baseSleepMs * multiplier);
                            }
                            else if (fillPercent < 0.30f)
                            {
                                // Buffer running low - sleep less (down to 50% of base)
                                float multiplier = 0.5f + (fillPercent / 0.30f) * 0.5f; // 0.5 to 1.0
                                adjustedSleepMs = (int)(baseSleepMs * multiplier);
                            }
                            else
                            {
                                // Buffer in good range - use base sleep
                                adjustedSleepMs = baseSleepMs;
                            }

                            if (adjustedSleepMs > 0)
                            {
                                Thread.Sleep(adjustedSleepMs);
                            }
                        }
                    }

                    _logger.LogDebug("Task cancelled, exiting (StreamId: {StreamId})", streamId);
                }
                catch (OperationCanceledException)
                {
                    _logger.LogDebug("Task cancelled (StreamId: {StreamId})", streamId);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Exception in FileReader for stream {StreamId}", streamId);
                }
            }, token);

            _streams.Add(streamId, stream);

            _logger.LogInformation(
                "Added file stream {StreamId}: Freq={Frequency:F3}MHz, Power={Power}dBm, Channels={Channels}, NativeRate={NativeRate}Hz, ResampledTo={InputRate}Hz",
                streamId, audioParams.RadioFrequencyKHz / 1000.0, audioParams.ReceivedDb, info.Channels, info.Frequency,
                SampleRate);
        }
    }

    public void StartPushStream(string streamId, int sampleRate, int channels, AudioParams audioParams)
    {
        if (sampleRate != SampleRate)
        {
            throw new ArgumentException($"Push stream had sample rate of {sampleRate}, expected {SampleRate}");
        }
        if (channels != 1)
        {
            throw new ArgumentException($"Expected mono, got {channels} channels");
        }

        // Build the stream object outside the lock
        var newStream = new RadioStream
        {
            StreamId = streamId,
            FrequencyKHz = audioParams.RadioFrequencyKHz,
            BassStreamHandle = 0,
            IsPush = true,
            RadioEffect = new RadioEffect(sampleRate, channels,
                _loggerFactory.CreateLogger<RadioEffect>()),
            CurrentParams = audioParams,
            CarrierSmoother = new CarrierSmoother(audioParams),
        };

        lock (_lock)
        {
            // Re-check under lock — another thread may have added the same stream while
            // we were constructing newStream outside the lock.
            if (_streams.ContainsKey(streamId)) return;

            int ringFrames = (sampleRate * 150) / 1000; // 150ms
            int ringCapacity = ringFrames * Math.Max(1, channels);

            _logger.LogInformation("Stream '{StreamId}' on {Frequency:F3} MHz", streamId,
                audioParams.RadioFrequencyKHz / 1000.0);

            _streams.Add(streamId, newStream);
        }
    }

    // Accepts raw PCM bytes from WebRTC.
    // ambientNoise describes the acoustic environment of the transmitting platform and
    // is forwarded to RadioEffect so the correct SFX layer is applied post-demodulation.
    public bool PushAudioData(string streamId, Memory<short> audioData, AmbientNoiseType ambientNoise = AmbientNoiseType.None)
    {
        lock (_lock)
        {
            if (!_streams.TryGetValue(streamId, out var stream))
            {
                _logger.LogWarning("Stream '{StreamId}' not found", streamId);
                return false;
            }

            if (!stream.IsPush)
            {
                _logger.LogWarning("Stream '{StreamId}' is not a push stream", streamId);
                return false;
            }

            // Propagate ambient noise type to the effect processor so the correct
            // SFX layer (Air / Ground / Stationary) is applied per packet.
            if (stream.AmbientNoise != ambientNoise)
            {
                stream.AmbientNoise = ambientNoise;
                stream.RadioEffect.AmbientNoise = ambientNoise;
            }

            if (audioData.IsEmpty) return false;

            float[] floatFrames = new float[audioData.Length];

            // 16-bit PCM little-endian
            for (int i = 0; i < audioData.Length; ++i)
            {
                float pcm16 = audioData.Span[i];
                floatFrames[i] = pcm16 / short.MaxValue;
            }

            // Push into ring buffer
            stream.Buffer.Fill(new Memory<float>(floatFrames));
            return true;
        }
    }

    public async Task StopStream(string streamId)
    {
        await Task.Run(() =>
        {
            lock (_lock)
            {
                StopStreamInternal(streamId);
            }
        });
    }

    private void StopStreamInternal(string streamId)
    {
        if (!_streams.TryGetValue(streamId, out var stream)) return;

        // The DSP callback works on a copy of the stream list,
        // so it can still be in its last callback for this stream.
        if (stream.TalkspurtOpen) LogTalkspurtEnd(stream);

        // Stop file reader if any
        if (!stream.IsPush)
        {
            stream.StopFileReader();
        }

        if (!stream.IsPush && stream.BassMixerHandle != 0)
        {
            Bass.StreamFree(stream.BassMixerHandle);
        }

        if (!stream.IsPush && stream.BassStreamHandle != 0)
        {
            Bass.StreamFree(stream.BassStreamHandle);
        }

        _streams.Remove(streamId);
    }

    public void UpdateStreamParams(string streamId, AudioParams newParams)
    {
        lock (_lock)
        {
            if (!_streams.TryGetValue(streamId, out var stream)) return;
            stream.CurrentParams = newParams;
        }
    }

    public void Initialize()
    {
        // Always start master stream during initialization
        // This eliminates race conditions when adding streams later
        // The stream will just output silence until streams are added
        //
        // It then runs until StopAll, even with nothing tuned. Nothing that tunes a slot
        // or adds a stream starts it again, so an idle stop would leave us silent.
        StartMasterStream();
        _isInitialized = true;
    }

    /// <summary>
    /// Restart the master stream if it is not running. No-op if already playing.
    /// Guards against edge cases where the stream was stopped (e.g. a device switch
    /// failed to restore it) and the same RadioPlayback instance is reused on reconnect.
    /// </summary>
    public void EnsureMasterStreamRunning()
    {
        if (_isInitialized && _masterStream == 0)
        {
            _logger.LogWarning("Master stream not running — restarting");
            StartMasterStream();
        }
    }

    // Create the own-voice renderer if no capture sink owns one yet. Call under _lock.
    private void EnsureCaptureRenderer()
    {
        if (_ownVoiceRenderer != null) return;
        _ownVoiceRenderer = new OwnVoiceRadioRenderer(SampleRate,
            _loggerFactory.CreateLogger<OwnVoiceRadioRenderer>())
        {
            AmbientNoise = OwnVoiceAmbient
        };
        _recordOwnVoiceBuffer.Clear();
    }

    // Drop the renderer once no capture sink is active anymore. Call under _lock.
    private void ClearCaptureRendererIfIdle()
    {
        if (Capturing) return;
        _ownVoiceRenderer = null;
        _recordOwnVoiceBuffer.Clear();
    }

    /// <summary>
    /// Start recording the session to a combined stereo Ogg Opus file at <paramref name="filePath"/>.
    /// Captures incoming audio (as heard, post-FX, with pan) plus our own voice with the radio tone
    /// (see <see cref="OwnVoiceRadioRenderer"/>), panned centre. No-op if already recording. Encoding runs on the
    /// recorder's own thread.
    /// </summary>
    public void StartRecording(string filePath)
    {
        lock (_lock)
        {
            if (_recording) return;

            try
            {
                _recorder = new OggOpusRecorder(filePath, _logger);
            }
            catch (Exception ex)
            {
                _recorder = null;
                RaiseUserFacingError($"Recording: failed to start Opus encoder: {ex.Message}");
                return;
            }

            EnsureCaptureRenderer();
            _recording = true;
            _logger.LogInformation("Recording started: {Path}", filePath);
        }
    }

    /// <summary>Stop and finalize the session recording. No-op if not recording.</summary>
    public void StopRecording()
    {
        OggOpusRecorder? recorder;
        lock (_lock)
        {
            if (!_recording) return;
            _recording = false;
            recorder = _recorder;
            _recorder = null;
            ClearCaptureRendererIfIdle();
        }

        // Dispose outside the lock — it drains the queue and joins the encode thread.
        recorder?.Dispose();
        _logger.LogInformation("Recording stopped");
    }

    /// <summary>
    /// Start streaming the combined capture mix to a separate playback device (BASS device index
    /// <paramref name="deviceIndex"/>), e.g. a virtual audio cable. No-op if already monitoring.
    /// The monitor device runs on its own clock, independent of the master output device, so a
    /// generous push-stream buffer is used to absorb drift.
    /// </summary>
    public void StartMonitor(int deviceIndex)
    {
        lock (_lock)
        {
            if (_monitoring) return;

            int stream = 0;
            try
            {
                var info = Bass.GetDeviceInfo(deviceIndex);
                if (!info.IsInitialized &&
                    !Bass.Init(deviceIndex, SampleRate, DeviceInitFlags.Default, IntPtr.Zero))
                {
                    RaiseUserFacingError($"Monitor: failed to initialize device {deviceIndex}: {Bass.LastError}");
                    return;
                }

                Bass.CurrentDevice = deviceIndex;

                // Generous buffer to absorb clock drift vs the master device. Restore afterwards
                // so other stream creation keeps the low-latency setting.
                int prevBuf = Bass.GetConfig(Configuration.PlaybackBufferLength);
                Bass.Configure(Configuration.PlaybackBufferLength, 200);
                stream = Bass.CreateStream(SampleRate, 2, BassFlags.Float, StreamProcedureType.Push);
                Bass.Configure(Configuration.PlaybackBufferLength, prevBuf);

                if (stream == 0)
                {
                    RaiseUserFacingError($"Monitor: failed to create stream on device {deviceIndex}: {Bass.LastError}");
                    return;
                }

                Bass.ChannelPlay(stream);
            }
            finally
            {
                // Keep the master device current for the rest of the pipeline on this thread.
                if (_currentDeviceIndex >= 0) Bass.CurrentDevice = _currentDeviceIndex;
            }

            _monitorStream = stream;
            EnsureCaptureRenderer();
            _monitoring = true;
            _logger.LogInformation("Monitor stream started on device {Device}", deviceIndex);
        }
    }

    /// <summary>Stop streaming the capture mix to the monitor device. No-op if not monitoring.</summary>
    public void StopMonitor()
    {
        int stream;
        lock (_lock)
        {
            if (!_monitoring) return;
            _monitoring = false;
            stream = _monitorStream;
            _monitorStream = 0;
            ClearCaptureRendererIfIdle();
        }

        if (stream != 0)
        {
            Bass.ChannelStop(stream);
            Bass.StreamFree(stream);
        }
        _logger.LogInformation("Monitor stream stopped");
    }

    public void TuneFrequency(int frequencyKHz, Guid slotId)
    {
        lock (_lock)
        {
            var key = (frequencyKHz, slotId);
            if (!_slots.TryGetValue(key, out var slot))
            {
                slot = new RadioConfig { SlotId = slotId };
                _slots[key] = slot;
            }

            if (slot.NoiseGenerator == null)
            {
                slot.NoiseGenerator = new BackgroundNoiseGenerator(SampleRate, frequencyKHz, slot.NoiseFigureDb);
                _logger.LogInformation("TuneFrequency {Frequency:F3} MHz, NF {NoiseFigureDb:F1} dB",
                    frequencyKHz / 1000.0, slot.NoiseFigureDb);
            }

            slot.IsTuned = true;
        }
    }

    public void UntuneFrequency(int frequencyKHz, Guid slotId)
    {
        lock (_lock)
        {
            var key = (frequencyKHz, slotId);
            if (_slots.TryGetValue(key, out var slot))
                slot.IsTuned = false;
        }
    }

    public void SetSquelchLevel(int frequencyKHz, Guid slotId, float squelchLevel)
    {
        lock (_lock)
        {
            var key = (frequencyKHz, slotId);
            if (!_slots.TryGetValue(key, out var slot))
            {
                slot = new RadioConfig { SlotId = slotId };
                _slots[key] = slot;
            }
            slot.SquelchLevel = squelchLevel;
        }
    }

    public void SetNoiseFigure(int frequencyKHz, Guid slotId, double noiseFigureDb)
    {
        lock (_lock)
        {
            var key = (frequencyKHz, slotId);
            if (!_slots.TryGetValue(key, out var slot))
            {
                slot = new RadioConfig { SlotId = slotId };
                _slots[key] = slot;
            }

            if (slot.NoiseFigureDb == noiseFigureDb) return;
            slot.NoiseFigureDb = noiseFigureDb;

            // The DSP thread reads the generator without the lock, so replace it in one
            // reference write instead of changing the one that it uses.
            if (slot.NoiseGenerator != null)
                slot.NoiseGenerator = new BackgroundNoiseGenerator(SampleRate, frequencyKHz, noiseFigureDb);
        }
    }

    public void SetFrequencyVolume(int frequencyKHz, Guid slotId, float volume)
    {
        lock (_lock)
        {
            var key = (frequencyKHz, slotId);
            if (!_slots.TryGetValue(key, out var slot))
            {
                slot = new RadioConfig { SlotId = slotId };
                _slots[key] = slot;
            }
            slot.Volume = volume;
        }
    }

    public void SetFrequencyPan(int frequencyKHz, Guid slotId, int pan)
    {
        lock (_lock)
        {
            var key = (frequencyKHz, slotId);
            if (!_slots.TryGetValue(key, out var slot))
            {
                slot = new RadioConfig { SlotId = slotId };
                _slots[key] = slot;
            }
            slot.Pan = Math.Clamp(pan, -100, 100);
        }
    }

    // Replaces the whole set in one step, so the DSP never snapshots it half-updated.
    public void SetTransmittingFrequencies(IReadOnlySet<int> frequencies)
    {
        lock (_lock)
        {
            _transmittingFrequencies.Clear();
            _transmittingFrequencies.UnionWith(frequencies);

            // Log changes
            _logger.LogDebug(_transmittingFrequencies.Count > 0
                    ? "Now blocking: {Frequencies}"
                    : "Not blocking any frequencies",
                string.Join(", ", _transmittingFrequencies.Select(f => $"{f / 1000.0:F3} MHz")));
        }
    }

    public void ClearTransmittingFrequencies()
    {
        lock (_lock)
        {
            _transmittingFrequencies.Clear();
        }
    }

    private void StartMasterStream()
    {
        StreamProcedure streamProc = (_, buffer, length, _) =>
        {
            if (buffer != IntPtr.Zero)
            {
                unsafe
                {
                    float* ptr = (float*)buffer;
                    int samples = length / sizeof(float);
                    for (int i = 0; i < samples; i++) ptr[i] = 0f;
                }
            }

            return length;
        };

        _masterStream = Bass.CreateStream(SampleRate, 2, BassFlags.Float, streamProc, IntPtr.Zero);
        if (_masterStream == 0) throw new Exception($"BASS error creating master stream: {Bass.LastError}");
        SetupDSPAndPlay();
    }

    private void StopMasterStream(string reason)
    {
        int streamToStop = 0;
        int dspHandleToRemove = 0;
        DSPProcedure? procToRemove = null;

        // Capture what we need to do while holding the lock
        lock (_lock)
        {
            streamToStop = _masterStream;
            dspHandleToRemove = _masterDspProcHandle;
            procToRemove = _dspProc;

            // Clear state immediately so other threads know we're stopping
            _masterStream = 0;
            _dspProc = null;
            _masterDspProcHandle = 0;
        }


        if (streamToStop != 0)
        {
            if (procToRemove != null)
            {
                Bass.ChannelRemoveDSP(streamToStop, dspHandleToRemove);
            }

            Bass.ChannelStop(streamToStop);
            Bass.StreamFree(streamToStop);

            _logger.LogInformation("Master stream stopped ({Reason})", reason);
        }
    }

    private void SetupDSPAndPlay()
    {
        var outputLimiter = new PeakLimiter(SampleRate, channels: 2);

        // This callback is fired continuously - to avoid stutters,
        // we need to provide length bytes of stereo audio samples.
        _dspProc = (_, _, bufferPtr, length, _) =>
        {
            int stereoOutputSamples = length / sizeof(float);
            int samples = stereoOutputSamples / 2;

            // Ensure buffers are large enough
            if (samples > _dspScratch.Length)
            {
                lock (_lock)
                {
                    _dspScratch = new float[samples];
                    _stereoBuffer = new float[stereoOutputSamples];
                    _mixIQ = new IQ<float>[samples];
                }
            }

            // Snapshot current streams and slots
            List<RadioStream> streams;
            Dictionary<int, List<RadioConfig>> tunedSlotsByFreq;
            // What should we mute because we're talking on it?
            HashSet<int> transmittingFrequencies;
            // Capture state snapshot (recorder / monitor handle stay valid for this callback).
            bool capturing;
            OggOpusRecorder? recorder;
            int monitorStream;
            OwnVoiceRadioRenderer? ownVoiceRenderer;
            bool ownTransmitting;
            lock (_lock)
            {
                transmittingFrequencies = Apply3dEffects ? new(_transmittingFrequencies) : [];
                ownTransmitting = _transmittingFrequencies.Count > 0;
                streams = _streams.Values.ToList();

                capturing = Capturing;
                recorder = _recorder;
                monitorStream = _monitorStream;
                ownVoiceRenderer = _ownVoiceRenderer;

                // Build freq → tuned-slots index from _slots snapshot
                tunedSlotsByFreq = new Dictionary<int, List<RadioConfig>>();
                foreach (var kvp in _slots)
                {
                    if (!kvp.Value.IsTuned) continue;
                    int f = kvp.Key.freq;
                    if (!tunedSlotsByFreq.TryGetValue(f, out var list))
                    {
                        list = new List<RadioConfig>();
                        tunedSlotsByFreq[f] = list;
                    }
                    list.Add(kvp.Value);
                }
            }

            // Group streams by frequency - we're treating each as its own radio,
            // with its own AGC, squelch, etc.
            var streamsByFrequency = new Dictionary<int, List<RadioStream>>();
            foreach (var stream in streams)
            {
                int freq = stream.FrequencyKHz;
                if (!streamsByFrequency.TryGetValue(freq, out var list))
                {
                    list = new List<RadioStream>();
                    streamsByFrequency[freq] = list;
                }

                list.Add(stream);
            }

            // Each stream is its own radio: drain whatever it has this round
            // (up to the full callback length) and mix that in.
            // A stream that underruns just contributes fewer samples - the envelope loop holds
            // its carrier (with zero voice modulation) to avoid introducing clicks from jitter,
            // and a stream with nothing at all this round drops out of the mix.
            // Either way we doesn't throttle every other stream down to the shortest one,
            // which would ratchet their latency up over time.
            Array.Clear(_stereoBuffer, 0, stereoOutputSamples);

            long callbackTicks = Stopwatch.GetTimestamp();

            foreach (var stream in streams)
            {
                int take = Math.Min(samples, stream.Buffer.Available);
                if (take == 0)
                {
                    BeginStreamGap(stream, callbackTicks);
                    stream.Samples = new Memory<float>();
                    // We only learn how long a gap was when audio comes back, so check here
                    // whether this gap has already ended the transmission.
                    if (stream.TalkspurtOpen &&
                        (double)(callbackTicks - stream.GapStartTicks) / Stopwatch.Frequency * 1000 > TalkspurtGapMs)
                    {
                        LogTalkspurtEnd(stream);
                    }
                    continue;
                }

                bool firstAudio = stream.LastAudioTicks == 0;
                double gapSeconds = EndStreamGap(stream, callbackTicks);

                // Smooth the physics over this callback, continuing right where the previous left off.
                var target = stream.CurrentParams;
                // On the start of a new transmission, start with the last physics update.
                if (firstAudio || gapSeconds * 1000 > TalkspurtGapMs)
                {
                    // The check in the empty-buffer branch normally ended the last transmission already.
                    // This catches a gap with no callbacks in it, for example when the device stalled.
                    if (stream.TalkspurtOpen) LogTalkspurtEnd(stream);

                    stream.CarrierSmoother.Reset(target);
                    stream.ReflectionFader.Start(target.ReflectionPhase);
                    stream.TalkspurtStartTicks = callbackTicks;
                    stream.TalkspurtOpen = true;
                }
                stream.CarrierStart = stream.CarrierSmoother.Carrier;
                stream.CarrierSmoother.Step(target, (double)samples / SampleRate);
                stream.CarrierEnd = stream.CarrierSmoother.Carrier;

                if (stream.Scratch.Length < take)
                {
                    stream.Scratch = new float[take];
                }
                int drained = stream.Buffer.DrainTo(stream.Scratch.AsSpan()[..take])!.Value;

                // Apply radio effects
                if (Apply3dEffects)
                {
                    stream.RadioEffect.Process(stream.Scratch, 0, drained, AmbientNoiseVolume);
                }

                stream.Samples = stream.Scratch.AsMemory()[..drained];
            }

            // 2: Process each tuned slot (noise + envelope + AGC + squelch + band-pass + mix).
            //    Each slot is its own radio/receiver, with its own AGC, squelch, filters, and noise.
            foreach (var (freqKhz, tunedSlots) in tunedSlotsByFreq)
            {
                // Skip frequencies we're transmitting on — we mute our own TX.
                if (transmittingFrequencies.Contains(freqKhz))
                {
                    continue;
                }

                // Get pre-grouped streams for this frequency
                // Don't bail early if these are empty;
                // still want to apply squelch sound and other FX.
                var freqStreams = streamsByFrequency.GetValueOrDefault(freqKhz, []);

                // Mix transmitting streams
                if (Apply3dEffects)
                {
                    var transmittingStreams = freqStreams.Where(s => s.Samples.Length > 0).ToList();

                    // TODO: Factor this out into a function.

                    // AM demodulators are envelope detectors
                    // (https://en.wikipedia.org/wiki/Envelope_detector)
                    // They pull out the modulated voice by extracting
                    // the shape (envelope) of the signal.
                    // This has some nice advantages:
                    //
                    // 1. Receivers don't have to perfectly match the channel frequency
                    //    of the transmitter - as long as a TX is in the passband of an RX,
                    //    we can recover the transmitted voice without any frequency errors
                    //    that would make it sound too high or too low.
                    //    (This is especially nice for fast aircraft, since the Doppler effect
                    //    means the frequencies are changing all the time!)
                    //
                    // 2. The electronics for an envelope detector are pretty cheap and simple.
                    //
                    // All is well when a single transmitter is sending on a frequency,
                    // but when *multiple* transmitters send at once, trouble starts.
                    // IRL radios are never tuned to the exact same frequency, since
                    // making two oscillators moving at several million cycles per second
                    // match perfectly is very hard - and so the carrier frequencies
                    // create beats (https://en.wikipedia.org/wiki/Beat_(acoustics)).
                    // Along with people talking over each other,
                    // the receiver hears some nasty effects:
                    //
                    // 1. The receiver hears tones at each of the beat frequencies.
                    //
                    // 2. The beat frequencies ring modulate the weaker voice -
                    //    each frequency f turns into two: f + beat and f - beat.
                    //    (Find some videos of guitar pedals and vocoders that apply
                    //    ring modulation for an example of what this sounds like.)
                    //
                    // 3. The louder voice amplitude-modulates the weaker one.
                    //
                    // 4. Low beat frequencies that fall inside the AGC's passband
                    //    can cause the volume to "pump" up and down.
                    //
                    // Instead of trying to simulate all this, we can calculate the real thing!
                    // For some signal s[n], its envelope is E[n] = sqrt(I[n]^2 + Q[n]^2)
                    // where (I + jQ) is the representation of the signal as a complex number
                    // (see https://en.wikipedia.org/wiki/In-phase_and_quadrature_components).
                    //
                    // If k people are talking on the same channel,
                    // then each will have some signal modulated on a carrier frequency Fc_k
                    // relative to our tune frequency. Then for each k,
                    // I_k = cos(θ_k[n])
                    // Q_k = sin(θ_k[n])
                    // where θ_k[n] = θ_k[n-1] + 2π · Fc_k / F_s
                    //   and F_s is the sample rate.
                    // Our phases θ_k must *integrated* intead of calculated as
                    // θ_k[n] = 2π · Fc_k · n / F_s
                    // since Fc_k may change on the fly (buh dum) due to changing Doppler shift!
                    //
                    // We'll multiply those terms by each AM signal A_k + v_k[n],
                    // where A_k is the received power of the carrier and v_k[n] is the modulated voice.
                    // All together, we get
                    //
                    // I[n] = Σ_k (A_k + v_k[n]) · cos(θ_k[n])
                    // Q[n] = Σ_k (A_k + v_k[n]) · sin(θ_k[n])
                    // E[n] = sqrt(I[n]² + Q[n]²)
                    //
                    // which gives us an envelope between 0 and 2.
                    // Shift that back to [-1, 1] and we have ourselves the envelope.

                    // Sum carriers once for this channel, ahead of the per-slot loop,
                    // since every slot tuned here hears the same transmitters.
                    // This also keeps each stream's phase advancing exactly once per callback.
                    var numStreams = transmittingStreams.Count;
                    Array.Clear(_mixIQ, 0, samples);

                    for (int k = 0; k < numStreams; ++k)
                    {
                        var txStream = transmittingStreams[k];
                        // Read the current audio params.
                        // Note that the physics calculations are swapping this out from under us as we go.
                        // (See UpdatedStreamParams)
                        var txParams = txStream.CurrentParams;

                        // The carrier's level and frequency ramp across the callback from the
                        // smoothed physics, so neither one steps. See CarrierSmoother.
                        var start = txStream.CarrierStart;
                        var end = txStream.CarrierEnd;
                        var amplitudeSlope = (end.Amplitude - start.Amplitude) / samples;

                        // IRL the tune frequency of the _receiver_ is irrelevant so long as
                        // all our transmitters fall within the RX bandwidth around it,
                        // but we need a stable center frequency that all the other carriers
                        // and their phases will be relative to.
                        // (Previously we made everything relative to the first TX carrier,
                        // but that might change from one callback to the next, which won't do
                        // now that we're integrathing phase.)
                        // This is Just Fine since our envelope is unbothered by a rotation
                        // applied to all carriers at once - it's just the magnitude of the phasor.
                        var phaseStepStart = PhaseStep(txParams.RadioFrequencyKHz, freqKhz, start.TuneOffsetPpm);
                        var phaseStepEnd = PhaseStep(txParams.RadioFrequencyKHz, freqKhz, end.TuneOffsetPpm);
                        var phaseStepSlope = (phaseStepEnd - phaseStepStart) / samples;

                        // Even if we're past this stream's available samples
                        // (jitter buffer shenanigans make streams different lengths)
                        // still hold its carrier with no voice modulation.
                        // A mid-callback carrier edge produces as a click,
                        // worst at talkspurt start while the jitter buffer ramps up.
                        // A stream with no samples this round isn't in transmittingStreams,
                        // so a genuine dropout still falls back to noise within a callback.
                        var txSamples = txStream.Samples.Span;

                        // The two-ray fading from the reflection off water. This loop runs once per
                        // transmitter per callback, so the fader advances once per callback.
                        var fader = txStream.ReflectionFader;
                        fader.BeginCallback(start, end, samples);

                        var theta = txStream.CarrierPhase;
                        for (int n = 0; n < samples; ++n)
                        {
                            var samp = n < txSamples.Length ? txSamples[n] : 0f;
                            // n + 1 here and for the phase step, so the last sample lands on
                            // CarrierEnd, which is where the next callback starts.
                            var carrier = start.Amplitude + amplitudeSlope * (n + 1);
                            var amplitude = carrier * fader.Next(carrier) * (1 + samp * ModIndex);

                            // Sum IQ components _before_ taking the length of the vector,
                            // as that's a nonlinear operation.
                            _mixIQ[n].I += (float)(amplitude * Math.Cos(theta));
                            _mixIQ[n].Q += (float)(amplitude * Math.Sin(theta));

                            // Integrate the phase instead of evaluating it as
                            // θ_k[n] = 2π · Fc_k · n / F_s,
                            // so a carrier that changes frequency doesn't give us audible phase jumps.
                            // Previously we would teleport the phase every physics update if Doppler changed.
                            theta += phaseStepStart + phaseStepSlope * (n + 1);
                            if (theta >= TwoPi) theta -= TwoPi;
                            else if (theta < 0) theta += TwoPi;
                        }

                        txStream.CarrierPhase = theta;
                    }

                    // Run the full effects chain per slot — each slot is its own receiver
                    // with its own noise, AGC, squelch, and band-pass filters.
                    foreach (var slot in tunedSlots)
                    {
                        var (squelchOpenPower, squelchClosePower) = slot.SquelchPowers();

                        // Noise is always there!
                        // The question is just "how loud compared to the signal?"
                        // (What's the SNR?)
                        // I and Q have to stay independent - if they're correlated at all,
                        // the detected noise power depends on where the carriers sit in
                        // phase, and that phase rotates with Doppler. See
                        // BackgroundNoiseGenerator, which is built around exactly that.
                        // With no transmitters _mixIQ is zeroed, so this is also the
                        // noise-only case: the AGC just decays back to unity.
                        var noiseGen = slot.NoiseGenerator;

                        // Calculate E[n] for each sample n.
                        for (int n = 0; n < samples; ++n)
                        {
                            // Start with our noise, then add the carriers summed above.
                            float ni = 0f, nq = 0f;
                            noiseGen?.Next(out ni, out nq);
                            float i = ni + _mixIQ[n].I;
                            float q = nq + _mixIQ[n].Q;

                            // Take the envelope.
                            _dspScratch[n] = MathF.Sqrt(i * i + q * q);

                            // Update the AGC, which sets the playback level...
                            slot.Agc.Apply(_dspScratch[n]);

                            // ...and the squelch detectors, which decide whether we hear
                            // anything at all. Both follow mean power over a longer
                            // window, so a noise impulse gets ignored.
                            //
                            // NB: Handle squelch per sample, before the band-pass smooths the edges!
                            // We don't want to gate the whole buffer (or not!) based on a single value.
                            if (slot.StepSquelch(_dspScratch[n] * _dspScratch[n],
                                    squelchOpenPower, squelchClosePower))
                            {
                                _dspScratch[n] = _dspScratch[n] / slot.Agc.D1;
                            }
                            else
                            {
                                _dspScratch[n] = 0;
                            }
                        }

                        for (int n = 0; n < samples; ++n)
                        {
                            // Bandpass the signal, which removes the DC component and centers us around 0
                            _dspScratch[n] = slot.LowPass.Process(
                                slot.HighPass.Process(_dspScratch[n]));
                        }

                        // Catch a NaN or infinity before it reaches the shared mix, where it would take out
                        // every radio. Silence this slot for this callback and start its receiver over.
                        // ResetReceiver also closes the gate, so a NaN can't leave it latched open.
                        if (!slot.IsFinite(_dspScratch.AsSpan(0, samples)))
                        {
                            if (!slot.WasNonFinite)
                                LogNonFiniteSlot(freqKhz, slot, _dspScratch.AsSpan(0, samples), transmittingStreams);
                            slot.WasNonFinite = true;
                            slot.ResetReceiver();
                            Array.Clear(_dspScratch, 0, samples);
                        }
                        else
                        {
                            slot.WasNonFinite = false;
                        }

                        if (slot.SquelchOpen != slot.WasSquelchOpen)
                        {
#if DEBUG
                            // The detector is mean power against a unit-power noise floor,
                            // so this is an honest C/N in dB — unlike the AGC gain it replaced,
                            // which this line had been printing with a dB suffix.
                            _logger.LogDebug(
                                "SQUELCH {State} (Freq: {Frequency}, Carrier SNR={CarrierToNoise:F1}dB)",
                                slot.SquelchOpen ? "OPEN" : "CLOSED", freqKhz,
                                10.0 * Math.Log10(Math.Max(slot.SquelchDetector.D1, 1e-12f)));
#endif
                            slot.WasSquelchOpen = slot.SquelchOpen;
                        }

                        // Mix this slot's mono signal into the stereo output with its pan and volume.
                        float mv = MasterVolume;
                        float panAngle  = (slot.Pan + 100) / 200f * MathF.PI / 2f;
                        float leftGain  = mv * slot.Volume * MathF.Cos(panAngle);
                        float rightGain = mv * slot.Volume * MathF.Sin(panAngle);
                        for (int frame = 0; frame < samples; frame++)
                        {
                            int leftIdx = frame * 2;
                            _stereoBuffer[leftIdx]     += leftGain  * _dspScratch[frame];
                            _stereoBuffer[leftIdx + 1] += rightGain * _dspScratch[frame];
                        }
                    }
                }
                // Straight mix when we're not applying any FX
                else
                {
                    // The straight mix is identical for every slot on this frequency,
                    // so build it once into _dspScratch.
                    // A plain sum: the output limiter keeps it under full scale.
                    Array.Clear(_dspScratch, 0, samples);
                    foreach (var t in freqStreams)
                    {
                        for (int i = 0; i < t.Samples.Length; ++i)
                        {
                            _dspScratch[i] += t.Samples.Span[i];
                        }
                    }

                    // No squelch in non-FX mode (matches original behavior).
                    // Fan out the dry mix to each slot with its pan and volume.
                    foreach (var slot in tunedSlots)
                    {
                        // Drop the detectors back down so there's not sudden jumps when we
                        // turn FX back on.
                        slot.Agc.D1 = 1;
                        slot.SquelchDetector.D1 = 1;
                        slot.SquelchReleaseDetector.D1 = 1;
                        slot.SquelchOpen = false;

                        float mv = MasterVolume;
                        float panAngle  = (slot.Pan + 100) / 200f * MathF.PI / 2f;
                        float leftGain  = mv * slot.Volume * MathF.Cos(panAngle);
                        float rightGain = mv * slot.Volume * MathF.Sin(panAngle);
                        for (int frame = 0; frame < samples; frame++)
                        {
                            int leftIdx = frame * 2;
                            _stereoBuffer[leftIdx]     += leftGain  * _dspScratch[frame];
                            _stereoBuffer[leftIdx + 1] += rightGain * _dspScratch[frame];
                        }
                    }
                }
            }

            // Capture for the session recording/monitor BEFORE sidetone is mixed in, so the
            // incoming side is "as heard" minus our own raw mic loopback. Our own voice
            // is added back rendered through the radio FX (CaptureRecordingFrame).
            if (capturing && !_wasCapturing)
            {
                _captureLimiter.Reset();
                _ownVoiceGate = OwnVoiceSfxBetweenTransmissions || ownTransmitting ? 1f : 0f;
            }
            _wasCapturing = capturing;
            if (capturing)
                CaptureRecordingFrame(samples, recorder, monitorStream, ownVoiceRenderer, ownTransmitting);

            // Several radios at once and high volume settings can add up past full scale.
            // Clipping there would make loud, broadband pops, far outside our 300-3000 Hz passband.
            // Sidetone goes in after the limiter, so it doesn't get the limiter's 2 ms delay.
            outputLimiter.Process(_stereoBuffer.AsSpan(0, stereoOutputSamples));

            // Sidetone: mix own voice (mono) into stereo output
            // No AGC/ALC
            if (SidetoneEnabled)
            {
                int sidetoneAvail = _sidetoneBuffer.Available;
                if (sidetoneAvail > 0)
                {
                    int sidetoneFrames = Math.Min(sidetoneAvail, samples);
                    if (_sidetoneScratch.Length < sidetoneFrames)
                        _sidetoneScratch = new float[sidetoneFrames];
                    int drained = _sidetoneBuffer.Read(_sidetoneScratch.AsSpan()[..sidetoneFrames]);
                    float vol = SidetoneVolume;
                    for (int i = 0; i < drained; ++i)
                    {
                        float s = _sidetoneScratch[i] * vol;
                        _stereoBuffer[i * 2]     += s;
                        _stereoBuffer[i * 2 + 1] += s;
                    }
                }
            }

            // Sidetone can't clip alone (the mic audio is within full scale, and its volume is at most 1),
            // but it can add to loud receive audio. A clamp touches only the samples that overflow,
            // and adds no delay.
            foreach (ref float s in _stereoBuffer.AsSpan(0, stereoOutputSamples))
                s = Math.Clamp(s, -1f, 1f);

            Marshal.Copy(_stereoBuffer, 0, bufferPtr, stereoOutputSamples);
        };

        _masterDspProcHandle = Bass.ChannelSetDSP(_masterStream, _dspProc, IntPtr.Zero);
        if (_masterDspProcHandle == 0)
            throw new Exception($"BASS error attaching DSP proc to master stream: {Bass.LastError}. All playback would be silent.");

        // Ensure device output is running. On a device that was disconnected and reconnected,
        // BASS keeps IsInitialized = true but stops the output (BASS_ERROR_START on ChannelPlay).
        // Bass.Start() is idempotent — no-op if output is already running.
        if (!Bass.Start())
            _logger.LogWarning(
                "Bass.Start() on device {Device} returned false: {Error}. ChannelPlay may fail.",
                Bass.CurrentDevice, Bass.LastError);

        if (!Bass.ChannelPlay(_masterStream))
            throw new Exception($"BASS error starting master stream playback: {Bass.LastError}");
    }


    /// <summary>
    /// This stream had no samples this callback, so its carrier drops. Start timing
    /// the gap. A stream that has never delivered audio isn't in a gap - it is idle.
    /// </summary>
    private static void BeginStreamGap(RadioStream stream, long now)
    {
        if (stream.LastAudioTicks != 0 && stream.GapStartTicks == 0)
            stream.GapStartTicks = now;
    }

    /// <summary>
    /// This stream has samples again, so close out any gap we were timing.
    /// A gap shorter than one Opus frame means whatever fills this stream kept going
    /// and we drained ahead of it, so the carrier dropped with audio still to come.
    /// Warn about that. A longer gap means the producer itself stopped, which is how a
    /// transmission ends, so say nothing.
    /// </summary>
    /// <returns>How long the gap lasted in seconds, or 0 if there was none.</returns>
    private double EndStreamGap(RadioStream stream, long now)
    {
        double gapSeconds = 0;
        if (stream.GapStartTicks != 0)
        {
            gapSeconds = (double)(now - stream.GapStartTicks) / Stopwatch.Frequency;
            // Everything upstream paces audio one Opus frame at a time, so a shorter gap
            // than that is drift between the producer and the BASS callbacks.
            if (gapSeconds < (double)OpusSamplesPerFrame / SampleRate)
            {
                double sinceLog = (double)(now - stream.LastGapLogTicks) / Stopwatch.Frequency;
                if (stream.LastGapLogTicks == 0 || sinceLog >= StreamGapLogIntervalSeconds)
                {
                    stream.LastGapLogTicks = now;
                    LogStreamGap(stream, gapSeconds);
                }
            }

            stream.GapStartTicks = 0;
        }

        stream.LastAudioTicks = now;
        return gapSeconds;
    }

    /// <summary>
    /// How far a carrier's phase moves in one sample, relative to the channel frequency.
    /// </summary>
    private static double PhaseStep(int txKhz, int channelKhz, double tuneOffsetPpm)
    {
        var offsetHz = (txKhz - channelKhz) * 1e3 + txKhz * 1e3 * tuneOffsetPpm * 1e-6;
        return (TwoPi * offsetHz / SampleRate) % TwoPi;
    }

    /// <summary>
    /// A stream ran dry mid-transmission. Called on the DSP thread, so this takes a
    /// snapshot and logs it from the thread pool.
    /// </summary>
    private void LogStreamGap(RadioStream stream, double gapSeconds)
    {
        var streamId = stream.StreamId;
        int freqKhz = stream.FrequencyKHz;

        LogOffDspThread(logger => logger.LogWarning(
            "Stream {StreamId} on {Frequency:F3} MHz had no samples for {GapMs:F1} ms",
            streamId, freqKhz / 1000.0, gapSeconds * 1000));
    }

    /// <summary>
    /// Record deepest two-ray fades and lowest C/N for the transmission.
    /// </summary>
    private void LogTalkspurtEnd(RadioStream stream)
    {
        stream.TalkspurtOpen = false;
        var fader = stream.ReflectionFader;
        if (double.IsPositiveInfinity(fader.MinCarrier)) return;

        var streamId = stream.StreamId;
        double durationSeconds = (double)(stream.LastAudioTicks - stream.TalkspurtStartTicks) / Stopwatch.Frequency;
        bool hadReflection = fader.HadReflection;
        double waterLossDb = 20 * Math.Log10(fader.MinGain);
        double minSnrDb = 20 * Math.Log10(fader.MinCarrier);

        LogOffDspThread(logger => logger.LogInformation(
            "RX end {StreamId}: {DurationSeconds:F1} s, deepest water loss {WaterLoss}, lowest C/N {MinSnrDb:F1} dB",
            streamId, durationSeconds,
            hadReflection ? waterLossDb.ToString("F1", CultureInfo.InvariantCulture) + " dB" : "none",
            minSnrDb));
    }

    /// <summary>
    /// A slot's detectors or band-pass went NaN or infinite, and are about to be reset.
    /// Called on the DSP thread, so this takes a snapshot and logs it from the thread pool.
    /// </summary>
    private void LogNonFiniteSlot(int freqKhz, RadioConfig slot, ReadOnlySpan<float> output,
        List<RadioStream> transmittingStreams)
    {
        var slotId = slot.SlotId;
        float agc = slot.Agc.D1;
        float squelchDetector = slot.SquelchDetector.D1;
        float lastOutput = output.IsEmpty ? 0f : output[^1];
        // This thread keeps changing the smoother, so format it before the log runs on another thread.
        var transmitters = transmittingStreams
            .Select(s => (s.StreamId, s.CurrentParams, Smoothed: s.CarrierSmoother.ToString()))
            .ToList();

        LogOffDspThread(logger => logger.LogError(
            "Reset receiver on {Frequency:F3} MHz (slot {SlotId}) after it went non-finite: " +
            "AGC {Agc}, squelch detector {SquelchDetector}, last output sample {LastOutput}. " +
            "Transmitters: {Transmitters}",
            freqKhz / 1000.0, slotId, agc, squelchDetector, lastOutput,
            transmitters.Count == 0
                ? "none"
                : string.Join("; ", transmitters.Select(t => $"{t.StreamId}: {t.CurrentParams}, smoothed {t.Smoothed}"))));
    }

    /// <summary>
    /// Log from the thread pool, so the DSP thread never waits on a log sink.
    /// Each call queues work, so keep this to rare events.
    /// </summary>
    private void LogOffDspThread(Action<ILogger> log) =>
        ThreadPool.QueueUserWorkItem(_ => log(_logger));

    /// <summary>
    /// Build one stereo recording frame (incoming as heard, with pan, + own voice with the
    /// radio tone, panned centre) and feed it to the encoder. Runs on
    /// the DSP thread; the encode itself happens on the recorder's own thread.
    /// </summary>
    private void CaptureRecordingFrame(int samples, OggOpusRecorder? recorder, int monitorStream,
        OwnVoiceRadioRenderer? renderer, bool ownTransmitting)
    {
        int stereo = samples * 2;
        if (_recordStereo.Length < stereo) _recordStereo = new float[stereo];

        // Incoming, as heard (pre-sidetone) — pan / volume already applied in the fan-out.
        Array.Copy(_stereoBuffer, _recordStereo, stereo);

        // Own voice, rendered through the radio FX, mixed in centre. The renderer runs EVERY
        // frame (not just when voice is present) so its ambient SFX are continuous.
        if (renderer != null)
        {
            if (_ownVoiceScratch.Length < samples) _ownVoiceScratch = new float[samples];
            int voiceAvail = Math.Min(_recordOwnVoiceBuffer.Available, samples);
            int drained = voiceAvail > 0
                ? _recordOwnVoiceBuffer.Read(_ownVoiceScratch.AsSpan()[..voiceAvail])
                : 0;
            // The rest of the buffer is silence (key released, or the mic is behind).
            for (int i = drained; i < samples; i++) _ownVoiceScratch[i] = 0f;

            renderer.Process(_ownVoiceScratch, samples, OwnVoiceSfxVolume);

            // The renderer still runs every frame when gated, so the SFX stay continuous and
            // there's no restart transient at key-down; the gate just fades its output.
            float gateTarget = OwnVoiceSfxBetweenTransmissions || ownTransmitting ? 1f : 0f;
            float gateStep = 1f / (OwnVoiceGateFadeSeconds * SampleRate);

            // Centre pan: each channel gets cos45° = sin45° ≈ 0.707, scaled by MasterVolume —
            // matches the gain staging a centre-panned, unity-volume incoming stream receives.
            float ownGain = 0.70710678f * MasterVolume;
            float gate = _ownVoiceGate;
            for (int i = 0; i < samples; i++)
            {
                if (gate < gateTarget) gate = MathF.Min(gate + gateStep, gateTarget);
                else if (gate > gateTarget) gate = MathF.Max(gate - gateStep, gateTarget);
                float s = ownGain * gate * _ownVoiceScratch[i];
                _recordStereo[i * 2] += s;
                _recordStereo[i * 2 + 1] += s;
            }
            _ownVoiceGate = gate;
        }

        // In case multiple RX channels plus our own voice make us clip:
        _captureLimiter.Process(_recordStereo.AsSpan(0, stereo));

        // File sink: queued to the recorder's own encode thread.
        recorder?.Write(_recordStereo.AsSpan(0, stereo));
        // Device sink: push to the monitor output stream (its device pulls at its own rate).
        if (monitorStream != 0)
            Bass.StreamPutData(monitorStream, _recordStereo, stereo * sizeof(float));
    }

    public async Task StopAll()
    {
        _logger.LogInformation("Stopping all streams and cleaning up resources...");

        // Finalize any active capture before tearing down BASS.
        StopRecording();
        StopMonitor();

        // 2. Stop all streams
        List<string> ids;
        lock (_lock)
        {
            ids = _streams.Keys.ToList();
        }

        foreach (var id in ids)
        {
            await StopStream(id);
        }

        // 3. Stop master stream
        StopMasterStream("StopAll");

        // 4. Clear slot configs
        lock (_lock)
        {
            _slots.Clear();
        }

        ClearTransmittingFrequencies();

        // 5. Free BASS device
        try
        {
            var currentDevice = Bass.CurrentDevice;
            if (currentDevice != -1)
            {
                Bass.Free();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error freeing BASS device");
        }
    }

    public List<string> GetActiveStreams()
    {
        lock (_lock) return _streams.Keys.ToList();
    }

    public bool IsStreamActive(string id)
    {
        lock (_lock) return _streams.TryGetValue(id, out _);
    }

    public void ChangeOutputDevice(int newDeviceIndex)
    {
        // Capture previous device index BEFORE stopping — needed for fallback if switch fails.
        // Do NOT use _masterStream != 0 to decide whether to restart: after a failed previous
        // switch, _masterStream may be 0 even though _isInitialized is true and we need a stream.
        int previousDeviceIndex;
        lock (_lock)
        {
            previousDeviceIndex = _currentDeviceIndex;
        }

        _logger.LogInformation(
            "Switching BASS playback device: {Old} → {New}",
            previousDeviceIndex, newDeviceIndex);

        // Stop the current master stream regardless — StopMasterStream is a no-op if none running.
        StopMasterStream("switching output device");

        // Initialize the new device if BASS hasn't seen it yet.
        // NOTE: a device that was disconnected and reconnected still shows IsInitialized = true —
        // BASS does not auto-deinit on disconnect. Its output is stopped, not its init state.
        // Bass.Start() inside SetupDSPAndPlay handles that case.
        var deviceInfo = Bass.GetDeviceInfo(newDeviceIndex);
        if (!deviceInfo.IsInitialized)
        {
            _logger.LogInformation("BASS device {Index} not yet initialized — calling Bass.Init", newDeviceIndex);
            if (!Bass.Init(newDeviceIndex, SampleRate, DeviceInitFlags.Default, IntPtr.Zero))
            {
                RaiseUserFacingError(
                    $"Audio device (index {newDeviceIndex}) failed to initialize: {Bass.LastError}. Restoring previous device.");
                TryRestorePreviousDevice(previousDeviceIndex);
                return;
            }
        }

        Bass.CurrentDevice = newDeviceIndex;

        if (_isInitialized)
        {
            try
            {
                StartMasterStream();
                lock (_lock) { _currentDeviceIndex = newDeviceIndex; }
                _logger.LogInformation("BASS playback started on device {Index}", newDeviceIndex);
            }
            catch (Exception ex)
            {
                // First attempt failed (e.g. reconnected device with stale BASS state).
                // Try force-reinit: free device in BASS and re-initialize from scratch.
                _logger.LogWarning(ex,
                    "First start attempt failed on device {Index} — trying force-reinit (Bass.Free + Bass.Init).",
                    newDeviceIndex);
                try
                {
                    Bass.CurrentDevice = newDeviceIndex;
                    Bass.Free(); // deinit this specific device in BASS
                    if (Bass.Init(newDeviceIndex, SampleRate, DeviceInitFlags.Default, IntPtr.Zero))
                    {
                        Bass.CurrentDevice = newDeviceIndex;
                        StartMasterStream();
                        lock (_lock) { _currentDeviceIndex = newDeviceIndex; }
                        _logger.LogInformation("BASS playback started on device {Index} after force-reinit", newDeviceIndex);
                        return;
                    }
                    _logger.LogError("Force-reinit of BASS device {Index} failed: {Error}", newDeviceIndex, Bass.LastError);
                }
                catch (Exception reinitEx)
                {
                    _logger.LogWarning(reinitEx, "Force-reinit of BASS device {Index} threw", newDeviceIndex);
                }

                RaiseUserFacingError(
                    $"Playback failed to start on audio device (index {newDeviceIndex}). Restoring previous device.");
                TryRestorePreviousDevice(previousDeviceIndex);
            }
        }
    }

    /// <summary>
    /// Attempt to restart the master stream on <paramref name="deviceIndex"/>.
    /// Called on the error path of <see cref="ChangeOutputDevice"/> so audio is not
    /// permanently lost when the target device fails to initialise or play.
    /// </summary>
    private void TryRestorePreviousDevice(int deviceIndex)
    {
        if (deviceIndex < 0 || !_isInitialized)
        {
            RaiseUserFacingError(
                "Audio playback lost — no valid previous device to fall back to. Please select a device in Settings.");
            return;
        }

        _logger.LogWarning("Attempting to restore BASS playback on previous device {Index}", deviceIndex);
        Bass.CurrentDevice = deviceIndex;

        try
        {
            StartMasterStream();
            lock (_lock) { _currentDeviceIndex = deviceIndex; }
            _logger.LogWarning("Restored BASS playback on device {Index}", deviceIndex);
        }
        catch (Exception ex)
        {
            RaiseUserFacingError(
                "Audio playback lost — failed to restore previous output device. Please select a device in Settings.");
            _logger.LogError(ex, "Failed to restore BASS playback on device {Index}", deviceIndex);
        }
    }

    public void Dispose()
    {
        StopAll().Wait(500);
    }

    // Lock-free SPSC ring buffer for sidetone.
    // Producer = BASS recording thread. Consumer = BASS DSP thread.
    // Uses Volatile.Write (store-release) on the write index so the consumer sees
    // all buffer writes before the updated index, and Volatile.Read (load-acquire)
    // so each side observes the other's latest index across CPU cores / ARM reordering.
    private sealed class SidetoneSpscBuffer(int capacity)
    {
        private readonly float[] _buf = new float[NextPow2(capacity)];
        private readonly int _mask = NextPow2(capacity) - 1;
        private int _writeIdx;
        private int _readIdx;

        private static int NextPow2(int n) { int p = 1; while (p < n) p <<= 1; return p; }

        public int Available => Volatile.Read(ref _writeIdx) - Volatile.Read(ref _readIdx);

        // Called only from the recording thread.
        public void Write(ReadOnlySpan<float> src)
        {
            int wp = _writeIdx; // only writer touches _writeIdx — no Volatile.Read needed
            int free = _buf.Length - (wp - Volatile.Read(ref _readIdx));
            int n = Math.Min(src.Length, free);
            for (int i = 0; i < n; i++)
                _buf[(wp + i) & _mask] = src[i];
            Volatile.Write(ref _writeIdx, wp + n); // release: buffer writes visible before index update
        }

        // Called only from the DSP thread.
        public int Read(Span<float> dst)
        {
            int rp = _readIdx; // only reader touches _readIdx
            int n = Math.Min(dst.Length, Volatile.Read(ref _writeIdx) - rp); // acquire
            for (int i = 0; i < n; i++)
                dst[i] = _buf[(rp + i) & _mask];
            Volatile.Write(ref _readIdx, rp + n);
            return n;
        }

        // Safe to call from any thread — single store, worst case DSP sees stale index once.
        public void Clear() => Volatile.Write(ref _readIdx, Volatile.Read(ref _writeIdx));
    }
}

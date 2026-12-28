using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace VoxelForge.Native;

internal readonly record struct AudioEngineDiagnostics(
    int ActiveVoices, int MaximumVoices, int QueuedRequests, long DroppedRequests,
    long OutputCallbacks, long MixedFrames, double AverageCallbackMilliseconds, double MaximumCallbackMilliseconds);

internal enum BlockSoundProfile : byte
{
    Wool,
    Concrete,
    Grass,
    Stone,
    Earth
}

internal sealed class PositionalAudioEngine : IDisposable
{
    private const int SampleRate = 48000;
    private const int MaximumVoices = 24;
    private const int MaximumQueuedEvents = 96;
    private const float MaximumDistance = 80f;
    private readonly MixerProvider _provider;
    private readonly IWavePlayer _output;
    private int _disposed;
    private float _masterVolume = 0.6f;
    private int _pitchVariation;

    public PositionalAudioEngine()
    {
        _provider = new MixerProvider();

        IWavePlayer? output = null;
        Exception? wasapiError = null;
        try
        {
            var wasapi = new WasapiPlayerBuilder()
                .WithSharedMode()
                .WithEventSync()
                .WithLatency(16)
                .WithLowLatency()
                .WithMmcssThreadPriority("Pro Audio")
                .Build();
            output = wasapi;
            output.Init(_provider);
            output.Play();
        }
        catch (Exception ex)
        {
            wasapiError = ex;
            try { output?.Dispose(); } catch { }
            output = null;
        }

        if (output is null)
        {
            WaveOut? fallback = null;
            try
            {
                fallback = new WaveOut
                {
                    BufferMilliseconds = 8,
                    NumberOfBuffers = 3
                };
                fallback.Init(_provider);
                fallback.Play();
                output = fallback;
            }
            catch (Exception fallbackError)
            {
                try { fallback?.Dispose(); } catch { }
                if (wasapiError is not null)
                    throw new AggregateException("No compatible Windows audio output device could be started.",
                        wasapiError, fallbackError);
                throw new InvalidOperationException("No compatible Windows audio output device could be started.",
                    fallbackError);
            }
        }

        _output = output;
    }

    public AudioEngineDiagnostics GetDiagnostics() => _provider.GetDiagnostics();

    public void SetMasterVolume(float volume)
    {
        float value = Math.Clamp(volume, 0f, 1f);
        Volatile.Write(ref _masterVolume, value);
        _provider.SetMasterVolume(value);
    }

    public void Play(BlockSoundProfile profile, bool placing, float distance, float pan)
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _masterVolume) <= 0f ||
            !float.IsFinite(distance) || distance < 0f || distance > MaximumDistance)
            return;

        int variation = Interlocked.Increment(ref _pitchVariation);
        float pitch = 0.97f + (variation % 7) * 0.01f;
        _provider.Enqueue(new SoundRequest((byte)profile, placing, distance,
            Math.Clamp(pan, -1f, 1f), pitch));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _output.Stop(); } catch { }
        try { _output.Dispose(); } catch { }
    }

    private readonly record struct SoundRequest(byte Profile, bool Placing, float Distance, float Pan, float Pitch);

    private struct Voice
    {
        public float[]? Samples;
        public float Position;
        public float Step;
        public float LeftGain;
        public float RightGain;
    }

    private sealed class MixerProvider : IWaveProvider
    {
        private readonly ConcurrentQueue<SoundRequest> _requests = new();
        private readonly float[][] _clips = BuildClips();
        private readonly Voice[] _voices = new Voice[MaximumVoices];
        private int _queuedRequests;
        private int _voiceCursor;
        private int _activeVoiceCount;
        private long _droppedRequests;
        private long _outputCallbacks;
        private long _mixedFrames;
        private long _callbackTicksTotal;
        private long _callbackTicksMaximum;
        private float _masterVolume = 0.6f;
        // Original, generated 8-bit background loop. Pre-rendered once so the audio
        // callback does no allocation or oscillator setup while the game is running.
        private readonly float[] _musicLoop = BuildMusicLoop();
        private int _musicFrame;

        public WaveFormat WaveFormat { get; } = new WaveFormat(SampleRate, 16, 2);

        public void SetMasterVolume(float volume) => Volatile.Write(ref _masterVolume, Math.Clamp(volume, 0f, 1f));

        public AudioEngineDiagnostics GetDiagnostics()
        {
            long callbacks = Interlocked.Read(ref _outputCallbacks);
            long totalTicks = Interlocked.Read(ref _callbackTicksTotal);
            long maximumTicks = Interlocked.Read(ref _callbackTicksMaximum);
            return new AudioEngineDiagnostics(
                Volatile.Read(ref _activeVoiceCount), MaximumVoices, Volatile.Read(ref _queuedRequests),
                Interlocked.Read(ref _droppedRequests), callbacks, Interlocked.Read(ref _mixedFrames),
                callbacks == 0 ? 0 : totalTicks * 1000.0 / Stopwatch.Frequency / callbacks,
                maximumTicks * 1000.0 / Stopwatch.Frequency);
        }

        public void Enqueue(SoundRequest request)
        {
            if (Interlocked.Increment(ref _queuedRequests) > MaximumQueuedEvents)
            {
                Interlocked.Decrement(ref _queuedRequests);
                Interlocked.Increment(ref _droppedRequests);
                return;
            }
            _requests.Enqueue(request);
        }

        public int Read(Span<byte> buffer)
        {
            long callbackStart = Stopwatch.GetTimestamp();
            buffer.Clear();
            Span<short> output = MemoryMarshal.Cast<byte, short>(buffer);
            int frameCount = output.Length / 2;
            DrainRequests();

            float master = Volatile.Read(ref _masterVolume);
            for (int frame = 0; frame < frameCount; frame++)
            {
                float left = 0f;
                float right = 0f;
                for (int voiceIndex = 0; voiceIndex < _voices.Length; voiceIndex++)
                {
                    ref Voice voice = ref _voices[voiceIndex];
                    float[]? samples = voice.Samples;
                    if (samples is null) continue;

                    int sampleIndex = (int)voice.Position;
                    if ((uint)sampleIndex >= (uint)samples.Length)
                    {
                        voice.Samples = null;
                        continue;
                    }

                    float sample = samples[sampleIndex];
                    int nextIndex = sampleIndex + 1;
                    if (nextIndex < samples.Length)
                    {
                        float fraction = voice.Position - sampleIndex;
                        sample += (samples[nextIndex] - sample) * fraction;
                    }

                    left += sample * voice.LeftGain;
                    right += sample * voice.RightGain;
                    voice.Position += voice.Step;
                    if (voice.Position >= samples.Length) voice.Samples = null;
                }

                int musicIndex = _musicFrame * 2;
                left += _musicLoop[musicIndex];
                right += _musicLoop[musicIndex + 1];
                if (++_musicFrame >= _musicLoop.Length / 2) _musicFrame = 0;

                int outputIndex = frame * 2;
                output[outputIndex] = (short)MathF.Round(Math.Clamp(left * master, -1f, 1f) * short.MaxValue);
                output[outputIndex + 1] = (short)MathF.Round(Math.Clamp(right * master, -1f, 1f) * short.MaxValue);
            }

            int activeVoices = 0;
            for (int i = 0; i < _voices.Length; i++)
                if (_voices[i].Samples is not null) activeVoices++;
            Volatile.Write(ref _activeVoiceCount, activeVoices);
            Interlocked.Increment(ref _outputCallbacks);
            Interlocked.Add(ref _mixedFrames, frameCount);
            long callbackTicks = Math.Max(0, Stopwatch.GetTimestamp() - callbackStart);
            Interlocked.Add(ref _callbackTicksTotal, callbackTicks);
            AtomicMax(ref _callbackTicksMaximum, callbackTicks);
            return buffer.Length;
        }

        private static float[] BuildMusicLoop()
        {
            // An original, eight-bar instrumental loop. The arrangement changes every
            // two bars: melody, arpeggio, harmony and percussion enter/leave in sections.
            // Everything is rendered once here; the real-time audio callback only reads it.
            const float tempo = 108f;
            const int bars = 8, stepsPerBar = 8;
            const int stepCount = bars * stepsPerBar; // eighth-note grid
            double stepSeconds = 60.0 / tempo / 2.0;
            double barSeconds = stepSeconds * stepsPerBar;
            int frameCount = (int)Math.Round(stepSeconds * stepCount * SampleRate);
            var samples = new float[frameCount * 2];

            int[] melody =
            [
                72, 0, 76, 79, 84, 79, 76, 0,
                74, 0, 76, 81, 84, 81, 79, 76,
                67, 0, 72, 76, 79, 84, 79, 76,
                74, 0, 76, 79, 83, 81, 79, 0,
                72, 76, 79, 0, 84, 79, 76, 72,
                74, 0, 79, 81, 86, 81, 79, 76,
                67, 72, 76, 79, 84, 0, 81, 79,
                74, 76, 79, 83, 86, 83, 79, 72
            ];
            int[] roots = [48, 45, 41, 43, 48, 45, 41, 43]; // C, Am, F, G
            int[][] chords =
            [
                [60, 64, 67, 71],
                [57, 60, 64, 67],
                [53, 57, 60, 64],
                [55, 59, 62, 65],
                [60, 64, 67, 71],
                [57, 60, 64, 67],
                [53, 57, 60, 64],
                [55, 59, 62, 67]
            ];
            int[] arpOrder = [0, 2, 1, 3, 2, 1, 0, 2];

            static double Frequency(int midi) => 440.0 * Math.Pow(2.0, (midi - 69) / 12.0);
            uint noiseState = 0x6D2B79F5u;

            for (int frame = 0; frame < frameCount; frame++)
            {
                double time = frame / (double)SampleRate;
                int step = Math.Min(stepCount - 1, (int)(time / stepSeconds));
                int bar = step / stepsPerBar;
                int beatStep = step % stepsPerBar;
                float local = (float)(time - step * stepSeconds);
                float barLocal = (float)(time - bar * barSeconds);
                int section = bar / 2;
                float sectionGain = section switch { 0 => 0.82f, 1 => 0.94f, 2 => 1.0f, _ => 1.08f };

                // Soft, sustained chord bed; chord voicings change with the progression.
                int[] chord = chords[bar];
                float padAttack = Math.Clamp(barLocal * 2.4f, 0f, 1f);
                float padPulse = 0.94f + 0.06f * MathF.Sin((float)(time * Math.PI * 0.5));
                float pad = 0f;
                for (int n = 0; n < 3; n++)
                {
                    double frequency = Frequency(chord[n]);
                    pad += MathF.Sin((float)(time * frequency * (2.0 * Math.PI))) * (n == 0 ? 0.010f : 0.007f);
                    pad += MathF.Sin((float)(time * frequency * (4.0 * Math.PI))) * 0.0018f;
                }
                pad *= padAttack * padPulse * sectionGain;

                // A rounded, plucked arpeggio adds movement without dominating the lead.
                int arpNote = chord[arpOrder[beatStep]];
                float arp = 0f;
                if (section >= 1 && !(section == 1 && beatStep is 3 or 7))
                {
                    double arpFrequency = Frequency(arpNote + 12);
                    float arpEnvelope = MathF.Min(1f, local * 75f) * MathF.Exp(-local * 7.5f);
                    double arpPhase = time * arpFrequency * (2.0 * Math.PI);
                    arp = (MathF.Sin((float)arpPhase) * 0.019f +
                        MathF.Sin((float)(arpPhase * 2.01)) * 0.004f) * arpEnvelope;
                }

                // The lead changes motif across the eight bars and leaves deliberate rests.
                int note = melody[step];
                float lead = 0f;
                if (note > 0)
                {
                    double vibrato = 1.0 + Math.Sin(time * 5.1) * 0.0022;
                    double frequency = Frequency(note) * vibrato;
                    double phase = time * frequency * (2.0 * Math.PI);
                    float leadEnvelope = MathF.Min(1f, local * 95f) * MathF.Exp(-local * 3.7f);
                    lead = (MathF.Sin((float)phase) * 0.040f +
                        MathF.Sin((float)(phase * 2.0)) * 0.009f +
                        MathF.Sin((float)(phase * 3.0)) * 0.0025f) * leadEnvelope * sectionGain;
                }

                // A warm bass pulse changes with the chord, with a small octave pickup at phrase ends.
                int bassNote = roots[bar] + ((beatStep == 6 && bar is 3 or 7) ? 12 : 0);
                double bassFrequency = Frequency(bassNote);
                double bassPhase = time * bassFrequency;
                float triangle = 1f - 4f * Math.Abs((float)(bassPhase - Math.Floor(bassPhase + 0.5)));
                float bassLocal = (float)(time % (stepSeconds * 2.0));
                float bass = triangle * 0.052f * MathF.Exp(-bassLocal * 2.2f);

                // Kick and snare form a steady groove; hats and phrase fills vary by section.
                float kick = 0f, snare = 0f, hat = 0f;
                bool kickHit = beatStep is 0 or 4 || (bar is 3 or 7 && beatStep == 7);
                if (kickHit)
                {
                    float envelope = MathF.Exp(-local * 22f);
                    float sweep = 82f - 35f * Math.Clamp(local / 0.16f, 0f, 1f);
                    kick = MathF.Sin((float)(2.0 * Math.PI * sweep * local)) * envelope * 0.060f;
                }
                bool snareHit = beatStep is 2 or 6 || (bar is 3 or 7 && beatStep == 7);
                noiseState = noiseState * 1664525u + 1013904223u;
                float noise = ((noiseState >> 8) / 16777215f) * 2f - 1f;
                if (snareHit)
                {
                    float envelope = MathF.Exp(-local * 17f);
                    snare = (noise * 0.026f +
                        MathF.Sin((float)(2.0 * Math.PI * 185f * local)) * 0.018f) * envelope;
                }
                bool hatHit = section >= 1 || (beatStep % 2 == 0);
                if (hatHit && !(section == 1 && beatStep == 5) && !(section == 3 && beatStep == 3))
                {
                    float hatEnvelope = MathF.Exp(-local * (beatStep % 2 == 0 ? 34f : 48f));
                    hat = noise * (beatStep % 2 == 0 ? 0.008f : 0.0045f) * hatEnvelope;
                }

                // A brief tom-like fill at the end of the final phrase.
                float fill = 0f;
                if (bar == 7 && beatStep >= 4)
                {
                    float fillEnvelope = MathF.Exp(-local * 13f);
                    float fillFrequency = beatStep % 2 == 0 ? 125f : 165f;
                    fill = MathF.Sin((float)(2.0 * Math.PI * fillFrequency * local)) * fillEnvelope * 0.012f;
                }

                float mix = pad + arp + lead + bass + kick + snare + hat + fill;
                // Slight stereo movement separates the layers while keeping the mix mono-safe.
                float left = mix - arp * 0.10f + pad * 0.05f;
                float right = mix + arp * 0.10f - pad * 0.05f;
                float endFade = Math.Clamp((frameCount - frame) / (SampleRate * 0.08f), 0f, 1f);
                samples[frame * 2] = left * endFade * 0.92f;
                samples[frame * 2 + 1] = right * endFade * 0.92f;
            }

            return samples;
        }

        private static void AtomicMax(ref long location, long value)
        {
            long current = Volatile.Read(ref location);
            while (value > current)
            {
                long observed = Interlocked.CompareExchange(ref location, value, current);
                if (observed == current) return;
                current = observed;
            }
        }

        private void DrainRequests()
        {
            while (_requests.TryDequeue(out SoundRequest request))
            {
                Interlocked.Decrement(ref _queuedRequests);
                int profile = Math.Clamp((int)request.Profile, 0, _clips.Length / 2 - 1);
                float[] samples = _clips[profile * 2 + (request.Placing ? 0 : 1)];
                int voiceIndex = FindVoiceSlot();
                float attenuation = 1f / MathF.Pow(1f + request.Distance * 0.045f, 2f);
                float gain = attenuation * 0.62f;
                float leftPan = MathF.Sqrt((1f - request.Pan) * 0.5f);
                float rightPan = MathF.Sqrt((1f + request.Pan) * 0.5f);
                _voices[voiceIndex] = new Voice
                {
                    Samples = samples,
                    Position = 0f,
                    Step = request.Pitch,
                    LeftGain = gain * leftPan,
                    RightGain = gain * rightPan
                };
            }
        }

        private int FindVoiceSlot()
        {
            for (int offset = 0; offset < _voices.Length; offset++)
            {
                int index = (_voiceCursor + offset) % _voices.Length;
                if (_voices[index].Samples is null)
                {
                    _voiceCursor = (index + 1) % _voices.Length;
                    return index;
                }
            }

            int replacement = _voiceCursor;
            float shortestRemaining = float.MaxValue;
            for (int i = 0; i < _voices.Length; i++)
            {
                ref Voice voice = ref _voices[i];
                float[]? samples = voice.Samples;
                float remaining = samples is null ? 0f : samples.Length - voice.Position;
                if (remaining < shortestRemaining)
                {
                    shortestRemaining = remaining;
                    replacement = i;
                }
            }
            _voiceCursor = (replacement + 1) % _voices.Length;
            return replacement;
        }

        private static float[][] BuildClips()
        {
            var clips = new float[Enum.GetValues<BlockSoundProfile>().Length * 2][];
            foreach (BlockSoundProfile profile in Enum.GetValues<BlockSoundProfile>())
            {
                clips[(int)profile * 2] = CreateClip(profile, placing: true);
                clips[(int)profile * 2 + 1] = CreateClip(profile, placing: false);
            }
            return clips;
        }

        private static float[] CreateClip(BlockSoundProfile profile, bool placing)
        {
            int sampleCount = (int)(SampleRate * (placing ? 0.105f : 0.205f));
            float frequency = profile switch
            {
                BlockSoundProfile.Wool => 310f,
                BlockSoundProfile.Concrete => 145f,
                BlockSoundProfile.Grass => 115f,
                BlockSoundProfile.Stone => 205f,
                _ => 175f
            } * (placing ? 1.16f : 0.84f);
            float noiseMix = profile switch
            {
                BlockSoundProfile.Wool => 0.10f,
                BlockSoundProfile.Concrete => 0.28f,
                BlockSoundProfile.Grass => 0.34f,
                BlockSoundProfile.Stone => 0.23f,
                _ => 0.31f
            } + (placing ? 0f : 0.09f);
            float amplitude = placing ? 0.55f : 0.68f;
            var samples = new float[sampleCount];
            uint seed = profile switch
            {
                BlockSoundProfile.Wool => 0x1A2B3C4Du,
                BlockSoundProfile.Concrete => 0x2B3C4D5Eu,
                BlockSoundProfile.Grass => 0x4D5E6F70u,
                BlockSoundProfile.Stone => 0x3C4D5E6Fu,
                _ => 0x5E6F7081u
            } ^ (placing ? 17u : 53u);

            for (int i = 0; i < samples.Length; i++)
            {
                float progress = i / (float)samples.Length;
                float time = i / (float)SampleRate;
                float envelope = placing
                    ? MathF.Exp(-progress * 7.2f)
                    : MathF.Pow(1f - progress, 1.55f) * MathF.Exp(-progress * 1.1f);
                float attack = MathF.Min(1f, (i + 1f) / (placing ? 72f : 120f));
                float sweep = placing ? 1f - 0.14f * progress : 1f + 0.20f * progress;
                float phase = 2f * MathF.PI * frequency * sweep * time;
                float tone = MathF.Sin(phase) * 0.69f + MathF.Sin(phase * 1.51f) * 0.19f;
                seed = seed * 1664525u + 1013904223u;
                float noise = ((seed >> 8) / 16777215f) * 2f - 1f;
                float transient = MathF.Exp(-progress * 65f) * noise * (placing ? 0.12f : 0.18f);
                float mixed = tone * (1f - noiseMix) + noise * noiseMix + transient;
                samples[i] = mixed * envelope * attack * amplitude;
            }

            return samples;
        }
    }
}

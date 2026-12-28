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
    Earth,
    Wood,
    Glass,
    Metal,
    Snow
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
        // Decode all effects while this engine is created on the worker thread.
        _ = SoundBank.ClipCount;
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
        if (Volatile.Read(ref _disposed) != 0 ||
            !float.IsFinite(distance) || distance < 0f || distance > MaximumDistance ||
            Volatile.Read(ref _masterVolume) <= 0f)
            return;

        int variation = Interlocked.Increment(ref _pitchVariation);
        // One clip per action; the material moves it in steps of the score's key (C major).
        int semitones = profile switch
        {
            BlockSoundProfile.Wool => -5,
            BlockSoundProfile.Snow => -3,
            BlockSoundProfile.Grass or BlockSoundProfile.Concrete => 2,
            BlockSoundProfile.Stone or BlockSoundProfile.Metal => 4,
            BlockSoundProfile.Glass => 7,
            _ => 0
        };
        float material = MathF.Pow(2f, semitones / 12f);
        float attenuation = 1f / MathF.Pow(1f + distance * 0.045f, 2f);
        Enqueue(placing ? "place" : "break", attenuation * 0.62f, Math.Clamp(pan, -1f, 1f),
            material * (0.995f + ((uint)variation % 3) * 0.005f));
    }

    public void SetMovementSpeed(double blocksPerSecond) =>
        _provider.Music.SetMovementSpeed(blocksPerSecond);

    public void AddBuildActivity(int changedBlocks, bool placing) =>
        _provider.Music.AddBuildActivity(changedBlocks, placing);

    public void PlayUi(string name, float gain = 0.6f)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _provider.Music.OnUiSound(name);
        if (name == "ui_hover") return;
        Enqueue(name == "ui_hotbar_scroll" ? "ui_scroll" : "ui_click", gain, 0f, 1f);
    }

    private void Enqueue(string name, float gain, float pan, float pitch)
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _masterVolume) <= 0f)
            return;
        if (SoundBank.Get(name) is { } samples)
            _provider.Enqueue(new SoundRequest(samples, gain, pan, pitch));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _output.Stop(); } catch { }
        try { _output.Dispose(); } catch { }
    }

    private readonly record struct SoundRequest(float[] Samples, float Gain, float Pan, float Pitch);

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
        private const float DefaultMusicVolume = 0.42f;
        private float _musicVolume = DefaultMusicVolume;
        public MusicDirector Music { get; } = new();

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
            float musicVolume = Volatile.Read(ref _musicVolume);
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

                Music.Next(out float musicLeft, out float musicRight);
                int outputIndex = frame * 2;
                output[outputIndex] = (short)MathF.Round(
                    Math.Clamp(left * master + musicLeft * musicVolume, -1f, 1f) * short.MaxValue);
                output[outputIndex + 1] = (short)MathF.Round(
                    Math.Clamp(right * master + musicRight * musicVolume, -1f, 1f) * short.MaxValue);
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
                int voiceIndex = FindVoiceSlot();
                float leftPan = MathF.Sqrt((1f - request.Pan) * 0.5f);
                float rightPan = MathF.Sqrt((1f + request.Pan) * 0.5f);
                _voices[voiceIndex] = new Voice
                {
                    Samples = request.Samples,
                    Position = 0f,
                    Step = request.Pitch,
                    LeftGain = request.Gain * leftPan,
                    RightGain = request.Gain * rightPan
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


    }
}

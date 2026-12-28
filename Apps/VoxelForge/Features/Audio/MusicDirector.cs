using System.IO;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace VoxelForge.Native;

/// <summary>
/// Phrase-synchronous, activity-responsive mixer for the six aligned 96 BPM score stems.
/// All file decoding happens once during construction; Next() allocates nothing.
/// </summary>
internal sealed class MusicDirector
{
    private const int SampleRate = 48000;
    private const int PhraseFrames = 480000; // 4 bars x 4 beats at 96 BPM
    private const int StepFrames = 480;      // 10 ms control-rate updates
    private const int FadeFrames = SampleRate * 5 / 4; // two beats at 96 BPM
    private const int RestFrames = SampleRate * 15;
    private const float Smoothing = 0.035f;
    private const float ActivityFade = 0.9988f;
    private const float IdleEnergy = 0.025f;
    private static int _loadedStemCount;
    internal static int LoadedStemCount => Volatile.Read(ref _loadedStemCount);

    private readonly float[] _pad = Load("pad");
    private readonly float[] _keys = Load("keys");
    private readonly float[] _bass = Load("bass");
    private readonly float[] _melodyA = Load("melody_a");
    private readonly float[] _melodyB = Load("melody_b");
    private readonly float[] _drums = Load("drums");

    private int _pendingEnergy;
    private int _calmRequested;
    private float _movementActivity;
    private float _activity;
    private float _energy = IdleEnergy;
    private float _keysGain = 0.62f;
    private float _bassGain;
    private float _melodyGain;
    private float _drumsGain;
    private int _frame;
    private int _stepFrame;
    private int _restFramesRemaining;
    private int _resumeFadeFramesRemaining = FadeFrames;
    private bool _resting;
    private bool _useMelodyB;
    private uint _restSeed = unchecked((uint)Environment.TickCount) ^ 0x4D555349u;
    private int _phrasesUntilRest;

    public MusicDirector() => _phrasesUntilRest = NextRestPhraseCount();

    public void SetMovementSpeed(double blocksPerSecond)
    {
        if (!double.IsFinite(blocksPerSecond) || blocksPerSecond <= 1.25)
        {
            Volatile.Write(ref _movementActivity, 0f);
            return;
        }

        // Default walk is 4.3 blocks/s; sprint is about 5.6. Put these in
        // the middle-to-upper energy range without requiring the maximum speed setting.
        float t = (float)Math.Clamp((blocksPerSecond - 1.0) / (7.5 - 1.0), 0.0, 1.0);
        float eased = t * t * (3f - 2f * t);
        Volatile.Write(ref _movementActivity, eased);
    }

    public void AddBuildActivity(int changedBlocks, bool placing)
    {
        if (changedBlocks <= 0) return;
        int boundedCount = Math.Min(changedBlocks, 4096);
        float eventEnergy = (placing ? 0.105f : 0.125f) +
            MathF.Log2(boundedCount + 1f) * 0.047f;
        int amount = (int)(Math.Min(0.62f, eventEnergy) * 1000f);
        Interlocked.Add(ref _pendingEnergy, amount);
    }

    public void AddToolActivity(float amount)
    {
        if (!float.IsFinite(amount) || amount <= 0f) return;
        Interlocked.Add(ref _pendingEnergy, (int)(Math.Clamp(amount, 0f, 0.8f) * 1000f));
    }

    public void OnUiSound(string name)
    {
        if (name is "ui_menu_open" or "ui_back")
            Calm();
        else if (name == "tool_fill")
            AddToolActivity(0.52f);
        else if (name is "tool_paste" or "tool_delete_selection" or "tool_undo" or "tool_redo")
            AddToolActivity(0.24f);
        else if (name is "tool_copy" or "tool_rotate" or "tool_flip" or "tool_selection_point")
            AddToolActivity(0.09f);
    }

    public void Calm()
    {
        Volatile.Write(ref _calmRequested, 1);
        Volatile.Write(ref _movementActivity, 0f);
    }

    public void Next(out float left, out float right)
    {
        // Enter silence only at a phrase boundary, never in the middle of a note.
        if (!_resting && _frame == 0 && _phrasesUntilRest <= 0)
        {
            _resting = true;
            _restFramesRemaining = RestFrames;
            _stepFrame = 0;
        }

        if (_resting)
        {
            if (_stepFrame == 0) Step();
            _stepFrame = (_stepFrame + 1) % StepFrames;
            if (--_restFramesRemaining <= 0)
            {
                _restFramesRemaining = 0;
                _resting = false;
                _phrasesUntilRest = NextRestPhraseCount();
                _resumeFadeFramesRemaining = FadeFrames;
                _stepFrame = 0;
            }
            left = 0f;
            right = 0f;
            return;
        }

        if (_stepFrame == 0) Step();
        _stepFrame = (_stepFrame + 1) % StepFrames;

        int i = _frame * 2;
        float[] melody = _useMelodyB ? _melodyB : _melodyA;
        float mixLeft = _pad[i] + _keys[i] * _keysGain + _bass[i] * _bassGain +
            melody[i] * _melodyGain + _drums[i] * _drumsGain;
        float mixRight = _pad[i + 1] + _keys[i + 1] * _keysGain + _bass[i + 1] * _bassGain +
            melody[i + 1] * _melodyGain + _drums[i + 1] * _drumsGain;

        // Fade out only before the scheduled rest. Ordinary 10-second score
        // phrases remain connected at full level rather than pumping every loop.
        float fadeOut = _phrasesUntilRest <= 1
            ? Smooth01(Math.Clamp((PhraseFrames - _frame) / (float)FadeFrames, 0f, 1f))
            : 1f;
        float fadeIn = _resumeFadeFramesRemaining > 0
            ? Smooth01(1f - _resumeFadeFramesRemaining / (float)FadeFrames)
            : 1f;
        if (_resumeFadeFramesRemaining > 0) _resumeFadeFramesRemaining--;
        float transition = fadeOut * fadeIn;
        left = mixLeft * transition;
        right = mixRight * transition;

        if (++_frame >= PhraseFrames)
        {
            _frame = 0;
            _useMelodyB = !_useMelodyB;
            _phrasesUntilRest--;
        }
    }

    private void Step()
    {
        if (Interlocked.Exchange(ref _calmRequested, 0) != 0)
            _activity = 0f;

        float eventActivity = Math.Min(1f,
            _activity * ActivityFade + Interlocked.Exchange(ref _pendingEnergy, 0) / 1000f);
        _activity = eventActivity;
        float movement = Volatile.Read(ref _movementActivity);
        // Running and actively editing reinforce one another. A single activity
        // source still has a strong effect, but simultaneous sources can reach full energy.
        float target = Math.Max(IdleEnergy,
            Math.Clamp(movement * 0.72f + eventActivity * 0.78f, 0f, 1f));
        _energy += (target - _energy) * Smoothing;

        Approach(ref _keysGain, 0.62f + 0.38f * Ramp(0.02f, 0.28f));
        Approach(ref _bassGain, Ramp(0.10f, 0.34f));
        Approach(ref _melodyGain, Ramp(0.25f, 0.52f));
        Approach(ref _drumsGain, Ramp(0.48f, 0.78f));
    }

    private static float Ramp(float from, float to, float value) =>
        Math.Clamp((value - from) / (to - from), 0f, 1f);

    private float Ramp(float from, float to) => Ramp(from, to, _energy);

    private static float Smooth01(float value) => value * value * (3f - 2f * value);

    private static void Approach(ref float current, float target) =>
        current += (target - current) * Smoothing;

    private int NextRestPhraseCount()
    {
        // Deterministic variation: 8-16 ten-second phrases (80-160 s of music).
        _restSeed ^= _restSeed << 13;
        _restSeed ^= _restSeed >> 17;
        _restSeed ^= _restSeed << 5;
        return 8 + (int)(_restSeed % 9);
    }

    private static float[] Load(string name)
    {
        const int expectedSamples = PhraseFrames * 2;
        var silent = new float[expectedSamples];
        using Stream? stream = typeof(MusicDirector).Assembly
            .GetManifestResourceStream($"Music.{name}");
        if (stream is null || stream.Length < 44 || stream.Length > 8 * 1024 * 1024)
            return silent;

        byte[] bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        ReadOnlySpan<byte> header = bytes.AsSpan(0, 44);
        if (!header[..4].SequenceEqual("RIFF"u8) ||
            !header.Slice(8, 4).SequenceEqual("WAVE"u8) ||
            !header.Slice(12, 4).SequenceEqual("fmt "u8) ||
            !header.Slice(36, 4).SequenceEqual("data"u8) ||
            BinaryPrimitives.ReadInt16LittleEndian(header.Slice(20, 2)) != 1 ||
            BinaryPrimitives.ReadInt16LittleEndian(header.Slice(22, 2)) != 2 ||
            BinaryPrimitives.ReadInt32LittleEndian(header.Slice(24, 4)) != SampleRate ||
            BinaryPrimitives.ReadInt16LittleEndian(header.Slice(34, 2)) != 16)
            return silent;

        int dataLength = Math.Clamp(
            BinaryPrimitives.ReadInt32LittleEndian(header.Slice(40, 4)), 0, bytes.Length - 44);
        dataLength &= ~1;
        ReadOnlySpan<short> pcm = MemoryMarshal.Cast<byte, short>(bytes.AsSpan(44, dataLength));
        int count = Math.Min(expectedSamples, pcm.Length);
        var samples = new float[expectedSamples];
        for (int i = 0; i < count; i++) samples[i] = pcm[i] / 32768f;
        if (count == expectedSamples) Interlocked.Increment(ref _loadedStemCount);
        return samples;
    }
}

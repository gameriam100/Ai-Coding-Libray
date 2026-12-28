namespace VoxelForge.Native;

/// <summary>
/// Activity-responsive mixer: six aligned stems at three tempos. Layers follow the
/// player's energy at once; the tempo changes on the next bar. All WAV decoding happens once during construction; Next() allocates nothing.
/// </summary>
internal sealed class MusicDirector
{
    private const int SampleRate = 48000;
    private const int BarsPerPhrase = 4;
    private const int CrossFrames = SampleRate / 20; // 50 ms across a tempo change
    private static readonly (string Name, int Bpm)[] Paces = [("calm", 80), ("flow", 96), ("drive", 112)];
    private const int StepFrames = 480;      // 10 ms control-rate updates
    private const int FadeFrames = SampleRate * 5 / 4; // two beats at 96 BPM
    private const int RestFrames = SampleRate * 15;
    private const float Smoothing = 0.035f;
    private const float ActivityFade = 0.9988f;
    private const float IdleEnergy = 0.025f;
    private static int _loadedStemCount;
    internal static int LoadedStemCount => Volatile.Read(ref _loadedStemCount);

    private sealed record Stems(float[] Pad, float[] Keys, float[] Bass, float[] MelodyA,
        float[] MelodyB, float[] Drums)
    {
        public int Frames => Pad.Length / 2;
    }

    private readonly Stems[] _paces = Array.ConvertAll(Paces, pace => new Stems(
        Load(pace, "pad"), Load(pace, "keys"), Load(pace, "bass"),
        Load(pace, "melody_a"), Load(pace, "melody_b"), Load(pace, "drums")));
    private int _pace;
    private int _previousPace;
    private int _previousFrame;
    private int _crossFramesRemaining;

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

        ChangePaceOnBar();
        int length = _paces[_pace].Frames;
        Mix(_paces[_pace], _frame, out float mixLeft, out float mixRight);
        if (_crossFramesRemaining > 0)
        {
            Stems previous = _paces[_previousPace];
            Mix(previous, _previousFrame, out float oldLeft, out float oldRight);
            _previousFrame = (_previousFrame + 1) % previous.Frames;
            float old = _crossFramesRemaining-- / (float)CrossFrames;
            mixLeft += (oldLeft - mixLeft) * old;
            mixRight += (oldRight - mixRight) * old;
        }

        float fadeOut = _phrasesUntilRest <= 1
            ? Smooth01(Math.Clamp((length - _frame) / (float)FadeFrames, 0f, 1f))
            : 1f;
        float fadeIn = _resumeFadeFramesRemaining > 0
            ? Smooth01(1f - _resumeFadeFramesRemaining / (float)FadeFrames)
            : 1f;
        if (_resumeFadeFramesRemaining > 0) _resumeFadeFramesRemaining--;
        float transition = fadeOut * fadeIn;
        left = mixLeft * transition;
        right = mixRight * transition;

        if (++_frame >= length)
        {
            _frame = 0;
            _useMelodyB = !_useMelodyB;
            _phrasesUntilRest--;
        }
    }

    private void Mix(Stems stems, int frame, out float left, out float right)
    {
        int i = frame * 2;
        float[] melody = _useMelodyB ? stems.MelodyB : stems.MelodyA;
        left = stems.Pad[i] + stems.Keys[i] * _keysGain + stems.Bass[i] * _bassGain +
            melody[i] * _melodyGain + stems.Drums[i] * _drumsGain;
        i++;
        right = stems.Pad[i] + stems.Keys[i] * _keysGain + stems.Bass[i] * _bassGain +
            melody[i] * _melodyGain + stems.Drums[i] * _drumsGain;
    }

    /// <summary>Moves one tempo step at a bar line, keeping the same place in the chords.</summary>
    private void ChangePaceOnBar()
    {
        int length = _paces[_pace].Frames;
        int barFrames = length / BarsPerPhrase;
        int bar = _frame / barFrames;
        if (bar >= BarsPerPhrase || _frame % barFrames != 0) return;

        // Separate up and down thresholds stop the tempo flapping.
        int next = _pace;
        if (_energy > (_pace == 0 ? 0.25f : 0.55f)) next = Math.Min(_pace + 1, Paces.Length - 1);
        else if (_energy < (_pace == 2 ? 0.45f : 0.15f)) next = Math.Max(_pace - 1, 0);
        if (next == _pace) return;

        _previousPace = _pace;
        _previousFrame = _frame;
        _crossFramesRemaining = CrossFrames;
        _pace = next;
        _frame = bar * (_paces[next].Frames / BarsPerPhrase);
    }

    private void Step()
    {
        if (Interlocked.Exchange(ref _calmRequested, 0) != 0)
            _activity = 0f;

        float eventActivity = Math.Min(1f,
            _activity * ActivityFade + Interlocked.Exchange(ref _pendingEnergy, 0) / 1000f);
        _activity = eventActivity;
        float movement = Volatile.Read(ref _movementActivity);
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

    private static float[] Load((string Name, int Bpm) pace, string stem)
    {
        int frames = (int)(SampleRate * 60L * BarsPerPhrase * 4 / pace.Bpm);
        var samples = new float[frames * 2];
        float[]? decoded = AudioAssetArchive.LoadFile(
            $"Apps/VoxelForge/Assets/Music/{pace.Name}/{stem}.wav", channels: 2);
        if (decoded is null || decoded.Length == 0)
        {
            System.Diagnostics.Trace.WriteLine($"Music stem missing or unreadable: {pace.Name}/{stem}");
            return samples;
        }

        Array.Copy(decoded, samples, Math.Min(decoded.Length, samples.Length));
        Interlocked.Increment(ref _loadedStemCount);
        return samples;
    }
}

namespace VoxelForge.Native;

internal enum PointerButtonKind
{
    Left,
    Right,
    Middle
}

/// <summary>
/// Deduplicates physical button transitions arriving through Raw Input, the native
/// renderer, and WPF, including when one source delivers a complete click first.
/// </summary>
internal sealed class PointerButtonEventGate
{
    private const int MaxPendingMirrorsPerSource = 64;
    // GLFW input is pumped every 8 ms; a short window covers cross-source delivery
    // without letting an unpaired old click mask a later physical click.
    private static readonly long MirrorLifetimeTicks =
        Math.Max(1, System.Diagnostics.Stopwatch.Frequency / 20);
    private static readonly PointerButtonInputSource[] MirrorSources =
    {
        PointerButtonInputSource.RawInput,
        PointerButtonInputSource.NativeRenderer,
        PointerButtonInputSource.Wpf
    };

    private readonly object _mirrorSync = new();
    private readonly Dictionary<PointerButtonInputSource, Queue<TransitionMirror>> _pendingMirrors = new();
    private int _pressedMask;
    private int _acceptedTransitions;
    private int _duplicateTransitions;
    private int _lastAcceptedSource = (int)PointerButtonInputSource.None;

    private readonly record struct TransitionMirror(PointerButtonKind Button, bool Pressed, long Timestamp);

    public int PressedMask => Volatile.Read(ref _pressedMask);
    public int AcceptedTransitions => Volatile.Read(ref _acceptedTransitions);
    public int DuplicateTransitions => Volatile.Read(ref _duplicateTransitions);
    public PointerButtonInputSource LastAcceptedSource =>
        (PointerButtonInputSource)Volatile.Read(ref _lastAcceptedSource);

    public int GetMissingReleaseMask(int physicallyPressedMask) =>
        PressedMask & ~(physicallyPressedMask & 0b111);

    public bool TryAccept(PointerButtonKind button, bool pressed,
        PointerButtonInputSource source = PointerButtonInputSource.Wpf)
    {
        if (source != PointerButtonInputSource.PhysicalRecovery &&
            TryConsumeSourceMirror(button, pressed, source))
        {
            Interlocked.Increment(ref _duplicateTransitions);
            return false;
        }

        int mask = button switch
        {
            PointerButtonKind.Left => 1,
            PointerButtonKind.Right => 2,
            PointerButtonKind.Middle => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(button))
        };

        int current = Volatile.Read(ref _pressedMask);
        while (true)
        {
            bool wasPressed = (current & mask) != 0;
            if (wasPressed == pressed)
            {
                Interlocked.Increment(ref _duplicateTransitions);
                return false;
            }

            int updated = pressed ? current | mask : current & ~mask;
            int observed = Interlocked.CompareExchange(ref _pressedMask, updated, current);
            if (observed == current)
            {
                Interlocked.Increment(ref _acceptedTransitions);
                Volatile.Write(ref _lastAcceptedSource, (int)source);
                if (source != PointerButtonInputSource.PhysicalRecovery)
                    RecordSourceMirrors(button, pressed, source);
                return true;
            }
            current = observed;
        }
    }

    public void Reset()
    {
        Interlocked.Exchange(ref _pressedMask, 0);
        lock (_mirrorSync)
            _pendingMirrors.Clear();
    }

    private bool TryConsumeSourceMirror(
        PointerButtonKind button, bool pressed, PointerButtonInputSource source)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_mirrorSync)
        {
            if (!_pendingMirrors.TryGetValue(source, out Queue<TransitionMirror>? queue))
                return false;

            while (queue.Count > 0 && now - queue.Peek().Timestamp > MirrorLifetimeTicks)
                queue.Dequeue();

            bool matched = false;
            int remaining = queue.Count;
            for (int i = 0; i < remaining; i++)
            {
                TransitionMirror mirror = queue.Dequeue();
                if (!matched && mirror.Button == button && mirror.Pressed == pressed)
                    matched = true;
                else
                    queue.Enqueue(mirror);
            }
            return matched;
        }
    }

    private void RecordSourceMirrors(
        PointerButtonKind button, bool pressed, PointerButtonInputSource acceptedSource)
    {
        long timestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_mirrorSync)
        {
            foreach (PointerButtonInputSource source in MirrorSources)
            {
                if (source == acceptedSource) continue;
                if (!_pendingMirrors.TryGetValue(source, out Queue<TransitionMirror>? queue))
                    _pendingMirrors[source] = queue = new Queue<TransitionMirror>();

                while (queue.Count >= MaxPendingMirrorsPerSource)
                    queue.Dequeue();
                queue.Enqueue(new TransitionMirror(button, pressed, timestamp));
            }
        }
    }
}

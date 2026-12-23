namespace VoxelForge.Native;

internal enum PointerButtonKind
{
    Left,
    Right,
    Middle
}


/// <summary>
/// Rejects repeated down/up notifications when the same physical button event
/// reaches the WPF viewport through more than one input source.
/// </summary>
internal sealed class PointerButtonEventGate
{
    private int _pressedMask;
    private int _acceptedTransitions;
    private int _duplicateTransitions;
    private int _lastAcceptedSource = (int)PointerButtonInputSource.None;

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
                return true;
            }
            current = observed;
        }
    }

    public void Reset() => Interlocked.Exchange(ref _pressedMask, 0);
}

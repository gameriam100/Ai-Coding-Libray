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

    public bool TryAccept(PointerButtonKind button, bool pressed)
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
            if (wasPressed == pressed) return false;

            int updated = pressed ? current | mask : current & ~mask;
            int observed = Interlocked.CompareExchange(ref _pressedMask, updated, current);
            if (observed == current) return true;
            current = observed;
        }
    }

    public void Reset() => Interlocked.Exchange(ref _pressedMask, 0);
}

namespace VoxelForge.Native;

/// <summary>One world switch at a time. UI thread only.</summary>
internal sealed class WorldSwitchGate
{
    public bool IsBusy { get; private set; }

    /// <summary>Null while another switch runs. Dispose releases.</summary>
    public IDisposable? TryEnter()
    {
        if (IsBusy) return null;
        IsBusy = true;
        return new Lease(this);
    }

    private sealed class Lease(WorldSwitchGate gate) : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            if (_released) return;
            _released = true;
            gate.IsBusy = false;
        }
    }
}

internal static class WorldSwitch
{
    /// <summary>
    /// Saves the open world until a whole save passes without a new edit, then runs
    /// <paramref name="replace"/> in the same turn, so no edit can fall between the two.
    /// False when aborted; nothing is replaced then.
    /// </summary>
    public static async Task<bool> SaveThenReplaceAsync(
        Func<long> revision, Func<bool> pending, Func<Task> save, Func<bool> aborted, Action replace)
    {
        while (!aborted())
        {
            long before = revision();
            await save();
            if (aborted()) break;
            if (revision() != before || pending()) continue;
            replace();
            return true;
        }
        return false;
    }
}

/// <summary>
/// Stars are the player's, not the world's. One may name a custom block this world does
/// not have: it is kept, not shown and does not count.
/// </summary>
internal static class StarRules
{
    public const int Shown = 9;
    public const int Stored = 256;

    public static List<T> Visible<T>(IEnumerable<string> ids, Func<string, T?> resolve) where T : class =>
        [.. ids.Select(resolve).OfType<T>().Take(Shown)];

    public static bool IsFull(IEnumerable<string> ids, Func<string, bool> available) =>
        ids.Count(available) >= Shown;
}

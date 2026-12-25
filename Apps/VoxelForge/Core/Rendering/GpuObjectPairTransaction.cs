namespace VoxelForge.Native;

/// <summary>
/// Creates two related GPU object handles as one ownership transaction.
/// Neither handle is transferred to the caller unless initialization succeeds.
/// </summary>
internal static class GpuObjectPairTransaction
{
    public static (int First, int Second) Create(
        Func<int> createFirst,
        Func<int> createSecond,
        Action<int, int> initialize,
        Action<int> releaseFirst,
        Action<int> releaseSecond)
    {
        ArgumentNullException.ThrowIfNull(createFirst);
        ArgumentNullException.ThrowIfNull(createSecond);
        ArgumentNullException.ThrowIfNull(initialize);
        ArgumentNullException.ThrowIfNull(releaseFirst);
        ArgumentNullException.ThrowIfNull(releaseSecond);

        int first = 0;
        int second = 0;
        bool initialized = false;
        try
        {
            first = createFirst();
            if (first == 0)
                throw new InvalidOperationException("The first GPU object allocation returned an invalid handle.");

            second = createSecond();
            if (second == 0)
                throw new InvalidOperationException("The second GPU object allocation returned an invalid handle.");

            initialize(first, second);
            initialized = true;
            return (first, second);
        }
        finally
        {
            if (!initialized)
            {
                // Release in reverse acquisition order. A failure releasing the
                // second object must not prevent cleanup of the first object.
                try
                {
                    if (second != 0) releaseSecond(second);
                }
                finally
                {
                    if (first != 0) releaseFirst(first);
                }
            }
        }
    }
}

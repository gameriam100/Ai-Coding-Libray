namespace VoxelForge.Native;

internal static class GpuObjectPairTransactionDiagnostics
{
    public static void RunAll()
    {
        VerifySuccessfulInitializationTransfersOwnership();
        VerifyFirstAllocationFailureDoesNotAllocateSecond();
        VerifySecondAllocationFailureReleasesFirst();
        VerifySecondAllocationExceptionReleasesFirst();
        VerifyInitializationFailureReleasesBothInReverseOrder();
        VerifySecondReleaseFailureStillReleasesFirst();
    }

    private static void VerifySuccessfulInitializationTransfersOwnership()
    {
        var events = new List<string>();
        (int first, int second) = GpuObjectPairTransaction.Create(
            () => { events.Add("create-first"); return 11; },
            () => { events.Add("create-second"); return 22; },
            (a, b) => events.Add($"initialize-{a}-{b}"),
            handle => events.Add($"release-first-{handle}"),
            handle => events.Add($"release-second-{handle}"));

        Require(first == 11 && second == 22,
            "Successful pair creation must return both initialized handles.");
        Require(events.SequenceEqual(new[]
            { "create-first", "create-second", "initialize-11-22" }),
            "Successful ownership transfer must not release either handle.");
    }

    private static void VerifyFirstAllocationFailureDoesNotAllocateSecond()
    {
        int secondCalls = 0;
        int releaseCalls = 0;
        ExpectThrows<InvalidOperationException>(() => GpuObjectPairTransaction.Create(
            static () => 0,
            () => { secondCalls++; return 22; },
            static (_, _) => { },
            _ => releaseCalls++,
            _ => releaseCalls++));

        Require(secondCalls == 0 && releaseCalls == 0,
            "A failed first allocation must not allocate or release the second object.");
    }

    private static void VerifySecondAllocationFailureReleasesFirst()
    {
        var events = new List<string>();
        ExpectThrows<InvalidOperationException>(() => GpuObjectPairTransaction.Create(
            () => { events.Add("create-first"); return 11; },
            () => { events.Add("create-second"); return 0; },
            (_, _) => events.Add("initialize"),
            handle => events.Add($"release-first-{handle}"),
            handle => events.Add($"release-second-{handle}")));

        Require(events.SequenceEqual(new[] { "create-first", "create-second", "release-first-11" }),
            "A zero second handle must release the already-created first handle.");
    }

    private static void VerifySecondAllocationExceptionReleasesFirst()
    {
        var events = new List<string>();
        ExpectThrows<ApplicationException>(() => GpuObjectPairTransaction.Create(
            () => { events.Add("create-first"); return 11; },
            () => { events.Add("create-second"); throw new ApplicationException("injected allocation failure"); },
            static (_, _) => { },
            handle => events.Add($"release-first-{handle}"),
            handle => events.Add($"release-second-{handle}")));

        Require(events.SequenceEqual(new[] { "create-first", "create-second", "release-first-11" }),
            "An exception during second allocation must release the first handle.");
    }

    private static void VerifyInitializationFailureReleasesBothInReverseOrder()
    {
        var events = new List<string>();
        ExpectThrows<ApplicationException>(() => GpuObjectPairTransaction.Create(
            () => { events.Add("create-first"); return 11; },
            () => { events.Add("create-second"); return 22; },
            (_, _) => { events.Add("initialize"); throw new ApplicationException("injected setup failure"); },
            handle => events.Add($"release-first-{handle}"),
            handle => events.Add($"release-second-{handle}")));

        Require(events.SequenceEqual(new[]
            { "create-first", "create-second", "initialize", "release-second-22", "release-first-11" }),
            "An initialization failure must release both acquired handles in reverse order.");
    }

    private static void VerifySecondReleaseFailureStillReleasesFirst()
    {
        var events = new List<string>();
        ExpectThrows<ApplicationException>(() => GpuObjectPairTransaction.Create(
            () => 11,
            () => 22,
            (_, _) => throw new InvalidOperationException("injected setup failure"),
            handle => events.Add($"release-first-{handle}"),
            _ => throw new ApplicationException("injected second release failure")));

        Require(events.SequenceEqual(new[] { "release-first-11" }),
            "A failure releasing the second object must not skip release of the first.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void ExpectThrows<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }
}

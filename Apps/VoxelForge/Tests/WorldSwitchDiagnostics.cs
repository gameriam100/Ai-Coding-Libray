namespace VoxelForge.Native;

[RegressionSuite]
internal static class WorldSwitchDiagnostics
{
    public static void RunAll()
    {
        GateRefusesSecondAndReleases();
        EditsDuringSaveAreSavedBeforeReplace();
        AbortReplacesNothing();
        MissingStarsAreKept();
        SaveCommittedDuringSnapshotWriteWins();
    }

    private static void Check(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException("World switch: " + what);
    }

    private static void GateRefusesSecondAndReleases()
    {
        var gate = new WorldSwitchGate();
        IDisposable first = gate.TryEnter()!;
        Check(first is not null && gate.TryEnter() is null, "second switch admitted");
        try { using (first) throw new IOException(); }
        catch (IOException) { }
        Check(!gate.IsBusy, "not released after an exception");
        using IDisposable? second = gate.TryEnter();
        first!.Dispose();
        Check(second is not null && gate.IsBusy, "old lease released a newer one");
    }

    private static void EditsDuringSaveAreSavedBeforeReplace()
    {
        int revision = 0, saved = -1, saves = 0, unsaved = -1;
        bool done = WorldSwitch.SaveThenReplaceAsync(() => revision, () => false, () =>
        {
            saved = revision;
            if (++saves == 1) revision++;          // edit while the first save runs
            return Task.CompletedTask;
        }, () => false, () => unsaved = revision - saved).GetAwaiter().GetResult();
        Check(done && saves == 2 && unsaved == 0, $"saves={saves} unsaved={unsaved}");

        saves = 0;
        done = WorldSwitch.SaveThenReplaceAsync(() => 0, () => saves < 3, () =>
        {
            saves++;                               // queued work drains on the third pass
            return Task.CompletedTask;
        }, () => false, () => { }).GetAwaiter().GetResult();
        Check(done && saves == 3, $"replaced with work pending, saves={saves}");
    }

    private static void AbortReplacesNothing()
    {
        bool closing = false, replaced = false;
        bool done = WorldSwitch.SaveThenReplaceAsync(() => 0, () => false,
            () => { closing = true; return Task.CompletedTask; }, () => closing,
            () => replaced = true).GetAwaiter().GetResult();
        Check(!done && !replaced, "replaced while closing");
    }

    private static void MissingStarsAreKept()
    {
        string[] stars = ["gone", "a", "b", "c", "d", "e", "f", "g", "h"];
        var shown = StarRules.Visible<string>(stars, id => id == "gone" ? null : id);
        Check(shown.Count == 8 && !shown.Contains("gone"), "missing star shown");
        Check(!StarRules.IsFull(stars, id => id != "gone"), "missing star counts");
        Check(StarRules.IsFull([.. stars, "i"], id => id != "gone"), "nine stars not full");
    }

    private static void SaveCommittedDuringSnapshotWriteWins()
    {
        string folder = Directory.CreateTempSubdirectory("vf-stamp-").FullName;
        try
        {
            string world = Path.Combine(folder, "world.vxf"), manifest = Path.Combine(folder, "manifest.json");
            StampedFile.ReplaceAsync(world, stream =>
            {
                Thread.Sleep(50);
                File.WriteAllText(manifest, "newer");   // an autosave commits mid-write
                Thread.Sleep(50);
                stream.WriteByte(1);
            }).GetAwaiter().GetResult();
            Check(WorldPersistenceSourceSelector.Select(true, File.GetLastWriteTimeUtc(world),
                true, File.GetLastWriteTimeUtc(manifest)) == WorldPersistenceSource.Autosave, "older snapshot wins");
            Check(File.ReadAllBytes(world).Length == 1 && Directory.GetFiles(folder).Length == 2, "snapshot not replaced cleanly");

            Thread.Sleep(50);
            StampedFile.ReplaceAsync(world, stream => stream.WriteByte(2)).GetAwaiter().GetResult();
            Check(File.GetLastWriteTimeUtc(world) > File.GetLastWriteTimeUtc(manifest), "later snapshot not newer");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}

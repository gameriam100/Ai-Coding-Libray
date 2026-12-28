namespace VoxelForge.Native;

[RegressionSuite]
internal static class FeatureIssueTrackerDiagnostics
{
    public static void RunAll()
    {
        FeatureIssueTracker.Clear();
        FeatureIssueTracker.Record("Input", "Pointer lock", "Cursor lock failed.", "Window", "Win32 error 5");
        FeatureIssue[] first = FeatureIssueTracker.GetRecent(1);
        if (first.Length != 1 || first[0].Feature != "Input" ||
            first[0].RelatedFeature != "Window" || first[0].Detail != "Win32 error 5")
            throw new InvalidOperationException("Cross-feature issue attribution failed.");

        for (int i = 0; i < 150; i++)
            FeatureIssueTracker.Record("World", "Chunk build", $"issue-{i}", "Rendering");
        FeatureIssue[] retained = FeatureIssueTracker.GetRecent(500);
        if (retained.Length != 100 || retained[0].Message != "issue-50" ||
            retained[^1].Message != "issue-149")
            throw new InvalidOperationException("Issue history capacity or ordering failed.");

        FeatureIssue[] copy = FeatureIssueTracker.GetRecent(1);
        copy[0] = default;
        if (FeatureIssueTracker.GetRecent(1)[0].Message != "issue-149")
            throw new InvalidOperationException("Issue snapshots are not independent.");

        Parallel.For(0, 400, i =>
            FeatureIssueTracker.Record("Test", "Parallel write", $"parallel-{i}", "Tracker"));
        if (FeatureIssueTracker.GetRecent(100).Length != 100)
            throw new InvalidOperationException("Concurrent issue writes corrupted the history.");

        FeatureIssueTracker.Clear();
        if (FeatureIssueTracker.GetRecent().Length != 0)
            throw new InvalidOperationException("Issue history clear failed.");
    }
}

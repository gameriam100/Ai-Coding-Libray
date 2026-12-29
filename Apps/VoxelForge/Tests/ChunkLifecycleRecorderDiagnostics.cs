namespace VoxelForge.Native;

internal static class ChunkLifecycleRecorderDiagnostics
{
    public static void RunAll()
    {
        ChunkLifecycleRecorder.ResetForTests();
        var key = (X: -2, Y: 3, Z: 5);
        ChunkLifecycleRecorder.Record("snapshot", key, 0, 0, "blocks=12");
        ChunkLifecycleRecorder.Record("mesh-built", key, 240, 360, "cells=12");
        ChunkLifecycleRecorder.Record("upload-queued", key, 240, 360);
        ChunkLifecycleRecorder.Record("gpu-uploaded", key, 240, 360);
        ChunkLifecycleRecorder.Record("drawn", key, 240, 360);
        ChunkLifecycleEvent[] events = ChunkLifecycleRecorder.Snapshot();
        Check(events.Length == 5, "Lifecycle events must preserve every stage.");
        Check(events[0].Stage == "snapshot" && events[4].Stage == "drawn",
            "Lifecycle events must retain chronological order.");
        Check(events[0].X == -2 && events[0].Y == 3 && events[0].Z == 5,
            "Lifecycle events must preserve signed chunk coordinates.");
        Check(events[1].Vertices == 240 && events[1].Indices == 360,
            "Lifecycle events must preserve mesh geometry counts.");
        string report = ChunkLifecycleRecorder.BuildReport();
        Check(report.Contains("gpu-uploaded=1") && report.Contains("upload-queued=1"),
            "Lifecycle report must include per-stage counts.");
        ChunkLifecycleRecorder.ResetForTests();
        ChunkLifecycleRecorder.RecordOnce("drawn", key);
        ChunkLifecycleRecorder.RecordOnce("drawn", key);
        Check(ChunkLifecycleRecorder.Snapshot().Count(entry => entry.Stage == "drawn") == 1,
            "Per-chunk draw/culling markers must be recorded only once.");

        ChunkLifecycleRecorder.ResetForTests();
        ChunkLifecycleRecorder.RecordOnce("drawn-full", key);
        ChunkLifecycleRecorder.Record("stream-removed", key, detail: "left view");
        ChunkLifecycleRecorder.RecordOnce("drawn-full", key);
        Check(ChunkLifecycleRecorder.Snapshot().Count(entry => entry.Stage == "drawn-full") == 2,
            "The same chunk's draw stage must be recorded again after removal and re-entry.");

        ChunkLifecycleRecorder.ResetForTests();
        for (int i = 0; i < 600; i++)
            ChunkLifecycleRecorder.Record("frame", (i, 0, 0));
        events = ChunkLifecycleRecorder.Snapshot();
        Check(events.Length == 512 && events[0].X == 88 && events[^1].X == 599,
            "Lifecycle recorder must remain bounded and retain the newest events.");
        ChunkLifecycleRecorder.ResetForTests();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

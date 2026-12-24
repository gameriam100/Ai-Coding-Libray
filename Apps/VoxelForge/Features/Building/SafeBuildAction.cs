using System;
using System.Diagnostics;

namespace VoxelForge.Native;

public partial class MainWindow
{
    // One failing build tool reports its error and resets, instead of closing the app.
    private void RunBuildAction(string name, Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.WriteLine($"{name} failed: {ex}");
            _editTimer.Stop();
            _leftDragging = false;
            _rightDragging = false;
            _strokeUndoCaptured = false;
            ReleaseWorldPointerCapture();
            ShowStatus($"{name} failed: {ex.Message}");
        }
    }
}

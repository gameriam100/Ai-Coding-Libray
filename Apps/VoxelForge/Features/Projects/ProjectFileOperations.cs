using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Interop;
using System.Windows.Threading;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private async void SaveProject_Click(object sender, RoutedEventArgs e)
    {
        if (_isBuildingCustomBlock)
        {
            ShowStatus("Leave Maker");
            return;
        }
        var dialog = new SaveFileDialog
        {
            Filter = "VoxelForge binary project (*.vxf)|*.vxf",
            DefaultExt = ".vxf",
            AddExtension = true,
            FileName = SafeFileName(ExportNameBox.Text) + ".vxf"
        };
        if (dialog.ShowDialog(this) != true) return;

        string? temporaryPath = null;
        SaveProjectButton.IsEnabled = false;
        OpenProjectButton.IsEnabled = false;
        AutoSaveStatus.Text = "Saving project...";
        try
        {
            // CaptureSnapshot performs the one UI-thread clone. Compression and disk I/O
            // then run on a worker without touching the live world.
            long snapshotStarted = Stopwatch.GetTimestamp();
            var snapshot = _voxels.CaptureSnapshot();
            var metadata = CreateProjectDto(includeBlocks: false);
            // Measure the entire UI-thread preparation boundary, not just the RLE clone.
            _performancePhases.RecordAutosaveSnapshotPreparation(Stopwatch.GetElapsedTime(snapshotStarted).TotalMilliseconds);
            string destinationPath = dialog.FileName;
            temporaryPath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string writePath = temporaryPath;

            await Task.Run(() =>
            {
                long writeStarted = Stopwatch.GetTimestamp();
                using (var stream = new FileStream(writePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    WriteBinaryProject(stream, metadata, snapshot);
                File.Move(writePath, destinationPath, true);
                _performancePhases.RecordAutosaveBackgroundWrite(Stopwatch.GetElapsedTime(writeStarted).TotalMilliseconds);
            });

            temporaryPath = null;
            _currentProjectPath = destinationPath;
            AutoSaveStatus.Text = "Project saved";
            ShowStatus("Saved");
        }
        catch (Exception ex)
        {
            AutoSaveStatus.Text = "Save failed";
            System.Diagnostics.Trace.WriteLine($"Save failed: {ex}");
            ShowStatus("Save failed");
        }
        finally
        {
            SaveProjectButton.IsEnabled = true;
            OpenProjectButton.IsEnabled = true;
            if (temporaryPath is not null)
            {
                try { File.Delete(temporaryPath); } catch { }
            }
        }
    }

    private async void OpenProject_Click(object sender, RoutedEventArgs e)
    {
        if (_isBuildingCustomBlock)
        {
            ShowStatus("Leave Maker");
            return;
        }
        var dialog = new OpenFileDialog
        {
            Filter = "VoxelForge projects (*.vxf;*.json)|*.vxf;*.json|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) != true) return;

        SaveProjectButton.IsEnabled = false;
        OpenProjectButton.IsEnabled = false;
        AutoSaveStatus.Text = "Loading project...";
        try
        {
            // Both binary decompression and legacy JSON parsing happen off the UI thread.
            var readMetrics = await Task.Run(() =>
            {
                long allocatedBytesBefore = GC.GetAllocatedBytesForCurrentThread();
                long startedAt = Stopwatch.GetTimestamp();
                ProjectDto loadedDto = ReadProjectFile(dialog.FileName);
                return (
                    Dto: loadedDto,
                    Elapsed: Stopwatch.GetElapsedTime(startedAt),
                    AllocatedBytes: Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - allocatedBytesBefore));
            });
            ProjectDto dto = readMetrics.Dto;
            // The open world is replaced: finish its save first, to go back to on failure.
            await FlushAutosaveAsync();
            long projectFileBytes = new FileInfo(dialog.FileName).Length;
            long applyAllocatedBytesBefore = GC.GetAllocatedBytesForCurrentThread();
            long applyStartedAt = Stopwatch.GetTimestamp();
            // A project that loses entries must not replace the world's only copy.
            try { ApplyProjectDto(dto); }
            catch
            {
                await ReadAndApplyWorldAsync(_activeWorldId);
                throw;
            }
            if (_loadSkipped > 0) BackUpActiveWorld();
            TimeSpan applyElapsed = Stopwatch.GetElapsedTime(applyStartedAt);
            long applyAllocatedBytes = Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - applyAllocatedBytesBefore);
            _currentProjectPath = dialog.FileName;
            AutoSaveStatus.Text = "Project loaded";
            System.Diagnostics.Trace.WriteLine($"Opened {projectFileBytes} bytes, read {readMetrics.Elapsed.TotalMilliseconds:N0} ms ({readMetrics.AllocatedBytes} B), apply {applyElapsed.TotalMilliseconds:N0} ms ({applyAllocatedBytes} B)");
            ShowStatus($"{dto.Blocks.Count:N0} blocks");
        }
        catch (Exception ex)
        {
            AutoSaveStatus.Text = "Open failed";
            System.Diagnostics.Trace.WriteLine($"Open failed: {ex}");
            ShowStatus("Open failed");
        }
        finally
        {
            SaveProjectButton.IsEnabled = true;
            OpenProjectButton.IsEnabled = true;
        }
    }

}

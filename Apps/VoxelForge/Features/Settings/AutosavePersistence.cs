using Microsoft.Win32;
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

    private async Task<ProjectDto?> ReadLatestWorldStateAsync()
    {
        string worldFilePath = WorldFilePath(_activeWorldId);
        bool hasWorldSnapshot = File.Exists(worldFilePath);
        DateTime worldSnapshotWriteUtc = hasWorldSnapshot
            ? File.GetLastWriteTimeUtc(worldFilePath)
            : DateTime.MinValue;

        bool hasAutosave = false;
        DateTime autosaveWriteUtc = DateTime.MinValue;
        if (File.Exists(AutosaveManifestPath))
        {
            hasAutosave = true;
            autosaveWriteUtc = File.GetLastWriteTimeUtc(AutosaveManifestPath);
        }
        else if (_legacyWorldMigrationPending)
        {
            bool hasLegacyManifest = File.Exists(LegacyAutosaveManifestPath);
            bool hasLegacyJson = File.Exists(AutosavePath);
            DateTime legacyManifestWriteUtc = hasLegacyManifest
                ? File.GetLastWriteTimeUtc(LegacyAutosaveManifestPath)
                : DateTime.MinValue;
            DateTime legacyJsonWriteUtc = hasLegacyJson
                ? File.GetLastWriteTimeUtc(AutosavePath)
                : DateTime.MinValue;

            if (hasLegacyManifest || hasLegacyJson)
            {
                hasAutosave = true;
                autosaveWriteUtc = hasLegacyManifest && (!hasLegacyJson || legacyManifestWriteUtc >= legacyJsonWriteUtc)
                    ? legacyManifestWriteUtc
                    : legacyJsonWriteUtc;
            }
        }

        WorldPersistenceSource source = WorldPersistenceSourceSelector.Select(
            hasWorldSnapshot, worldSnapshotWriteUtc, hasAutosave, autosaveWriteUtc);

        if (source == WorldPersistenceSource.BinarySnapshot)
        {
            try
            {
                ProjectDto snapshot = await Task.Run(() => ReadProjectFile(worldFilePath));
                if (_legacyWorldMigrationPending)
                {
                    _legacyWorldMigrationPending = false;
                    try { if (File.Exists(LegacyMigrationMarkerPath)) File.Delete(LegacyMigrationMarkerPath); } catch { }
                }
                return snapshot;
            }
            catch
            {
                // A corrupt or incomplete snapshot must not hide a valid autosave.
            }
        }

        ProjectDto? autosave = await ReadAutosaveAsync();
        if (autosave is not null) return autosave;

        if (hasWorldSnapshot)
        {
            try { return await Task.Run(() => ReadProjectFile(worldFilePath)); }
            catch { }
        }

        return null;
    }

    private async Task<ProjectDto?> ReadAutosaveAsync()
    {
        bool allowLegacyMigration = _legacyWorldMigrationPending;
        var loaded = await Task.Run(() =>
        {
            try
            {
                bool hasManifest = File.Exists(AutosaveManifestPath);
                bool useLegacyManifest = !hasManifest && allowLegacyMigration && File.Exists(LegacyAutosaveManifestPath);
                bool hasLegacyJson = allowLegacyMigration && File.Exists(AutosavePath);
                string manifestPath = hasManifest ? AutosaveManifestPath : LegacyAutosaveManifestPath;
                string chunksFolder = hasManifest ? AutosaveChunksFolder : LegacyAutosaveChunksFolder;

                bool shouldReadManifest = hasManifest ||
                    (useLegacyManifest && (!hasLegacyJson || File.GetLastWriteTimeUtc(manifestPath) >= File.GetLastWriteTimeUtc(AutosavePath)));
                if (shouldReadManifest)
                {
                    var manifest = JsonSerializer.Deserialize<AutosaveManifest>(File.ReadAllText(manifestPath), JsonOptions);
                    if (manifest?.Metadata is not null && manifest.ChunkFiles is not null)
                    {
                        ProjectDto dto = manifest.Metadata;
                        dto.Blocks ??= [];
                        foreach (KeyValuePair<string, string> entry in manifest.ChunkFiles)
                        {
                            string fileName = entry.Value;
                            if (string.IsNullOrWhiteSpace(fileName) || Path.GetFileName(fileName) != fileName)
                                throw new InvalidDataException("Invalid autosave chunk filename.");
                            string chunkPath = Path.Combine(chunksFolder, fileName);
                            if (!File.Exists(chunkPath)) throw new InvalidDataException("An autosave chunk file is missing.");
                            var chunk = JsonSerializer.Deserialize<AutosaveChunkFile>(File.ReadAllText(chunkPath), JsonOptions);
                            if (chunk?.Spans is null) throw new InvalidDataException("An autosave chunk file is invalid.");
                            foreach (AutosaveSpanDto span in chunk.Spans)
                            {
                                if (span.Length < 1 || span.Length > 256 || span.StartY < 0 || string.IsNullOrWhiteSpace(span.BlockId))
                                    throw new InvalidDataException("An autosave chunk span is invalid.");
                                if ((long)dto.Blocks.Count + span.Length > 2_000_000)
                                    throw new InvalidDataException("The autosave contains too many blocks.");
                                for (int offset = 0; offset < span.Length; offset++)
                                    dto.Blocks.Add(new BlockDto { X = span.X, Y = checked(span.StartY + offset), Z = span.Z, Id = span.BlockId });
                            }
                        }
                        return (Dto: dto, Files: hasManifest ? manifest.ChunkFiles : null);
                    }
                }

                if (!hasLegacyJson) return (Dto: (ProjectDto?)null, Files: (Dictionary<string, string>?)null);
                var legacy = JsonSerializer.Deserialize<ProjectDto>(File.ReadAllText(AutosavePath), JsonOptions);
                if (legacy is null) return (Dto: (ProjectDto?)null, Files: (Dictionary<string, string>?)null);
                legacy.Blocks ??= [];
                legacy.SmallBlocks ??= [];
                if (legacy.Blocks.Count == 0 && legacy.ChunkCount == 0)
                    return (Dto: (ProjectDto?)null, Files: (Dictionary<string, string>?)null);
                return (Dto: legacy, Files: (Dictionary<string, string>?)null);
            }
            catch
            {
                try
                {
                    if (!allowLegacyMigration || !File.Exists(AutosavePath))
                        return (Dto: (ProjectDto?)null, Files: (Dictionary<string, string>?)null);
                    var legacy = JsonSerializer.Deserialize<ProjectDto>(File.ReadAllText(AutosavePath), JsonOptions);
                    if (legacy is null) return (Dto: (ProjectDto?)null, Files: (Dictionary<string, string>?)null);
                    legacy.Blocks ??= [];
                    legacy.SmallBlocks ??= [];
                    return (Dto: legacy, Files: (Dictionary<string, string>?)null);
                }
                catch { return (Dto: (ProjectDto?)null, Files: (Dictionary<string, string>?)null); }
            }
        });

        _autosaveChunkFiles = loaded.Files is null ? null : new Dictionary<string, string>(loaded.Files, StringComparer.Ordinal);
        if (allowLegacyMigration)
        {
            _legacyWorldMigrationPending = false;
            try { if (File.Exists(LegacyMigrationMarkerPath)) File.Delete(LegacyMigrationMarkerPath); } catch { }
        }
        return loaded.Dto;
    }

    private bool IsPlayerRecentlyActive()
    {
        if (!_isInteractive || _interactiveMenuOpen) return false;
        if (_leftDragging || _rightDragging || _pendingRawMouse.Magnitude > 0.05)
            return true;
        long lastInput = Interlocked.Read(ref _lastInteractiveInputTimestamp);
        if (lastInput <= 0) return false;
        double idleSeconds = (System.Diagnostics.Stopwatch.GetTimestamp() - lastInput) /
            (double)System.Diagnostics.Stopwatch.Frequency;
        // A mouse-look packet may already have been consumed by the render loop,
        // so retain a short quiet window before taking the world snapshot.
        return idleSeconds < 3.0;
    }

    private async void AutosaveTimer_Tick(object? sender, EventArgs e)
    {
        if (_loadingProject || _isBuildingCustomBlock || !_autosaveDirty || _autosaveInProgress) return;
        if (_isInteractive || Volatile.Read(ref _activeChunkBuildJobs) > 0) return;
        if (IsPlayerRecentlyActive() || _editTimer.IsEnabled ||
            _placeQueue.Count > 0 || _breakQueue.Count > 0 || _pendingRenderCells.Count > 0) return;
        if ((DateTime.UtcNow - _lastChangeTime).TotalSeconds < 12.0) return;

        _autosaveInProgress = true;
        string? manifestTemporaryPath = null;
        var newlyWrittenFiles = new List<string>();
        bool manifestCommitted = false;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            int snapshotRevision = _autosaveRevision;
            if (!CanContinueAutosave(snapshotRevision)) return;

            // Only dirty RLE chunk columns are copied. The first chunked save
            // creates a complete baseline; subsequent saves touch changed chunks only.
            IReadOnlyList<RleVoxelWorld.AutosaveChunkSnapshot> chunks =
                _voxels.CaptureAutosaveChunkSnapshots(includeAll: _autosaveChunkFiles is null);
            var updatedFiles = _autosaveChunkFiles is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(_autosaveChunkFiles, StringComparer.Ordinal);

            foreach (var chunk in chunks)
            {
                if (chunk.Spans.Length == 0)
                {
                    updatedFiles.Remove(chunk.Key);
                    continue;
                }

                string fileName = $"{chunk.Key}.{Guid.NewGuid():N}.json";
                string finalPath = Path.Combine(AutosaveChunksFolder, fileName);
                string tempPath = finalPath + ".tmp";
                newlyWrittenFiles.Add(finalPath);
                newlyWrittenFiles.Add(tempPath);
                var chunkFile = new AutosaveChunkFile
                {
                    Spans = chunk.Spans.Select(span => new AutosaveSpanDto
                    {
                        X = span.X, Z = span.Z, StartY = span.StartY,
                        Length = span.Length, BlockId = span.BlockId
                    }).ToList()
                };
                string chunkJson = JsonSerializer.Serialize(chunkFile, JsonOptions);
                await Task.Run(() =>
                {
                    Directory.CreateDirectory(AutosaveChunksFolder);
                    File.WriteAllText(tempPath, chunkJson);
                    File.Move(tempPath, finalPath, true);
                });
                updatedFiles[chunk.Key] = fileName;
                if (!CanContinueAutosave(snapshotRevision)) return;
            }

            var manifest = new AutosaveManifest
            {
                Metadata = CreateProjectDto(includeBlocks: false),
                ChunkFiles = updatedFiles
            };
            string manifestJson = await Task.Run(() => JsonSerializer.Serialize(manifest, JsonOptions));
            if (!CanContinueAutosave(snapshotRevision)) return;

            manifestTemporaryPath = AutosaveManifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string manifestWritePath = manifestTemporaryPath;
            await Task.Run(() =>
            {
                Directory.CreateDirectory(AppDataFolder);
                File.WriteAllText(manifestWritePath, manifestJson);
            });

            // The manifest is the commit point. Until this atomic rename, the
            // previous manifest continues to reference the previous complete chunks.
            if (CanContinueAutosave(snapshotRevision))
            {
                File.Move(manifestTemporaryPath, AutosaveManifestPath, true);
                manifestTemporaryPath = null;
                manifestCommitted = true;
                _autosaveChunkFiles = updatedFiles;
                _voxels.AcknowledgeAutosaveChunks(chunks);
                if (_autosaveRevision == snapshotRevision)
                    _autosaveDirty = false;

                CleanupAutosaveChunkFiles(updatedFiles);
            }

            if (AutoSaveStatus is not null)
                AutoSaveStatus.Text = _autosaveDirty ? "Unsaved changes" : "Saved locally";
        }
        catch (OperationCanceledException)
        {
            if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Unsaved changes";
        }
        catch (InvalidOperationException)
        {
            if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Unsaved changes";
        }
        catch
        {
            if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Auto-save unavailable";
        }
        finally
        {
            if (!manifestCommitted)
                foreach (string path in newlyWrittenFiles) { try { if (File.Exists(path)) File.Delete(path); } catch { } }
            if (manifestTemporaryPath is not null)
            {
                try { File.Delete(manifestTemporaryPath); } catch { }
            }
            _autosaveInProgress = false;
        }
    }

    private bool CanContinueAutosave(int expectedRevision)
    {
        return !_renderShutdown.IsCancellationRequested &&
            !_loadingProject && !_isBuildingCustomBlock && !_isInteractive &&
            expectedRevision == _autosaveRevision &&
            Volatile.Read(ref _activeChunkBuildJobs) == 0 &&
            !_editTimer.IsEnabled && _placeQueue.Count == 0 &&
            _breakQueue.Count == 0 && _pendingRenderCells.Count == 0 &&
            (DateTime.UtcNow - _lastChangeTime).TotalSeconds >= 12.0 &&
            !IsPlayerRecentlyActive();
    }

    private void ScheduleAutosave()
    {
        if (_loadingProject || _isBuildingCustomBlock) return;
        _autosaveDirty = true;
        _autosaveRevision++;
        _lastChangeTime = DateTime.UtcNow;
        if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Unsaved changes";
    }

    private async Task<bool> SaveProjectToAutosaveOnShutdownAsync(ProjectDto metadata)
    {
        if (_loadingProject || _isBuildingCustomBlock || string.IsNullOrWhiteSpace(_activeWorldId))
            return false;

        // Stop any earlier idle save from extending shutdown. Its cancellation check
        // leaves the previous manifest intact; this final commit captures the latest edits.
        while (_autosaveInProgress)
            await Task.Delay(10);

        _autosaveInProgress = true;
        var newFiles = new List<string>();
        string manifestTemporaryPath = AutosaveManifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool manifestCommitted = false;
        try
        {
            // Capture only dirty chunk columns (or the full baseline when no manifest
            // exists). This avoids cloning the entire RLE world just to save on exit.
            IReadOnlyList<RleVoxelWorld.AutosaveChunkSnapshot> chunks =
                _voxels.CaptureAutosaveChunkSnapshots(includeAll: _autosaveChunkFiles is null);
            var updatedFiles = _autosaveChunkFiles is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(_autosaveChunkFiles, StringComparer.Ordinal);
            var writes = new List<(RleVoxelWorld.AutosaveChunkSnapshot Chunk, string FinalPath, string TemporaryPath)>();

            foreach (RleVoxelWorld.AutosaveChunkSnapshot chunk in chunks)
            {
                if (chunk.Spans.Length == 0)
                {
                    updatedFiles.Remove(chunk.Key);
                    continue;
                }

                string fileName = $"{chunk.Key}.{Guid.NewGuid():N}.json";
                string finalPath = Path.Combine(AutosaveChunksFolder, fileName);
                string temporaryPath = finalPath + ".tmp";
                newFiles.Add(finalPath);
                newFiles.Add(temporaryPath);
                writes.Add((chunk, finalPath, temporaryPath));
                updatedFiles[chunk.Key] = fileName;
            }

            var manifest = new AutosaveManifest
            {
                Metadata = metadata,
                ChunkFiles = updatedFiles
            };

            // Chunk payloads and metadata are immutable before leaving the dispatcher.
            // The manifest rename is the single commit point for the complete save.
            await Task.Run(() =>
            {
                Directory.CreateDirectory(AutosaveChunksFolder);
                foreach (var write in writes)
                {
                    var chunkFile = new AutosaveChunkFile
                    {
                        Spans = write.Chunk.Spans.Select(span => new AutosaveSpanDto
                        {
                            X = span.X, Z = span.Z, StartY = span.StartY,
                            Length = span.Length, BlockId = span.BlockId
                        }).ToList()
                    };
                    File.WriteAllText(write.TemporaryPath, JsonSerializer.Serialize(chunkFile, JsonOptions));
                    File.Move(write.TemporaryPath, write.FinalPath, true);
                }

                string manifestJson = JsonSerializer.Serialize(manifest, JsonOptions);
                Directory.CreateDirectory(AppDataFolder);
                File.WriteAllText(manifestTemporaryPath, manifestJson);
                File.Move(manifestTemporaryPath, AutosaveManifestPath, true);
            });

            manifestCommitted = true;
            _autosaveChunkFiles = updatedFiles;
            _voxels.AcknowledgeAutosaveChunks(chunks);
            _autosaveDirty = false;
            if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Saved locally";
            await Task.Run(() => CleanupAutosaveChunkFiles(updatedFiles));
            return true;
        }
        catch
        {
            if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Auto-save unavailable";
            return manifestCommitted;
        }
        finally
        {
            if (!manifestCommitted)
            {
                await Task.Run(() =>
                {
                    foreach (string path in newFiles.Append(manifestTemporaryPath))
                    {
                        try { if (File.Exists(path)) File.Delete(path); } catch { }
                    }
                });
            }
            _autosaveInProgress = false;
        }
    }

    private void SaveProjectToAutosave()
    {
        if (_loadingProject || _isBuildingCustomBlock || !_autosaveDirty && File.Exists(AutosaveManifestPath)) return;
        try
        {
            IReadOnlyList<RleVoxelWorld.AutosaveChunkSnapshot> chunks =
                _voxels.CaptureAutosaveChunkSnapshots(includeAll: _autosaveChunkFiles is null);
            var updatedFiles = _autosaveChunkFiles is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(_autosaveChunkFiles, StringComparer.Ordinal);

            Directory.CreateDirectory(AutosaveChunksFolder);
            foreach (var chunk in chunks)
            {
                if (chunk.Spans.Length == 0)
                {
                    updatedFiles.Remove(chunk.Key);
                    continue;
                }

                string fileName = $"{chunk.Key}.{Guid.NewGuid():N}.json";
                string finalPath = Path.Combine(AutosaveChunksFolder, fileName);
                string temporaryChunkPath = finalPath + ".tmp";
                var chunkFile = new AutosaveChunkFile
                {
                    Spans = chunk.Spans.Select(span => new AutosaveSpanDto
                    {
                        X = span.X, Z = span.Z, StartY = span.StartY,
                        Length = span.Length, BlockId = span.BlockId
                    }).ToList()
                };
                File.WriteAllText(temporaryChunkPath, JsonSerializer.Serialize(chunkFile, JsonOptions));
                File.Move(temporaryChunkPath, finalPath, true);
                updatedFiles[chunk.Key] = fileName;
            }

            var manifest = new AutosaveManifest
            {
                Metadata = CreateProjectDto(includeBlocks: false),
                ChunkFiles = updatedFiles
            };
            string temporaryManifestPath = AutosaveManifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporaryManifestPath, JsonSerializer.Serialize(manifest, JsonOptions));
            File.Move(temporaryManifestPath, AutosaveManifestPath, true);

            _autosaveChunkFiles = updatedFiles;
            _voxels.AcknowledgeAutosaveChunks(chunks);
            _autosaveDirty = false;
            CleanupAutosaveChunkFiles(updatedFiles);
            if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Saved locally";
        }
        catch { if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Auto-save unavailable"; }
    }

    private void CleanupAutosaveChunkFiles(IReadOnlyDictionary<string, string> retainedFiles)
    {
        try
        {
            if (!Directory.Exists(AutosaveChunksFolder)) return;
            var retained = retainedFiles.Values.ToHashSet(StringComparer.Ordinal);
            foreach (string path in Directory.EnumerateFiles(AutosaveChunksFolder))
            {
                string name = Path.GetFileName(path);
                if (!name.EndsWith(".tmp", StringComparison.Ordinal) && retained.Contains(name)) continue;
                try { File.Delete(path); } catch { }
            }
        }
        catch { }
    }

    private sealed class AutosaveManifest
    {
        public ProjectDto Metadata { get; set; } = new();
        public Dictionary<string, string> ChunkFiles { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class AutosaveChunkFile
    {
        public List<AutosaveSpanDto> Spans { get; set; } = [];
    }

    private sealed class AutosaveSpanDto
    {
        public int X { get; set; }
        public int Z { get; set; }
        public int StartY { get; set; }
        public int Length { get; set; }
        public string BlockId { get; set; } = "";
    }

}

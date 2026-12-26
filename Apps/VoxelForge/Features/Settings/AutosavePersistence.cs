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

    /// <summary>A save of the world being read exists but could not be read.</summary>
    private bool _worldReadFailed;
    /// <summary>Entries the last load could not restore.</summary>
    private int _loadSkipped;
    /// <summary>A world whose saves could not be backed up is never written.</summary>
    private string _saveBlockedWorldId = "";

    private bool SavingBlocked => _saveBlockedWorldId.Length > 0 && _saveBlockedWorldId == _activeWorldId;

    /// <summary>Copies the active world's saves before anything can replace them.</summary>
    private void BackUpActiveWorld()
    {
        try
        {
            WorldBackup.Copy(ActiveWorldFolder);
            UnblockSaving();
            ShowStatus("World backup");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.WriteLine($"Backup failed: {exception}");
            _saveBlockedWorldId = _activeWorldId;
            ShowStatus("Not saving");
        }
    }

    /// <summary>The active world's saves are safe again: backed up or read completely.</summary>
    private void UnblockSaving()
    {
        if (_saveBlockedWorldId == _activeWorldId) _saveBlockedWorldId = "";
    }

    /// <summary>A world as read from disk. Reading changes nothing about the open world.</summary>
    private sealed record WorldRead(ProjectDto? Project, bool Failed, Dictionary<string, string>? ChunkFiles);

    private async Task<WorldRead> ReadLatestWorldStateAsync(string id, bool includeLegacy)
    {
        bool failed = false;
        string worldFilePath = WorldFilePath(id);
        string manifest = ManifestPathOf(id);
        bool hasWorldSnapshot = File.Exists(worldFilePath);
        DateTime worldSnapshotWriteUtc = hasWorldSnapshot
            ? File.GetLastWriteTimeUtc(worldFilePath)
            : DateTime.MinValue;

        bool hasAutosave = false;
        DateTime autosaveWriteUtc = DateTime.MinValue;
        if (File.Exists(manifest))
        {
            hasAutosave = true;
            autosaveWriteUtc = File.GetLastWriteTimeUtc(manifest);
        }
        else if (includeLegacy)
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
                if (includeLegacy)
                {
                    try { if (File.Exists(LegacyMigrationMarkerPath)) File.Delete(LegacyMigrationMarkerPath); } catch { }
                }
                return new WorldRead(snapshot, false, null);
            }
            catch
            {
                // A corrupt or incomplete snapshot must not hide a valid autosave.
                failed = true;
            }
        }

        WorldRead autosave = await ReadAutosaveAsync(id, includeLegacy);
        failed |= autosave.Failed;
        if (autosave.Project is not null) return autosave with { Failed = failed };

        if (hasWorldSnapshot)
        {
            try { return autosave with { Project = await Task.Run(() => ReadProjectFile(worldFilePath)), Failed = failed }; }
            catch { failed = true; }
        }

        return autosave with { Failed = failed };
    }

    private async Task<WorldRead> ReadAutosaveAsync(string id, bool allowLegacyMigration)
    {
        bool failed = false;
        string ownManifestPath = ManifestPathOf(id), ownChunksFolder = ChunksFolderOf(id);
        var loaded = await Task.Run(() =>
        {
            try
            {
                bool hasManifest = File.Exists(ownManifestPath);
                bool useLegacyManifest = !hasManifest && allowLegacyMigration && File.Exists(LegacyAutosaveManifestPath);
                bool hasLegacyJson = allowLegacyMigration && File.Exists(AutosavePath);
                string manifestPath = hasManifest ? ownManifestPath : LegacyAutosaveManifestPath;
                string chunksFolder = hasManifest ? ownChunksFolder : LegacyAutosaveChunksFolder;

                bool shouldReadManifest = hasManifest ||
                    (useLegacyManifest && (!hasLegacyJson || File.GetLastWriteTimeUtc(manifestPath) >= File.GetLastWriteTimeUtc(AutosavePath)));
                if (shouldReadManifest)
                {
                    var manifest = JsonSerializer.Deserialize<AutosaveManifest>(File.ReadAllText(manifestPath), JsonOptions);
                    if (manifest?.Metadata is not null && manifest.ChunkFiles is not null)
                    {
                        ProjectDto dto = manifest.Metadata;
                        dto.Blocks ??= [];
                        dto.MicroVoxelRegions ??= [];
                        if (!string.IsNullOrWhiteSpace(manifest.MicroVoxelRegionFile))
                        {
                            string regionFileName = manifest.MicroVoxelRegionFile;
                            if (Path.GetFileName(regionFileName) != regionFileName)
                                throw new InvalidDataException("Invalid autosave microvoxel-region filename.");
                            string regionPath = Path.Combine(chunksFolder, regionFileName);
                            if (!File.Exists(regionPath))
                                throw new InvalidDataException("The autosave microvoxel-region file is missing.");
                            using var regionStream = new FileStream(regionPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                            dto.MicroVoxelRegions = MicroVoxelRegionPersistenceBinaryCodec.ReadSidecar(regionStream).ToList();
                        }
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
                                if ((long)dto.Blocks.Count + span.Length > WorldLimits.MaxLoadBlocks)
                                    throw new InvalidDataException("The autosave contains too many blocks.");
                                for (int offset = 0; offset < span.Length; offset++)
                                    dto.Blocks.Add(new BlockDto { X = span.X, Y = checked(span.StartY + offset), Z = span.Z, Id = span.BlockId });
                            }
                        }
                        return (Dto: dto, Files: hasManifest ? manifest.ChunkFiles : null);
                    }
                    failed = true;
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
                failed = true;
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

        if (allowLegacyMigration)
        {
            try { if (File.Exists(LegacyMigrationMarkerPath)) File.Delete(LegacyMigrationMarkerPath); } catch { }
        }
        return new WorldRead(loaded.Dto, failed,
            loaded.Files is null ? null : new Dictionary<string, string>(loaded.Files, StringComparer.Ordinal));
    }

    private async void AutosaveTimer_Tick(object? sender, EventArgs e) => await RunAutosaveAsync();

    private void BeginAutosaveBatch() => _autosaveBatchGate.Begin();

    private void EndAutosaveBatch()
    {
        if (_autosaveBatchGate.End())
            QueueAutosaveCommit();
    }

    private void BeginPointerAutosaveBatch()
    {
        if (_pointerAutosaveBatchActive) return;
        BeginAutosaveBatch();
        _pointerAutosaveBatchActive = true;
    }

    private void EndPointerAutosaveBatch()
    {
        if (!_pointerAutosaveBatchActive) return;
        _pointerAutosaveBatchActive = false;
        EndAutosaveBatch();
    }

    private void ScheduleAutosave()
    {
        if (_exitPersistenceDisabled || _loadingProject || _isBuildingCustomBlock || !_editorStateInitialized)
            return;
        if (SavingBlocked)
        {
            if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Not saving";
            return;
        }

        _autosaveDirty = true;
        _autosaveRevision++;
        _lastChangeTime = DateTime.UtcNow;
        if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Unsaved changes";

        if (_autosaveBatchGate.RequestSave())
            QueueAutosaveCommit();
    }

    private void QueueAutosaveCommit()
    {
        if (_exitPersistenceDisabled || _autosaveShutdown.IsCancellationRequested ||
            _autosaveDispatchPending || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        _autosaveDispatchPending = true;
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(async () =>
            {
                _autosaveDispatchPending = false;
                if (_exitPersistenceDisabled || _autosaveShutdown.IsCancellationRequested ||
                    _autosaveBatchGate.IsBatchActive)
                    return;

                await RunAutosaveAsync();
            }));
        }
        catch (InvalidOperationException)
        {
            _autosaveDispatchPending = false;
        }
    }

    private void DisablePersistenceForExit()
    {
        if (_exitPersistenceDisabled) return;
        _exitPersistenceDisabled = true;
        _autosaveTimer.Stop();
        _settingsSaveTimer.Stop();
        _autosaveShutdown.Cancel();
    }

    private async Task RunAutosaveAsync()
    {
        if (_exitPersistenceDisabled || _autosaveShutdown.IsCancellationRequested ||
            _autosaveBatchGate.IsBatchActive || _autosaveInProgress || SavingBlocked)
            return;

        _autosaveInProgress = true;
        try
        {
            CancellationToken cancellationToken = _autosaveShutdown.Token;
            while (_autosaveDirty && !_loadingProject && !_isBuildingCustomBlock &&
                !_exitPersistenceDisabled && !_autosaveBatchGate.IsBatchActive &&
                !cancellationToken.IsCancellationRequested)
                await CommitAutosaveAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (_autosaveShutdown.IsCancellationRequested)
        {
            // Exit cancels uncommitted writes. No replacement save is started during shutdown.
        }
        catch
        {
            if (!_exitPersistenceDisabled && AutoSaveStatus is not null)
            {
                AutoSaveStatus.Text = "Save failed";
                ShowStatus("Save failed"); // the page with AutoSaveStatus is usually closed
            }
        }
        finally { _autosaveInProgress = false; }
    }

    private async Task CommitAutosaveAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int revision = _autosaveRevision;
        string chunksFolder = AutosaveChunksFolder;
        string manifestPath = AutosaveManifestPath;
        IReadOnlyList<RleVoxelWorld.AutosaveChunkSnapshot> chunks =
            _voxels.CaptureAutosaveChunkSnapshots(includeAll: _autosaveChunkFiles is null);
        var files = _autosaveChunkFiles is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(_autosaveChunkFiles, StringComparer.Ordinal);
        ProjectDto metadata = CreateProjectDto(includeBlocks: false);
        MicroVoxelRegionArchiveRecord[] microVoxelRegions =
            metadata.MicroVoxelRegions?.ToArray() ?? Array.Empty<MicroVoxelRegionArchiveRecord>();
        // Keep the potentially large descriptor archive out of the JSON manifest;
        // the manifest references one immutable sidecar and remains the commit point.
        metadata.MicroVoxelRegions = [];

        await Task.Run(
            () => WriteAutosave(chunksFolder, manifestPath, chunks, files, metadata,
                microVoxelRegions, cancellationToken),
            cancellationToken);

        // Do not re-check cancellation after the writer returns: it may have
        // atomically committed the manifest just before cancellation arrived.
        // Publish that committed file map and acknowledge the same chunk snapshot.
        if (manifestPath != AutosaveManifestPath) return;
        _autosaveChunkFiles = files;
        _voxels.AcknowledgeAutosaveChunks(chunks);
        if (revision != _autosaveRevision) return;
        _autosaveDirty = false;
        if (AutoSaveStatus is not null) AutoSaveStatus.Text = "Saved locally";
    }

    private void WriteAutosave(
        string chunksFolder, string manifestPath,
        IReadOnlyList<RleVoxelWorld.AutosaveChunkSnapshot> chunks,
        Dictionary<string, string> files, ProjectDto metadata,
        IReadOnlyList<MicroVoxelRegionArchiveRecord> microVoxelRegions,
        CancellationToken cancellationToken)
    {
        var uncommittedChunkPaths = new List<string>();
        string temporaryPath = manifestPath + ".tmp";
        try
        {
            Directory.CreateDirectory(chunksFolder);
            foreach (RleVoxelWorld.AutosaveChunkSnapshot chunk in chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (chunk.Spans.Length == 0)
                {
                    files.Remove(chunk.Key);
                    continue;
                }

                string fileName = $"{chunk.Key}.{Guid.NewGuid():N}.json";
                string chunkPath = Path.Combine(chunksFolder, fileName);
                // Track the path before writing so a canceled/failed partial file is removed.
                uncommittedChunkPaths.Add(chunkPath);
                var chunkFile = new AutosaveChunkFile
                {
                    Spans = chunk.Spans.Select(span => new AutosaveSpanDto
                    {
                        X = span.X, Z = span.Z, StartY = span.StartY,
                        Length = span.Length, BlockId = span.BlockId
                    }).ToList()
                };
                File.WriteAllText(chunkPath, JsonSerializer.Serialize(chunkFile, JsonOptions));
                files[chunk.Key] = fileName;
            }

            cancellationToken.ThrowIfCancellationRequested();
            string? microVoxelRegionFile = null;
            if (microVoxelRegions.Count > 0)
            {
                microVoxelRegionFile = $"microvoxels.{Guid.NewGuid():N}.bin";
                string regionPath = Path.Combine(chunksFolder, microVoxelRegionFile);
                uncommittedChunkPaths.Add(regionPath);
                using var regionStream = new FileStream(regionPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                MicroVoxelRegionPersistenceBinaryCodec.WriteSidecar(
                    regionStream, microVoxelRegions, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }

            var manifest = new AutosaveManifest
            {
                Metadata = metadata,
                ChunkFiles = files,
                MicroVoxelRegionFile = microVoxelRegionFile
            };
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(manifest, JsonOptions));
            cancellationToken.ThrowIfCancellationRequested();

            // The manifest is the commit point. Before this move, the prior manifest
            // remains authoritative and newly written chunks are safe to discard.
            File.Move(temporaryPath, manifestPath, true);
            uncommittedChunkPaths.Clear();
            CleanupAutosaveChunkFiles(chunksFolder, files, microVoxelRegionFile);
        }
        finally
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch { }
            foreach (string path in uncommittedChunkPaths)
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { }
            }
        }
    }

    private async Task FlushAutosaveAsync()
    {
        if (_exitPersistenceDisabled) return;
        while (_autosaveBatchGate.IsBatchActive && !_exitPersistenceDisabled)
            await Task.Delay(10);
        while (_autosaveInProgress && !_exitPersistenceDisabled)
            await Task.Delay(10);
        if (!_exitPersistenceDisabled)
            await RunAutosaveAsync();
    }

    private void CleanupAutosaveChunkFiles(
        string chunksFolder,
        IReadOnlyDictionary<string, string> retainedFiles,
        string? retainedMicroVoxelRegionFile = null)
    {
        try
        {
            if (!Directory.Exists(chunksFolder)) return;
            var retained = retainedFiles.Values.ToHashSet(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(retainedMicroVoxelRegionFile))
                retained.Add(retainedMicroVoxelRegionFile);
            foreach (string path in Directory.EnumerateFiles(chunksFolder))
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
        public string? MicroVoxelRegionFile { get; set; }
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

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
    private void UpdateActiveStrokePreview()
    {
        // Placement strokes remain previews until the pointer is released.
        EditResult edit = ResolveStrokeEdit();
        ShowEditPreview(edit.Cells, aimed: null, placingBlock: _strokeIsPlacement);
        if (_isInteractive)
            CoordinatesLabel.Text = $"{(_strokeIsPlacement ? "Place" : "Break")} {edit.Cells.Count:N0}";
    }


    private void UpdateSmallPlaceStrokePreview()
    {
        var cells = new HashSet<MicroCell>(_smallPlaceStrokeCells.Where(CanPlaceMicro));
        ShowMicroPreview(cells);
        CoordinatesLabel.Text = $"Place {cells.Count:N0}";
    }

    private void CancelConnectedPreviewRequest()
    {
        if (_connectedPreviewCancellation is null &&
            _connectedPreviewPendingSeed is null &&
            _connectedPreviewPendingSourceId is null)
            return;

        _connectedPreviewGeneration++;
        CancellationTokenSource? cancellation = _connectedPreviewCancellation;
        _connectedPreviewCancellation = null;
        _connectedPreviewPendingSeed = null;
        _connectedPreviewPendingRevision = -1;
        _connectedPreviewPendingSourceId = null;
        cancellation?.Cancel();
    }

    private void UpdateConnectedGroupPreview(Cell seed)
    {
        if (!_voxels.TryGetValue(seed, out BlockDefinition? source) || source is null)
        {
            CancelConnectedPreviewRequest();
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
            return;
        }

        // Snapshot cloning is synchronous because the live RLE world is UI-owned.
        // Reuse the current worker request while the pointer moves over the same
        // block type and world revision; the worker verifies that its component
        // contains the latest hovered seed before publishing the outline.
        if (_connectedPreviewCancellation is not null &&
            BuildInteractionRules.ShouldReuseConnectedPreviewRequest(
                _connectedPreviewPendingRevision, _voxelRevision,
                _connectedPreviewPendingSourceId, source.Id))
        {
            _connectedPreviewPendingSeed = seed;
            CoordinatesLabel.Text = "Scanning";
            ModeLabelText(false);
            return;
        }

        if (_connectedPreviewCancellation is not null ||
            _connectedPreviewPendingSeed is not null)
            CancelConnectedPreviewRequest();

        string signature = $"connected-group:{source.Id}|{_voxelRevision}";
        if (_connectedPreviewRevision == _voxelRevision &&
            _connectedPreviewSourceId == source.Id &&
            _connectedPreviewCells.Contains(seed))
        {
            if (signature != _lastPreviewSignature)
            {
                var cached = new ConnectedComponentResult(
                    _connectedPreviewCells,
                    _connectedPreviewMinX, _connectedPreviewMinY, _connectedPreviewMinZ,
                    _connectedPreviewMaxX, _connectedPreviewMaxY, _connectedPreviewMaxZ);
                StartConnectedGroupPreviewBuild(seed, source.Id, _voxelRevision, null, cached, clearCurrentGeometry: false);
            }
            CoordinatesLabel.Text = $"{_connectedPreviewCells.Count:N0} blocks";
            ModeLabelText(_connectedPreviewCells.Count > 0);
            return;
        }

        RleVoxelWorld.Snapshot snapshot = _voxels.CaptureSnapshot();
        if (!snapshot.TryGetValue(seed, out BlockDefinition? snapshotSource) ||
            snapshotSource is null || snapshotSource.Id != source.Id)
        {
            CancelConnectedPreviewRequest();
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
            return;
        }

        StartConnectedGroupPreviewBuild(seed, source.Id, _voxelRevision, snapshot, null, clearCurrentGeometry: true);
        CoordinatesLabel.Text = "Scanning";
        ModeLabelText(false);
    }

    private void StartConnectedGroupPreviewBuild(
        Cell seed,
        string sourceId,
        long revision,
        RleVoxelWorld.Snapshot? snapshot,
        ConnectedComponentResult? cachedComponent,
        bool clearCurrentGeometry)
    {
        CancelConnectedPreviewRequest();
        var cancellation = new CancellationTokenSource();
        long generation = ++_connectedPreviewGeneration;
        _connectedPreviewCancellation = cancellation;
        _connectedPreviewPendingSeed = seed;
        _connectedPreviewPendingRevision = revision;
        _connectedPreviewPendingSourceId = sourceId;
        if (clearCurrentGeometry)
        {
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
        }
        _ = BuildConnectedGroupPreviewAsync(
            seed, sourceId, revision, generation, snapshot, cachedComponent, cancellation);
    }

    private async Task BuildConnectedGroupPreviewAsync(
        Cell seed,
        string sourceId,
        long revision,
        long generation,
        RleVoxelWorld.Snapshot? snapshot,
        ConnectedComponentResult? cachedComponent,
        CancellationTokenSource cancellation)
    {
        CancellationToken token = cancellation.Token;
        try
        {
            ConnectedComponentResult component = cachedComponent ??
                await Task.Run(
                    () => ResolveConnectedComponent(snapshot!, seed, sourceId, token), token)
                    .ConfigureAwait(false);

            Cell? retrySeed = null;
            bool componentMatchesCurrentHover = await Dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested ||
                    generation != _connectedPreviewGeneration ||
                    revision != _voxelRevision ||
                    _connectedPreviewPendingRevision != revision ||
                    _connectedPreviewPendingSourceId != sourceId ||
                    _connectedPreviewPendingSeed is not Cell pendingSeed)
                    return false;

                if (component.Cells.Contains(pendingSeed))
                    return true;

                retrySeed = pendingSeed;
                if (ReferenceEquals(_connectedPreviewCancellation, cancellation))
                {
                    _connectedPreviewCancellation = null;
                    _connectedPreviewPendingSeed = null;
                    _connectedPreviewPendingRevision = -1;
                    _connectedPreviewPendingSourceId = null;
                }
                return false;
            }, DispatcherPriority.Render).Task.ConfigureAwait(false);

            if (!componentMatchesCurrentHover)
            {
                if (retrySeed is Cell nextSeed)
                    await Dispatcher.InvokeAsync(
                        () => UpdateConnectedGroupPreview(nextSeed),
                        DispatcherPriority.Render).Task.ConfigureAwait(false);
                return;
            }

            (PreviewColor line, PreviewView view) = await Dispatcher.InvokeAsync(
                () => (PreviewLineColor(PreviewValidColor), CurrentPreviewView()),
                DispatcherPriority.Render).Task.ConfigureAwait(false);

            (PreviewEdge[] edges, float[] built) = await Task.Run(() =>
            {
                PreviewEdge[] outline = PreviewMesh.Outline(component.Cells, line, cancellationToken: token).ToArray();
                return (outline, PreviewMesh.Build(outline, [], view));
            }, token).ConfigureAwait(false);

            Cell? retryAfterBuild = null;
            await Dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested ||
                    generation != _connectedPreviewGeneration ||
                    revision != _voxelRevision ||
                    _connectedPreviewPendingRevision != revision ||
                    _connectedPreviewPendingSourceId != sourceId ||
                    _connectedPreviewPendingSeed is not Cell pendingSeed)
                    return;

                if (!component.Cells.Contains(pendingSeed))
                {
                    retryAfterBuild = pendingSeed;
                    if (ReferenceEquals(_connectedPreviewCancellation, cancellation))
                    {
                        _connectedPreviewCancellation = null;
                        _connectedPreviewPendingSeed = null;
                        _connectedPreviewPendingRevision = -1;
                        _connectedPreviewPendingSourceId = null;
                    }
                    return;
                }

                _connectedPreviewCells = component.Cells;
                _connectedPreviewMinX = component.MinX;
                _connectedPreviewMinY = component.MinY;
                _connectedPreviewMinZ = component.MinZ;
                _connectedPreviewMaxX = component.MaxX;
                _connectedPreviewMaxY = component.MaxY;
                _connectedPreviewMaxZ = component.MaxZ;
                _connectedPreviewSourceId = sourceId;
                _connectedPreviewRevision = revision;
                if (ReferenceEquals(_connectedPreviewCancellation, cancellation))
                {
                    _connectedPreviewCancellation = null;
                    _connectedPreviewPendingSeed = null;
                    _connectedPreviewPendingRevision = -1;
                    _connectedPreviewPendingSourceId = null;
                }
                _lastPreviewSignature = $"connected-group:{sourceId}|{revision}";
                SetPreviewGeometry(edges, built: built, builtFor: view);
                CoordinatesLabel.Text = $"{_connectedPreviewCells.Count:N0} blocks";
                ModeLabelText(_connectedPreviewCells.Count > 0);
            }, DispatcherPriority.Render).Task.ConfigureAwait(false);

            if (retryAfterBuild is Cell retry)
                await Dispatcher.InvokeAsync(
                    () => UpdateConnectedGroupPreview(retry),
                    DispatcherPriority.Render).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.WriteLine($"Connected preview failed: {exception}");
            try
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (generation == _connectedPreviewGeneration)
                    {
                        _connectedPreviewPendingSeed = null;
                        _connectedPreviewPendingRevision = -1;
                        _connectedPreviewPendingSourceId = null;
                        ShowStatus("Preview failed");
                    }
                }, DispatcherPriority.Background).Task.ConfigureAwait(false);
            }
            catch (InvalidOperationException) { }
        }
        finally
        {
            if (ReferenceEquals(_connectedPreviewCancellation, cancellation))
            {
                _connectedPreviewCancellation = null;
                _connectedPreviewPendingSeed = null;
                _connectedPreviewPendingRevision = -1;
                _connectedPreviewPendingSourceId = null;
            }
            cancellation.Dispose();
        }
    }
}

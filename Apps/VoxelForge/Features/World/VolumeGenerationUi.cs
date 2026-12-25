using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private const long VolumeGenerationSafetyReserveBytes = 128L * 1024L * 1024L;

    private void InitializeVolumeGenerationUi()
    {
        GenerateMaterialBox.ItemsSource = _blocks
            .Where(block => !block.IsDeleted)
            .OrderBy(block => block.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        GenerateMaterialBox.SelectedItem = SelectedBlock;
        GenerateCustomShapeHint.Visibility = Visibility.Collapsed;
        UpdateGenerateOccupancyLabel();
        UpdateVolumeGenerationPreflightDisplay();
        UpdateVolumeGenerationControls();
    }

    private void GenerateOptions_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || _isGeneratingVolume) return;
        UpdateGeneratePatternHint();
        UpdateVolumeGenerationPreflightDisplay();
    }

    private void GenerateOccupancy_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || _isGeneratingVolume) return;
        UpdateGenerateOccupancyLabel();
        UpdateVolumeGenerationPreflightDisplay();
    }

    private void GeneratePreflight_Click(object sender, RoutedEventArgs e)
    {
        UpdateVolumeGenerationPreflightDisplay(showStatus: true);
    }

    private void UpdateGeneratePatternHint()
    {
        string pattern = GetSelectedGenerationPatternTag();
        GenerateCustomShapeHint.Visibility =
            pattern == "repeated" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateGenerateOccupancyLabel()
    {
        if (GenerateOccupancyValueLabel is null || GenerateOccupancySlider is null) return;
        double percent = GenerateOccupancySlider.Value / 100.0;
        GenerateOccupancyValueLabel.Text = percent.ToString("0.#", CultureInfo.CurrentCulture) + "%";
    }

    private string GetSelectedGenerationPatternTag() =>
        (GeneratePatternBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "solid";

    private bool TryBuildVolumeGenerationRequest(
        out VolumeGenerationRequest request,
        out VolumeGenerationEstimate estimate,
        out VolumeGenerationPattern pattern,
        out VolumeGenerationPatternTemplate? repeatedPattern,
        out MicroVoxelRegionBounds bounds,
        out string error)
    {
        request = null!;
        estimate = default;
        pattern = VolumeGenerationPattern.Solid;
        repeatedPattern = null;
        bounds = default;
        error = "";

        if (!TryParseInt(GenerateOriginXBox.Text, out int originX) ||
            !TryParseInt(GenerateOriginYBox.Text, out int originY) ||
            !TryParseInt(GenerateOriginZBox.Text, out int originZ))
        {
            error = "Origin X, Y, and Z must be signed 32-bit integers.";
            return false;
        }

        if (!TryParsePositiveLong(GenerateWidthBox.Text, out long width) ||
            !TryParsePositiveLong(GenerateHeightBox.Text, out long height) ||
            !TryParsePositiveLong(GenerateDepthBox.Text, out long depth))
        {
            error = "Width, height, and depth must be positive whole numbers.";
            return false;
        }

        if (!TryParseInt(GenerateSeedBox.Text, out int seed))
        {
            error = "The procedural seed must be a signed 32-bit integer.";
            return false;
        }

        if (GenerateMaterialBox.SelectedItem is not BlockDefinition materialBlock ||
            materialBlock.IsDeleted)
        {
            error = "Select a valid material before generating.";
            return false;
        }

        ushort materialId;
        try
        {
            materialId = _materials.GetId(materialBlock);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            error = "The selected material is not registered in the current world.";
            return false;
        }

        switch (GetSelectedGenerationPatternTag())
        {
            case "solid":
                pattern = VolumeGenerationPattern.Solid;
                break;
            case "hollow":
                pattern = VolumeGenerationPattern.HollowShell;
                break;
            case "repeated":
                pattern = VolumeGenerationPattern.RepeatedCustomShape;
                try
                {
                    repeatedPattern = BuildSelectedCustomShapeTemplate(materialBlock, out int repeatedOccupiedCount);
                    int basisPoints = (int)Math.Clamp(
                        Math.Ceiling(repeatedOccupiedCount * 10_000.0 / MicroVoxelRegionDescriptor.PatternCellCount),
                        1, 10_000);
                    request = new VolumeGenerationRequest(
                        originX, originY, originZ, width, height, depth,
                        pattern, materialId, seed, basisPoints);
                }
                catch (Exception exception) when (
                    exception is ArgumentException or InvalidOperationException or InvalidDataException)
                {
                    error = exception.Message;
                    return false;
                }
                break;
            case "procedural":
                pattern = VolumeGenerationPattern.ProceduralMask;
                break;
            default:
                error = "Select a supported generation pattern.";
                return false;
        }

        if (request is null)
        {
            int occupancyBasisPoints = pattern switch
            {
                VolumeGenerationPattern.Solid => VolumeGenerationRequest.MaximumOccupancyEstimateBasisPoints,
                VolumeGenerationPattern.HollowShell => EstimateHollowShellOccupancyBasisPoints(width, height, depth),
                VolumeGenerationPattern.ProceduralMask =>
                    (int)Math.Clamp(Math.Round(GenerateOccupancySlider.Value), 0, 10_000),
                _ => VolumeGenerationRequest.MaximumOccupancyEstimateBasisPoints
            };

            try
            {
                request = new VolumeGenerationRequest(
                    originX, originY, originZ, width, height, depth,
                    pattern, materialId, seed, occupancyBasisPoints);
            }
            catch (Exception exception) when (exception is ArgumentException or OverflowException)
            {
                error = exception.Message;
                return false;
            }
        }

        try
        {
            estimate = VolumeGenerationPreflight.Estimate(request);
            long maxX = checked((long)originX + width - 1L);
            long maxY = checked((long)originY + height - 1L);
            long maxZ = checked((long)originZ + depth - 1L);
            bounds = new MicroVoxelRegionBounds(
                originX, originY, originZ,
                checked((int)maxX), checked((int)maxY), checked((int)maxZ));
            bounds.Validate();
        }
        catch (Exception exception) when (
            exception is ArgumentException or OverflowException or InvalidOperationException)
        {
            error = exception.Message;
            return false;
        }

        if (estimate.EstimatedOccupiedPositionCount == 0)
            return true;

        if (bounds.MinY < 0 || (long)bounds.MaxY >= (long)WorldHeight * MicroVoxelRegionStore.PageEdge)
        {
            error = $"Generated Y must remain within the current world height (0 to {WorldHeight * 16 - 1} microvoxels).";
            return false;
        }

        long horizontalLimit = (long)MaxHorizontalBlockCoordinate * MicroVoxelRegionStore.PageEdge;
        if (Math.Abs((long)bounds.MinX) > horizontalLimit ||
            Math.Abs((long)bounds.MaxX) > horizontalLimit ||
            Math.Abs((long)bounds.MinZ) > horizontalLimit ||
            Math.Abs((long)bounds.MaxZ) > horizontalLimit)
        {
            error = "The generated region exceeds the current horizontal world boundary.";
            return false;
        }

        if (_smallVoxels.IntersectsCompressedRegion(bounds))
        {
            error = "The generated region overlaps an existing compressed microvoxel region. Choose a disjoint volume.";
            return false;
        }

        if (_smallVoxels.HasMaterializedPageIn(bounds))
        {
            error = "The generated region overlaps an existing materialized 16³ microvoxel page. Choose a disjoint volume.";
            return false;
        }

        foreach (KeyValuePair<Cell, BlockDefinition> pair in _voxels)
        {
            Cell cell = pair.Key;
            long minX = (long)cell.X * MicroVoxelRegionStore.PageEdge;
            long minY = (long)cell.Y * MicroVoxelRegionStore.PageEdge;
            long minZ = (long)cell.Z * MicroVoxelRegionStore.PageEdge;
            var blockBounds = new MicroVoxelRegionBounds(
                checked((int)minX), checked((int)minY), checked((int)minZ),
                checked((int)(minX + 15L)), checked((int)(minY + 15L)), checked((int)(minZ + 15L)));
            if (bounds.Intersects(blockBounds))
            {
                error = $"The generated region intersects the existing block at ({cell.X}, {cell.Y}, {cell.Z}). Choose an empty volume.";
                return false;
            }
        }

        return true;
    }

    private VolumeGenerationPatternTemplate BuildSelectedCustomShapeTemplate(
        BlockDefinition fallbackMaterial,
        out int occupiedCount)
    {
        BlockDefinition source = SelectedBlock;
        if (source.CustomShapeVoxels is not { Length: MicroVoxelRegionDescriptor.PatternCellCount } shape)
            throw new InvalidOperationException(
                "Repeated custom shape requires a selected custom block with a saved 16³ shape.");

        byte[]? paletteIndexes = source.CustomShapeMaterials;
        string[]? paletteBlockIds = source.CustomShapeColorIds;
        var occupancy = new ulong[MicroVoxelRegionDescriptor.PatternWordCount];
        var materials = new ushort[MicroVoxelRegionDescriptor.PatternCellCount];
        ushort fallbackId = _materials.GetId(fallbackMaterial);
        occupiedCount = 0;

        for (int index = 0; index < shape.Length; index++)
        {
            if (!shape[index]) continue;
            ushort cellMaterial = fallbackId;
            if (paletteIndexes is { Length: MicroVoxelRegionDescriptor.PatternCellCount } &&
                paletteBlockIds is { Length: > 0 })
            {
                int paletteIndex = paletteIndexes[index];
                if ((uint)paletteIndex < (uint)paletteBlockIds.Length &&
                    _materials.TryGetId(paletteBlockIds[paletteIndex], out ushort paletteMaterial))
                    cellMaterial = paletteMaterial;
            }

            occupancy[index >> 6] |= 1UL << (index & 63);
            materials[index] = cellMaterial;
            occupiedCount++;
        }

        if (occupiedCount == 0)
            throw new InvalidOperationException("The selected custom block has no occupied shape cells.");

        return new VolumeGenerationPatternTemplate(occupancy, materials);
    }

    private static int EstimateHollowShellOccupancyBasisPoints(long width, long height, long depth)
    {
        double logical = (double)width * height * depth;
        double interior = (double)Math.Max(0L, width - 2L) *
                         Math.Max(0L, height - 2L) *
                         Math.Max(0L, depth - 2L);
        if (logical <= 0 || !double.IsFinite(logical)) return 10_000;
        return (int)Math.Clamp(Math.Ceiling((logical - interior) * 10_000.0 / logical), 1, 10_000);
    }

    private void UpdateVolumeGenerationPreflightDisplay(bool showStatus = false)
    {
        if (GenerateEstimateLabel is null || _isGeneratingVolume) return;
        UpdateGeneratePatternHint();

        if (!TryBuildVolumeGenerationRequest(
            out VolumeGenerationRequest request,
            out VolumeGenerationEstimate estimate,
            out VolumeGenerationPattern pattern,
            out _,
            out _,
            out string error))
        {
            GenerateEstimateLabel.Text = "Preflight rejected: " + error;
            GenerateStartButton.IsEnabled = false;
            GenerateMemoryStatusLabel.Text = "Start is disabled until the request is valid and disjoint from current world data.";
            if (showStatus) ShowStatus("Generation preflight: " + error);
            return;
        }

        bool emptyOutput = estimate.EstimatedOccupiedPositionCount == 0;
        bool proceduralUniform =
            pattern == VolumeGenerationPattern.ProceduralMask &&
            request.OccupancyEstimateBasisPoints == VolumeGenerationRequest.MaximumOccupancyEstimateBasisPoints;
        bool compressedOutput = pattern is VolumeGenerationPattern.Solid or VolumeGenerationPattern.RepeatedCustomShape ||
            proceduralUniform;
        long retainedPayloadBytes = emptyOutput ? 0 :
            compressedOutput
                ? pattern == VolumeGenerationPattern.RepeatedCustomShape
                    ? (long)MicroVoxelRegionDescriptor.PatternWordCount * sizeof(ulong) +
                      (long)MicroVoxelRegionDescriptor.PatternCellCount * sizeof(ushort)
                    : 128L
                : estimate.CurrentPagePayloadUpperBoundBytes;

        long safeMemoryBytes = Math.Max(
            0,
            MemoryBudget.TotalLimitBytes - MemoryBudget.TotalBytes - VolumeGenerationSafetyReserveBytes);
        bool withinMemoryBudget = emptyOutput || compressedOutput || retainedPayloadBytes <= safeMemoryBytes;

        GenerateEstimateLabel.Text =
            $"Logical positions: {estimate.LogicalPositionCount:N0}\n" +
            $"Estimated occupied: {estimate.EstimatedOccupiedPositionCount:N0}\n" +
            $"Page-edge resolution: {VolumeGenerationPreflight.PageEdge}³ microvoxels\n" +
            $"Bounding 16³ pages: {estimate.BoundingPageCount:N0}\n" +
            $"Worst-case allocated pages: {estimate.MaximumAllocatedPageCount:N0}\n" +
            $"Retained payload upper bound: {FormatVolumeBytes(retainedPayloadBytes)}\n" +
            $"Page payload if fully materialized: {FormatVolumeBytes(estimate.CurrentPagePayloadUpperBoundBytes)}\n" +
            (emptyOutput
                ? "Storage path: no occupied cells are expected; the world remains unchanged.\n"
                : compressedOutput
                    ? "Storage path: one compressed descriptor; page materialization is deferred.\n"
                    : "Storage path: bounded 16³ page batches.\n") +
            "Estimate excludes undo metadata, render residency, and runtime/object overhead.";

        GenerateMemoryStatusLabel.Text = withinMemoryBudget
            ? $"Memory preflight: within current headroom ({FormatVolumeBytes(safeMemoryBytes)} available after safety reserve)."
            : $"Memory preflight: blocked. Page payload estimate exceeds current safe headroom ({FormatVolumeBytes(safeMemoryBytes)}). Reduce dimensions or occupancy.";

        GenerateStartButton.IsEnabled = withinMemoryBudget;
        if (showStatus)
            ShowStatus(withinMemoryBudget
                ? $"Preflight passed · {estimate.LogicalPositionCount:N0} logical positions."
                : "Generation blocked by the current memory estimate.");
    }

    private async void GenerateStart_Click(object sender, RoutedEventArgs e)
    {
        if (_isGeneratingVolume) return;
        if (_isInteractive)
        {
            ShowStatus("Switch to Spectate before starting volume generation.");
            return;
        }
        await RunVolumeGenerationAsync();
    }

    private async Task RunVolumeGenerationAsync()
    {
        if (!TryBuildVolumeGenerationRequest(
            out VolumeGenerationRequest request,
            out VolumeGenerationEstimate estimate,
            out VolumeGenerationPattern pattern,
            out VolumeGenerationPatternTemplate? repeatedPattern,
            out _,
            out string error))
        {
            GenerateEstimateLabel.Text = "Preflight rejected: " + error;
            ShowStatus("Generation preflight: " + error);
            UpdateVolumeGenerationPreflightDisplay();
            return;
        }

        UpdateVolumeGenerationPreflightDisplay();
        if (!GenerateStartButton.IsEnabled) return;

        int pagesPerBatch = (GeneratePagesPerBatchBox.SelectedItem as ComboBoxItem)?.Tag is string pagesTag &&
                            int.TryParse(pagesTag, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPages)
            ? parsedPages : 2;
        if (!int.TryParse(GenerateInFlightMiBBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int requestedMiB) ||
            requestedMiB < 1 || requestedMiB > 1024)
        {
            ShowStatus("In-flight memory limit must be between 1 and 1,024 MiB.");
            return;
        }

        long minimumBatchBytes = checked((long)pagesPerBatch * VolumeGenerationPreflight.PayloadBytesPerPage);
        long requestedBytes = checked((long)requestedMiB * 1024L * 1024L);
        long governorLimit = Math.Max(minimumBatchBytes, MemoryBudget.TotalLimitBytes / 32L);
        long inFlightBytes = Math.Min(requestedBytes, governorLimit);
        if (inFlightBytes < minimumBatchBytes)
        {
            ShowStatus("In-flight memory limit cannot fit one configured batch.");
            return;
        }

        var options = new VolumeGenerationOptions(pagesPerBatch, inFlightBytes);
        VolumeGenerationLease lease = _volumeGenerationGate.BeginGeneration();
        VolumeGenerationMetrics metrics = _activeVolumeGenerationMetrics = new();
        VolumeGenerationCommitScope? scope = null;
        _activeVolumeGenerationLease = lease;
        _volumeGenerationTotalPages =
            pattern is VolumeGenerationPattern.Solid or VolumeGenerationPattern.RepeatedCustomShape ||
            (pattern == VolumeGenerationPattern.ProceduralMask &&
             request.OccupancyEstimateBasisPoints is 0 or VolumeGenerationRequest.MaximumOccupancyEstimateBasisPoints)
                ? 0 : estimate.BoundingPageCount;
        _volumeGenerationProcessedPages = 0;
        _volumeGenerationLogicalPositions = estimate.LogicalPositionCount;
        _volumeGenerationCommittedBatches = 0;
        _volumeGenerationStartedUtc = DateTime.UtcNow;
        _isGeneratingVolume = true;

        try
        {
            scope = _activeVolumeGenerationCommit = BeginVolumeGenerationCommit(lease);
            OpenGlViewport.IsHitTestVisible = false;
            _volumeGenerationUiTimer.Start();
            UpdateVolumeGenerationControls();
            GenerateProgressBar.Minimum = 0;
            GenerateProgressBar.Maximum = Math.Max(1, _volumeGenerationTotalPages);
            GenerateProgressBar.Value = 0;
            GenerateProgressLabel.Text = "Starting bounded generation workers…";
            GenerateRuntimeMetricsLabel.Text =
                $"Batch: {options.PagesPerBatch} pages · In-flight reservation cap: {FormatVolumeBytes(options.MaxInFlightBytes)}";

            await foreach (VolumeGenerationBatch batch in new VolumeGenerationCoordinator().GenerateAsync(
                request,
                lease,
                _cpuWorkerScheduler,
                options,
                repeatedPattern,
                metrics,
                canAdmitBatch: () => MemoryBudget.CanAdmitChunk(),
                cancellationToken: lease.CancellationToken))
            {
                if (!batch.IsCurrent(lease))
                    throw new OperationCanceledException("A superseded generation batch was rejected.", lease.CancellationToken);

                bool containsWorldData = batch.Regions.Count > 0 || batch.Pages.Count > 0;
                if (containsWorldData)
                {
                    VolumeGenerationBatchCommitResult result = scope.Commit(batch);
                    if (result == VolumeGenerationBatchCommitResult.StaleGenerationRejected)
                        throw new OperationCanceledException("The generation became stale before world commit.", lease.CancellationToken);
                    _volumeGenerationCommittedBatches = scope.CommittedBatchCount;
                }

                _volumeGenerationProcessedPages = checked(
                    _volumeGenerationProcessedPages + batch.ProcessedPageCount);
                RefreshVolumeGenerationProgress();
            }

            if (lease.IsCurrent && !lease.CancellationToken.IsCancellationRequested)
            {
                scope.Complete();
                GenerateProgressBar.Value = GenerateProgressBar.Maximum;
                GenerateProgressLabel.Text = scope.HasCommittedChanges
                    ? $"Generation and world-data commit complete · {scope.CommittedBatchCount:N0} batches."
                    : "Generation complete · no occupied cells were produced; the world is unchanged.";
                ShowStatus(scope.HasCommittedChanges
                    ? "Volume generation committed. Use one Undo to reverse the complete operation."
                    : "Volume generation completed without changing the world.");
            }
            else
            {
                scope.Cancel();
            }
        }
        catch (OperationCanceledException) when (lease.CancellationToken.IsCancellationRequested || !lease.IsCurrent)
        {
            scope?.Cancel();
            string result = scope?.HasCommittedChanges == true
                ? $"Cancelled · {scope.CommittedBatchCount:N0} committed batches remain as one undoable partial operation."
                : "Cancelled before any world data was committed.";
            GenerateProgressLabel.Text = result;
            ShowStatus(result);
        }
        catch (Exception exception)
        {
            scope?.Cancel();
            GenerateProgressLabel.Text = "Generation stopped: " + exception.Message;
            ShowStatus("Volume generation failed: " + exception.Message);
        }
        finally
        {
            scope?.Dispose();
            _volumeGenerationUiTimer.Stop();
            _activeVolumeGenerationCommit = null;
            _activeVolumeGenerationLease = null;
            _isGeneratingVolume = false;
            OpenGlViewport.IsHitTestVisible = true;
            UpdateVolumeGenerationControls();
            RefreshVolumeGenerationProgress();
            UpdateStats();
            RequestViewportRender();
        }
    }

    private void GenerateCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_activeVolumeGenerationLease is null) return;
        GenerateProgressLabel.Text = "Cancelling at the next safe batch boundary…";
        _activeVolumeGenerationCommit?.Cancel();
        _activeVolumeGenerationLease.Cancel();
        GenerateCancelButton.IsEnabled = false;
        GenerateStartButton.IsEnabled = false;
    }

    private void VolumeGenerationUiTimer_Tick(object? sender, EventArgs e)
    {
        if (!_isGeneratingVolume) return;
        RefreshVolumeGenerationProgress();
    }

    private void RefreshVolumeGenerationProgress()
    {
        VolumeGenerationMetricsSnapshot? metrics = _activeVolumeGenerationMetrics?.Snapshot;
        bool descriptorOnly = _volumeGenerationTotalPages == 0;
        if (descriptorOnly)
            GenerateProgressBar.Value =
                metrics.HasValue && metrics.Value.EmittedBatches > 0 ? 1 : 0;
        else
            GenerateProgressBar.Value = Math.Min(_volumeGenerationProcessedPages, _volumeGenerationTotalPages);

        if (_isGeneratingVolume)
        {
            GenerateProgressLabel.Text = descriptorOnly
                ? $"Generating compressed descriptor · {_volumeGenerationCommittedBatches:N0} committed batches."
                : $"Processed {_volumeGenerationProcessedPages:N0} / {_volumeGenerationTotalPages:N0} storage pages · {_volumeGenerationCommittedBatches:N0} committed batches.";
        }

        if (metrics is VolumeGenerationMetricsSnapshot snapshot)
        {
            GenerateRuntimeMetricsLabel.Text =
                $"Worker time: {snapshot.WorkerMilliseconds:N0} ms · Allocated: {FormatVolumeBytes(snapshot.WorkerAllocatedBytes)} · " +
                $"Peak in-flight: {FormatVolumeBytes(snapshot.PeakInFlightBytes)} · " +
                $"Workers: {snapshot.PeakWorkerConcurrency} · " +
                $"Output: {FormatVolumeBytes(snapshot.PayloadBytes)} · " +
                $"Elapsed: {Math.Max(0, (DateTime.UtcNow - _volumeGenerationStartedUtc).TotalSeconds):N1} s";
        }

        GenerateMemoryStatusLabel.Text = MemoryBudget.CanAdmitChunk()
            ? $"Memory admission open · pressure {MemoryBudget.Pressure}."
            : $"Waiting for memory/scene headroom · pressure {MemoryBudget.Pressure}.";
    }

    private void UpdateVolumeGenerationControls()
    {
        GeneratePreflightButton.IsEnabled = !_isGeneratingVolume;
        GeneratePatternBox.IsEnabled = !_isGeneratingVolume;
        GenerateMaterialBox.IsEnabled = !_isGeneratingVolume;
        GenerateOriginXBox.IsEnabled = !_isGeneratingVolume;
        GenerateOriginYBox.IsEnabled = !_isGeneratingVolume;
        GenerateOriginZBox.IsEnabled = !_isGeneratingVolume;
        GenerateWidthBox.IsEnabled = !_isGeneratingVolume;
        GenerateHeightBox.IsEnabled = !_isGeneratingVolume;
        GenerateDepthBox.IsEnabled = !_isGeneratingVolume;
        GenerateSeedBox.IsEnabled = !_isGeneratingVolume;
        GenerateOccupancySlider.IsEnabled = !_isGeneratingVolume;
        GeneratePagesPerBatchBox.IsEnabled = !_isGeneratingVolume;
        GenerateInFlightMiBBox.IsEnabled = !_isGeneratingVolume;
        GenerateStartButton.IsEnabled = !_isGeneratingVolume;
        GenerateCancelButton.IsEnabled = _isGeneratingVolume;
        UndoButton.IsEnabled = !_isGeneratingVolume;
        RedoButton.IsEnabled = !_isGeneratingVolume;
        BackMenuButton.IsEnabled = !_isGeneratingVolume;
        UpdateVolumeGenerationPreflightDisplay();
    }

    private static bool TryParseInt(string? value, out int parsed) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed);

    private static bool TryParsePositiveLong(string? value, out long parsed) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) && parsed > 0;

    private static string FormatVolumeBytes(long bytes)
    {
        if (bytes < 0) return "unknown";
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:N1} {units[unit]}";
    }
}

using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private const int MaximumGenerationRenderChunks = 4096;
    private readonly VolumeGenerationGate _volumeGenerationGate = new();
    private readonly VolumeGenerationCoordinator _volumeGenerationCoordinator = new();
    private readonly DispatcherTimer _volumeGenerationUiTimer =
        new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly HashSet<RenderChunkKey> _volumeGenerationRenderTargets = new();
    private VolumeGenerationLease? _activeVolumeGenerationLease;
    private VolumeGenerationMetrics? _volumeGenerationMetrics;
    private VolumeGenerationEstimate? _volumeGenerationEstimate;
    private Stopwatch? _volumeGenerationStopwatch;
    private Task? _volumeGenerationTask;
    private bool _volumeGenerationPanelInitialized;
    private bool _volumeGenerationShutdownWaitInProgress;
    private bool _volumeGenerationRunning;
    private bool _volumeGenerationGenerationCompleted;
    private bool _volumeGenerationAdded;
    private bool _volumeGenerationRenderComplete;
    private bool _volumeGenerationAwaitingRenderResidency;
    private int _volumeGenerationBatches;
    private Stopwatch? _volumeGenerationDrawStopwatch;
    private long _volumeGenerationInitialGpuRefusedBytes;
    private long _volumeGenerationInitialGpuRefusalEvents;
    private string _volumeGenerationPhase = "Idle";

    private void InitializeVolumeGenerationPanel()
    {
        if (_volumeGenerationPanelInitialized) return;

        VolumeGenerationMaterialBox.ItemsSource = _blocks.Where(block => !block.IsDeleted && !block.IsHidden).ToArray();
        VolumeGenerationMaterialBox.DisplayMemberPath = nameof(BlockDefinition.Name);
        VolumeGenerationMaterialBox.SelectedItem = SelectedBlock;
        VolumeGenerationPatternBox.SelectedIndex = 0;
        VolumeGenerationBatchSizeBox.SelectedIndex = 2;
        _volumeGenerationUiTimer.Tick += VolumeGenerationUiTimer_Tick;
        _volumeGenerationPanelInitialized = true;
        UpdateVolumeGenerationSettings();
        UpdateVolumeGenerationProgress();
    }

    private void OpenVolumeGenerationPanel_Click(object sender, RoutedEventArgs e)
    {
        InitializeVolumeGenerationPanel();
        // Worlds and custom blocks arrive after the panel was first filled.
        string? chosen = (VolumeGenerationMaterialBox.SelectedItem as BlockDefinition)?.Id;
        BlockDefinition[] materials = _blocks.Where(block => !block.IsDeleted && !block.IsHidden).ToArray();
        VolumeGenerationMaterialBox.ItemsSource = materials;
        VolumeGenerationMaterialBox.SelectedItem = materials.FirstOrDefault(block => block.Id == chosen) ?? SelectedBlock;
        const bool show = true;
        VolumeGenerationPanel.Visibility = Visibility.Visible;
        ToolsTile_Click(sender, e);
        ToolsScroll.ScrollToTop();
        if (show) UpdateVolumeGenerationSettings();
    }

    private void VolumeGenerationPattern_Changed(object sender, SelectionChangedEventArgs e) =>
        UpdateVolumeGenerationSettings();

    private void VolumeGenerationMaterial_Changed(object sender, SelectionChangedEventArgs e) =>
        UpdateVolumeGenerationSettings();

    private void VolumeGenerationBatchSize_Changed(object sender, SelectionChangedEventArgs e) =>
        UpdateVolumeGenerationSettings();

    private void VolumeGenerationNumericSettings_Changed(object sender, TextChangedEventArgs e) =>
        UpdateVolumeGenerationSettings();

    private void VolumeGenerationOccupancy_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_volumeGenerationPanelInitialized) return;
        VolumeGenerationOccupancyValue.Text = $"{Math.Round(VolumeGenerationOccupancySlider.Value):0}%";
        UpdateVolumeGenerationSettings();
    }

    private void UpdateVolumeGenerationSettings()
    {
        if (!_volumeGenerationPanelInitialized || _volumeGenerationRunning) return;

        bool procedural = SelectedGenerationPatternName() == "Procedural mask";
        VolumeGenerationOccupancyPanel.Visibility = procedural ? Visibility.Visible : Visibility.Collapsed;

        if (!TryCreateVolumeGenerationRequest(
                out VolumeGenerationRequest? request,
                out _,
                out VolumeGenerationEstimate estimate,
                out string error))
        {
            _volumeGenerationEstimate = null;
            VolumeGenerationPreflightText.Text = error;
            StartVolumeGenerationButton.IsEnabled = false;
            return;
        }

        _volumeGenerationEstimate = estimate;
        _ = request;
        VolumeGenerationPreflightText.Text =
            $"{estimate.EstimatedOccupiedPositionCount:N0} voxels · {FormatVolumeBytes(estimate.CurrentPagePayloadUpperBoundBytes)}";
        StartVolumeGenerationButton.IsEnabled = true;
    }

    private string SelectedGenerationPatternName() =>
        (VolumeGenerationPatternBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Solid";

    private bool TryCreateVolumeGenerationRequest(
        out VolumeGenerationRequest? request,
        out VolumeGenerationPatternTemplate? repeatedPattern,
        out VolumeGenerationEstimate estimate,
        out string error)
    {
        request = null;
        repeatedPattern = null;
        estimate = default;

        if (!TryReadInt(VolumeGenerationOriginXBox, out int originX) ||
            !TryReadInt(VolumeGenerationOriginYBox, out int originY) ||
            !TryReadInt(VolumeGenerationOriginZBox, out int originZ))
        {
            error = "Bad origin";
            return false;
        }

        if (!TryReadLong(VolumeGenerationWidthBox, out long width) ||
            !TryReadLong(VolumeGenerationHeightBox, out long height) ||
            !TryReadLong(VolumeGenerationDepthBox, out long depth) ||
            width <= 0 || height <= 0 || depth <= 0)
        {
            error = "Bad size";
            return false;
        }

        if (!TryReadInt(VolumeGenerationSeedBox, out int seed))
        {
            error = "Bad seed";
            return false;
        }

        if (VolumeGenerationMaterialBox.SelectedItem is not BlockDefinition chosen || chosen.IsDeleted ||
            GetPlacementBlock(chosen) is not { } material || !_materials.TryGetId(material.Id, out ushort materialId))
        {
            error = "Pick block";
            return false;
        }

        try
        {
            long maxX = checked((long)originX + width - 1L);
            long maxY = checked((long)originY + height - 1L);
            long maxZ = checked((long)originZ + depth - 1L);
            long horizontalLimit = (long)MaxHorizontalBlockCoordinate * 16L;
            if (originX < -horizontalLimit || maxX > horizontalLimit ||
                originZ < -horizontalLimit || maxZ > horizontalLimit)
            {
                error = "Outside world";
                return false;
            }
            if (originY < 0 || maxY >= (long)WorldHeight * 16L)
            {
                error = "Outside world";
                return false;
            }

            string patternName = SelectedGenerationPatternName();
            VolumeGenerationPattern pattern;
            int occupancyBasisPoints;
            switch (patternName)
            {
                case "Solid":
                    pattern = VolumeGenerationPattern.Solid;
                    occupancyBasisPoints = VolumeGenerationRequest.MaximumOccupancyEstimateBasisPoints;
                    break;
                case "Hollow shell":
                    pattern = VolumeGenerationPattern.HollowShell;
                    occupancyBasisPoints = EstimateHollowShellBasisPoints(width, height, depth);
                    break;
                case "Repeated custom shape":
                    pattern = VolumeGenerationPattern.RepeatedCustomShape;
                    repeatedPattern = CreateRepeatedPatternTemplate(material, materialId);
                    int occupiedTemplateCells = CountTemplateCells(repeatedPattern);
                    occupancyBasisPoints = checked((int)Math.Min(
                        VolumeGenerationRequest.MaximumOccupancyEstimateBasisPoints,
                        ((long)occupiedTemplateCells * VolumeGenerationRequest.MaximumOccupancyEstimateBasisPoints +
                            MicroVoxelRegionStore.PageCellCount - 1L) /
                            MicroVoxelRegionStore.PageCellCount));
                    break;
                case "Procedural mask":
                    pattern = VolumeGenerationPattern.ProceduralMask;
                    occupancyBasisPoints = checked((int)Math.Round(
                        VolumeGenerationOccupancySlider.Value * 100.0,
                        MidpointRounding.AwayFromZero));
                    break;
                default:
                    error = "Pick pattern";
                    return false;
            }

            request = new VolumeGenerationRequest(
                originX, originY, originZ,
                width, height, depth,
                pattern, materialId, seed, occupancyBasisPoints);
            estimate = VolumeGenerationPreflight.Estimate(request);
            if (!VolumeGenerationPreflight.FitsMemory(estimate, pattern, MemoryBudget.FreePhysicalBytes()))
            {
                error = "Low memory";
                request = null;
                repeatedPattern = null;
                return false;
            }

            const int microChunkEdge = RenderChunkSize * 16;
            long chunksX = CountGenerationChunks(originX, width, microChunkEdge);
            long chunksY = CountGenerationChunks(originY, height, microChunkEdge);
            long chunksZ = CountGenerationChunks(originZ, depth, microChunkEdge);
            long renderChunks = checked(checked(chunksX * chunksY) * chunksZ);
            if (renderChunks > MaximumGenerationRenderChunks)
            {
                error = "Too big";
                request = null;
                repeatedPattern = null;
                return false;
            }

            if (pattern != VolumeGenerationPattern.Solid && !WorldLimits.Fits(_smallVoxels.CompressedRegionCount,
                    estimate.MaximumAllocatedPageCount, 0, WorldLimits.MaxPatternRegions))
            {
                error = "Too big";
                request = null;
                repeatedPattern = null;
                return false;
            }

            error = string.Empty;
            return true;
        }
        catch (Exception exception) when (
            exception is ArgumentException or OverflowException or InvalidOperationException)
        {
            error = "Not possible";
            request = null;
            repeatedPattern = null;
            estimate = default;
            return false;
        }
    }

    private static bool TryReadInt(TextBox box, out int value) =>
        int.TryParse(box.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private static bool TryReadLong(TextBox box, out long value) =>
        long.TryParse(box.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private static int EstimateHollowShellBasisPoints(long width, long height, long depth)
    {
        long total = checked(checked(width * height) * depth);
        long inner = width > 2 && height > 2 && depth > 2
            ? checked(checked((width - 2) * (height - 2)) * (depth - 2))
            : 0;
        long shell = total - inner;
        return (int)Math.Clamp(
            decimal.ToInt32(decimal.Ceiling((decimal)shell * 10_000m / total)),
            0,
            10_000);
    }

    private static long CountGenerationChunks(long origin, long length, int chunkEdge)
    {
        long last = checked(origin + length - 1L);
        return FloorDivideGeneration(last, chunkEdge) -
            FloorDivideGeneration(origin, chunkEdge) + 1L;
    }

    private static long FloorDivideGeneration(long value, int divisor)
    {
        long quotient = value / divisor;
        long remainder = value % divisor;
        return remainder < 0 ? quotient - 1L : quotient;
    }

    private static int CountTemplateCells(VolumeGenerationPatternTemplate template)
    {
        int count = 0;
        foreach (ulong word in template.OccupancyWords.Span)
            count = checked(count + System.Numerics.BitOperations.PopCount(word));
        return count;
    }

    private VolumeGenerationPatternTemplate CreateRepeatedPatternTemplate(
        BlockDefinition source,
        ushort fallbackMaterialId)
    {
        if (source.CustomShapeVoxels is not { Length: MicroVoxelRegionStore.PageCellCount } shape)
            throw new InvalidOperationException(
                "Pick 3D block");

        var occupancy = new ulong[MicroVoxelRegionStore.OccupancyWordCount];
        var materials = new ushort[MicroVoxelRegionStore.PageCellCount];
        byte[]? perVoxelMaterials = source.CustomShapeMaterials;
        string[]? colorIds = source.CustomShapeColorIds;

        for (int index = 0; index < shape.Length; index++)
        {
            if (!shape[index]) continue;

            occupancy[index >> 6] |= 1UL << (index & 63);
            ushort cellMaterial = fallbackMaterialId;
            if (perVoxelMaterials is { Length: MicroVoxelRegionStore.PageCellCount } &&
                colorIds is { Length: > 0 } &&
                perVoxelMaterials[index] < colorIds.Length &&
                _materials.TryGetId(colorIds[perVoxelMaterials[index]], out ushort mappedMaterial))
            {
                cellMaterial = mappedMaterial;
            }
            materials[index] = cellMaterial;
        }

        return new VolumeGenerationPatternTemplate(occupancy, materials);
    }

    private void StartVolumeGeneration_Click(object sender, RoutedEventArgs e)
    {
        if (_volumeGenerationRunning || _renderShutdown.IsCancellationRequested) return;
        if (_worldGate.IsBusy) { ShowStatus("Busy"); return; }
        if (!TryCreateVolumeGenerationRequest(
                out VolumeGenerationRequest? request,
                out VolumeGenerationPatternTemplate? repeatedPattern,
                out VolumeGenerationEstimate estimate,
                out string error))
        {
            VolumeGenerationPreflightText.Text = error;
            return;
        }

        int pagesPerBatch = 4;
        if (VolumeGenerationBatchSizeBox.SelectedItem is ComboBoxItem batchItem &&
            int.TryParse(batchItem.Content?.ToString(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int selectedBatchSize))
            pagesPerBatch = selectedBatchSize;

        if (!double.TryParse(
                VolumeGenerationInFlightMbBox.Text,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double inFlightMegabytes) ||
            !double.IsFinite(inFlightMegabytes) ||
            inFlightMegabytes < 0.1 ||
            inFlightMegabytes > 64.0)
        {
            VolumeGenerationPreflightText.Text = "0.1-64 MB";
            return;
        }

        VolumeGenerationOptions options;
        try
        {
            long inFlightBytes = checked((long)Math.Ceiling(inFlightMegabytes * 1024.0 * 1024.0));
            options = new VolumeGenerationOptions(pagesPerBatch, inFlightBytes);
        }
        catch (ArgumentOutOfRangeException exception)
        {
            VolumeGenerationPreflightText.Text = exception.Message;
            return;
        }

        VolumeGenerationLease lease = _volumeGenerationGate.BeginGeneration();
        _activeVolumeGenerationLease = lease;
        _volumeGenerationMetrics = new VolumeGenerationMetrics();
        _volumeGenerationEstimate = estimate;
        _volumeGenerationStopwatch = Stopwatch.StartNew();
        _volumeGenerationInitialGpuRefusedBytes = MemoryBudget.GpuRefusedBytes;
        _volumeGenerationInitialGpuRefusalEvents = MemoryBudget.GpuRefusalEvents;
        _volumeGenerationRenderTargets.Clear();
        _volumeGenerationRunning = true;
        _volumeGenerationGenerationCompleted = false;
        _volumeGenerationAdded = false;
        _volumeGenerationRenderComplete = false;
        _volumeGenerationAwaitingRenderResidency = false;
        _volumeGenerationBatches = 0;
        _volumeGenerationPhase = "Starting…";

        VolumeGenerationConfigurationPanel.IsEnabled = false;
        StartVolumeGenerationButton.IsEnabled = false;
        CancelVolumeGenerationButton.IsEnabled = true;
        _volumeGenerationUiTimer.Start();
        UpdateVolumeGenerationProgress();

        Task generationTask = RunVolumeGenerationAsync(request!, repeatedPattern, options, lease);
        _volumeGenerationTask = generationTask.IsCompleted ? null : generationTask;
    }

    private async Task RunVolumeGenerationAsync(
        VolumeGenerationRequest request,
        VolumeGenerationPatternTemplate? repeatedPattern,
        VolumeGenerationOptions options,
        VolumeGenerationLease lease)
    {
        try
        {
            // Generated off the UI thread; the world changes once, at the end.
            List<MicroVoxelRegionDescriptor> regions = await Task.Run(() =>
                CollectGeneratedRegionsAsync(request, repeatedPattern, options, lease));
            _volumeGenerationGenerationCompleted = true;
            _volumeGenerationPhase = "Adding…";
            UpdateVolumeGenerationProgress();

            string refusal = await AddGeneratedRegionsAsync(regions, lease);
            if (refusal.Length > 0)
            {
                _volumeGenerationPhase = refusal;
                ShowStatus(refusal);
            }
            else
            {
                _volumeGenerationAdded = true;
                ShowStatus("\u2714 Generate");
                _volumeGenerationRenderTargets.UnionWith(_swappedChunks);
                _volumeGenerationDrawStopwatch = Stopwatch.StartNew();
                _volumeGenerationAwaitingRenderResidency = true;
                _volumeGenerationPhase = "Drawing…";
            }
        }
        catch (OperationCanceledException) when (
            lease.CancellationToken.IsCancellationRequested || _renderShutdown.IsCancellationRequested)
        {
            _volumeGenerationPhase = "Canceled";
        }
        catch (Exception exception)
        {
            _volumeGenerationPhase = exception is OutOfMemoryException ? "Too big" : "Failed";
            System.Diagnostics.Trace.WriteLine($"Generate failed: {exception}");
            ShowStatus(exception is OutOfMemoryException ? "Too big" : "Generate failed");
        }
        finally
        {
            _volumeGenerationRunning = false;
            _activeVolumeGenerationLease = null;
            VolumeGenerationConfigurationPanel.IsEnabled = true;
            StartVolumeGenerationButton.IsEnabled = !_renderShutdown.IsCancellationRequested;
            CancelVolumeGenerationButton.IsEnabled = false;
            UpdateVolumeGenerationProgress();
            _volumeGenerationStopwatch?.Stop();
            if (!_volumeGenerationAwaitingRenderResidency)
                _volumeGenerationUiTimer.Stop();
            _volumeGenerationTask = null;
        }
    }

    /// <summary>Runs on a worker.</summary>
    private async Task<List<MicroVoxelRegionDescriptor>> CollectGeneratedRegionsAsync(
        VolumeGenerationRequest request,
        VolumeGenerationPatternTemplate? repeatedPattern,
        VolumeGenerationOptions options,
        VolumeGenerationLease lease)
    {
        var regions = new List<MicroVoxelRegionDescriptor>();
        await foreach (VolumeGenerationBatch batch in _volumeGenerationCoordinator.GenerateAsync(
                request,
                lease,
                _cpuWorkerScheduler,
                options,
                repeatedPattern,
                _volumeGenerationMetrics,
                canAdmitBatch: HasGenerationMemory,
                cancellationToken: _renderShutdown.Token).ConfigureAwait(false))
        {
            if (!batch.IsCurrent(lease)) continue;
            regions.AddRange(batch.Regions);
            foreach (VolumeGenerationPage page in batch.Pages)
                if (page.OccupiedCount > 0) regions.Add(VolumeGenerationMerge.ToRegion(page));
            Interlocked.Increment(ref _volumeGenerationBatches);
        }
        return regions;
    }

    private static bool HasGenerationMemory() =>
        MemoryBudget.FreePhysicalBytes() >= VolumeGenerationPreflight.MemoryReserveBytes;

    /// <summary>Swaps the regions in as one undoable edit. Returns why not, or "".</summary>
    private async Task<string> AddGeneratedRegionsAsync(
        List<MicroVoxelRegionDescriptor> regions, VolumeGenerationLease lease)
    {
        if (regions.Count == 0) return "Nothing added";
        CancellationToken token = lease.CancellationToken;
        // One world edit at a time.
        while (_selectionOperationInProgress) await Task.Delay(30, token);
        _selectionOperationInProgress = true;
        SelectionApplyButton.IsEnabled = false;
        BeginAutosaveBatch();
        try
        {
            // The player may keep building meanwhile: then it is worked out again.
            for (int attempt = 0; attempt < 20; attempt++)
            {
                long revision = _voxelRevision;
                EditSource source = CaptureEditSource([]);
                CustomShapeCollisionMap collision = _customShapeCollision;
                PreparedEdit? prepared = await Task.Run(() =>
                    VolumeGenerationMerge.Compile(source, regions, token) is { } target
                        ? PrepareEdit(source, target, [], collision, token)
                        : null);
                token.ThrowIfCancellationRequested();
                if (_voxelRevision != revision) continue;
                if (prepared is null) return "Space used";
                if (!FitsWorldLimits(prepared)) return "World full";
                PushUndo();
                _strokeUndoCaptured = false;
                SwapInEdit(prepared);
                ScheduleAutosave();
                OutlineUntilDrawn(_swappedChunks);
                return "";
            }
            return "Stopped";
        }
        finally
        {
            _selectionOperationInProgress = false;
            SelectionApplyButton.IsEnabled = true;
            EndAutosaveBatch();
            UpdateStats();
        }
    }

    private bool IsVolumeGenerationChunkDrawn(RenderChunkKey key)
    {
        if (!AwaitsRebuild(key)) return true;
        Point3D camera = GetBuildPriorityCameraPosition();
        return !IsChunkWithinRenderRange(key, (int)Math.Floor(camera.X / RenderChunkSize),
            (int)Math.Floor(camera.Y / RenderChunkSize), (int)Math.Floor(camera.Z / RenderChunkSize),
            HorizontalRenderDistanceChunks, VerticalRenderDistanceChunks);
    }

    private void CancelVolumeGeneration_Click(object sender, RoutedEventArgs e)
    {
        if (_activeVolumeGenerationLease is not VolumeGenerationLease lease || !_volumeGenerationRunning)
            return;

        lease.Cancel();
        _volumeGenerationPhase = "Canceling…";
        CancelVolumeGenerationButton.IsEnabled = false;
        UpdateVolumeGenerationProgress();
    }

    private void CancelActiveVolumeGeneration()
    {
        _activeVolumeGenerationLease?.Cancel();
        _volumeGenerationGate.CancelCurrent();
    }

    private void VolumeGenerationUiTimer_Tick(object? sender, EventArgs e)
    {
        if (_volumeGenerationRunning && !_volumeGenerationGenerationCompleted &&
            _activeVolumeGenerationLease?.CancellationToken.IsCancellationRequested == false)
            _volumeGenerationPhase = HasGenerationMemory() ? "Generating…" : "Paused: memory";

        // A chunk that is culled may never be built, so the wait ends by itself.
        if (_volumeGenerationAwaitingRenderResidency &&
            (!_openGlAvailable || !_renderChunksEnabled ||
             _volumeGenerationDrawStopwatch?.Elapsed > TimeSpan.FromSeconds(12) ||
             _volumeGenerationRenderTargets.All(IsVolumeGenerationChunkDrawn)))
        {
            _volumeGenerationRenderComplete = true;
            _volumeGenerationAwaitingRenderResidency = false;
            _volumeGenerationPhase = "Done";
        }

        UpdateVolumeGenerationProgress();
        if (!_volumeGenerationRunning && !_volumeGenerationAwaitingRenderResidency)
            _volumeGenerationUiTimer.Stop();
    }

    private void UpdateVolumeGenerationProgress()
    {
        if (!_volumeGenerationPanelInitialized) return;

        VolumeGenerationStatusText.Text = _volumeGenerationPhase;
        VolumeGenerationProgressBar.Value = GetVolumeGenerationGenerationProgress() * 100.0;
        VolumeGenerationCommitProgressBar.Value = _volumeGenerationAdded ? 100.0 : 0.0;

        int targetCount = _volumeGenerationRenderTargets.Count;
        int drawn = 0;
        if (_openGlAvailable && _renderChunksEnabled)
            drawn = _volumeGenerationRenderComplete ? targetCount
                : _volumeGenerationRenderTargets.Count(IsVolumeGenerationChunkDrawn);
        VolumeGenerationRenderProgressBar.Value = _volumeGenerationRenderComplete ? 100.0
            : targetCount == 0 ? 0.0 : drawn * 100.0 / targetCount;

        VolumeGenerationRenderText.Text = !_openGlAvailable || !_renderChunksEnabled
            ? ""
            : $"Chunks {drawn:N0}/{targetCount:N0}";

        VolumeGenerationCommitText.Text = $"Batches {Volatile.Read(ref _volumeGenerationBatches):N0}";

        VolumeGenerationDiagnosticsText.Text = BuildVolumeGenerationDiagnosticsText();
        VolumeGenerationElapsedText.Text = _volumeGenerationStopwatch is Stopwatch stopwatch
            ? $"{stopwatch.Elapsed:hh\\:mm\\:ss}"
            : "";
    }

    private double GetVolumeGenerationGenerationProgress()
    {
        if (_volumeGenerationGenerationCompleted) return 1.0;
        if (_volumeGenerationEstimate is not VolumeGenerationEstimate estimate) return 0.0;

        VolumeGenerationMetricsSnapshot snapshot = _volumeGenerationMetrics?.Snapshot ?? default;
        if (snapshot.ProcessedPages == 0 && snapshot.EmittedBatches > 0)
            return 0.9;
        if (estimate.BoundingPageCount <= 0)
            return snapshot.EmittedBatches > 0 ? 0.9 : 0.0;

        double progress = snapshot.ProcessedPages / (double)estimate.BoundingPageCount;
        return Math.Clamp(progress, 0.0, 0.99);
    }

    private string BuildVolumeGenerationDiagnosticsText()
    {
        VolumeGenerationMetricsSnapshot snapshot = _volumeGenerationMetrics?.Snapshot ?? default;
        double elapsedSeconds = Math.Max(0.001, _volumeGenerationStopwatch?.Elapsed.TotalSeconds ?? 0);
        double pagesPerSecond = snapshot.ProcessedPages / elapsedSeconds;
        long refusedBytes = Math.Max(0, MemoryBudget.GpuRefusedBytes - _volumeGenerationInitialGpuRefusedBytes);
        long refusedEvents = Math.Max(0, MemoryBudget.GpuRefusalEvents - _volumeGenerationInitialGpuRefusalEvents);

        return
            $"Generation: {snapshot.ProcessedPages:N0} pages · {snapshot.NonEmptyPages:N0} non-empty · {snapshot.EmittedBatches:N0} batches · ETA {FormatVolumeEta(snapshot, _volumeGenerationEstimate, elapsedSeconds)}\n" +
            $"Queue peak: {FormatVolumeBytes(snapshot.PeakInFlightBytes)} reserved · current: {FormatVolumeBytes(snapshot.CurrentInFlightBytes)} · worker CPU: {snapshot.WorkerMilliseconds:N1} ms aggregate\n" +
            $"Worker allocations: {FormatVolumeBytes(snapshot.WorkerAllocatedBytes)} · input: {snapshot.WorkerInputCells:N0} cells · peak concurrency: {snapshot.PeakWorkerConcurrency} · throughput: {pagesPerSecond:N1} pages/s wall-clock\n" +
            $"GPU memory: {FormatVolumeBytes(MemoryBudget.GpuBytes)} / {FormatVolumeBytes(MemoryBudget.GpuLimitBytes)} · pending uploads: {_renderBackend.PendingChunkUploadCount:N0} / {FormatVolumeBytes(_renderBackend.PendingChunkUploadBytes)}\n" +
            $"Renderer GPU budget rejections since start (shared): {refusedEvents:N0} events / {FormatVolumeBytes(refusedBytes)} · memory pressure: {MemoryBudget.Pressure}.";
    }

    private static string FormatVolumeEta(
        VolumeGenerationMetricsSnapshot snapshot,
        VolumeGenerationEstimate? estimate,
        double elapsedSeconds)
    {
        if (estimate is not VolumeGenerationEstimate preflight || snapshot.ProcessedPages <= 0)
            return "estimating";

        long remainingPages = Math.Max(0, preflight.BoundingPageCount - snapshot.ProcessedPages);
        if (remainingPages == 0) return "00:00:00";

        double pagesPerSecond = snapshot.ProcessedPages / elapsedSeconds;
        if (!double.IsFinite(pagesPerSecond) || pagesPerSecond <= 0)
            return "estimating";

        double remainingSeconds = remainingPages / pagesPerSecond;
        if (!double.IsFinite(remainingSeconds) || remainingSeconds > TimeSpan.MaxValue.TotalSeconds)
            return "> max";

        return TimeSpan.FromSeconds(Math.Max(0, remainingSeconds))
            .ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
    }

    private static string FormatVolumeBytes(long bytes)
    {
        if (bytes < 0) return "n/a";
        string[] units = ["B", "KiB", "MiB", "GiB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024.0 && unit < units.Length - 1)
        {
            value /= 1024.0;
            unit++;
        }
        return $"{value:N1} {units[unit]}";
    }
}

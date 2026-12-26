using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace VoxelForge.Native;

/// <summary>
/// Selection tools and the clipboard. A tool reads a private copy of the world off the
/// UI thread, returns an edit plan, and the plan is applied in slices as one undo step.
/// </summary>
public partial class MainWindow
{
    private VoxelClip? _clipboard;
    private string? _replaceFromId;
    private readonly List<Cell> _curvePoints = [];

    private sealed class EditPlan
    {
        public List<CellEdit> Blocks { get; } = [];
        public List<(Cell Min, Cell Max)> ClearMicro { get; } = [];
        /// <summary>Microvoxels to add, in global microvoxel coordinates.</summary>
        public List<(Cell Cell, string Id)> Micro { get; } = [];
        /// <summary>Light range of written blocks that glow.</summary>
        public Dictionary<Cell, int> Lights { get; } = [];
        /// <summary>Cells written from a clip, the only source that knows their light.</summary>
        public HashSet<Cell> LightsKnown { get; } = [];
    }

    private sealed record WorldCopy(RleVoxelStorage Storage, string[] Ids)
    {
        private int _reads;
        /// <summary>Lets Cancel reach a tool that is still computing.</summary>
        public CancellationToken Token { get; init; }
        public string Get(Cell cell)
        {
            if ((++_reads & 4095) == 0) Token.ThrowIfCancellationRequested();
            return Ids[Storage.GetVoxelType(cell.X, cell.Y, cell.Z)];
        }
    }

    private WorldCopy CopyWorld() => new(_voxels.CaptureSnapshot().Storage, _materials.CaptureIds());

    private static (Cell Min, Cell Max) Corners(Cell a, Cell b) =>
        (new Cell(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z)),
         new Cell(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z)));

    private bool TryGetSelectionBox(out Cell min, out Cell max)
    {
        min = max = default;
        if (_selectionA is not Cell a || _selectionB is not Cell b)
        {
            ShowStatus("\u2B1A Pick 2 corners");
            return false;
        }
        (min, max) = Corners(a, b);
        if (!VoxelClip.FitsLimit(Span(min.X, max.X), Span(min.Y, max.Y), Span(min.Z, max.Z)))
        {
            ShowStatus("Too big");
            return false;
        }
        return true;

        static int Span(int low, int high) => (int)Math.Min(int.MaxValue, (long)high - low + 1);
    }

    private static MicroVoxelRegionBounds MicroBounds(Cell min, Cell max) => new(
        checked(min.X * 16), checked(min.Y * 16), checked(min.Z * 16),
        checked(max.X * 16 + 15), checked(max.Y * 16 + 15), checked(max.Z * 16 + 15));

    private bool HasMicroIn(Cell min, Cell max)
    {
        if (!_smallVoxels.HasAny) return false;
        MicroVoxelRegionBounds bounds = MicroBounds(min, max);
        return _smallVoxels.CaptureCompressedRegions(bounds).Count > 0 ||
            _smallVoxels.EnumerateMaterializedBlockRegion(min, max).Any();
    }

    private async Task<VoxelClip?> CaptureClipAsync(Cell min, Cell max)
    {
        try
        {
            WorldCopy world = CopyWorld();
            var materialized = new List<KeyValuePair<MicroCell, ushort>>();
            IReadOnlyList<MicroVoxelRegionDescriptor> compressed = [];
            MicroVoxelRegionBounds bounds = default;
            if (_smallVoxels.HasAny)
            {
                bounds = MicroBounds(min, max);
                compressed = _smallVoxels.CaptureCompressedRegions(bounds);
                materialized.AddRange(_smallVoxels.CaptureMaterializedCells(bounds));
            }

            var lights = _blockAttributes
                .Where(p => p.Value.LightEnabled && p.Key.X >= min.X && p.Key.X <= max.X && p.Key.Y >= min.Y &&
                    p.Key.Y <= max.Y && p.Key.Z >= min.Z && p.Key.Z <= max.Z)
                .Select(p => (p.Key, p.Value.LightRange)).ToArray();

            return await Task.Run(() =>
            {
                IEnumerable<(Cell, string)> Blocks()
                {
                    foreach (RleVoxelSpan span in world.Storage.EnumerateOccupiedSpansInRegion(
                        min.X, max.X, Math.Max(0, min.Y), max.Y + 1, min.Z, max.Z))
                    {
                        int end = Math.Min(span.StartY + span.Length, max.Y + 1);
                        for (int y = Math.Max(span.StartY, min.Y); y < end; y++)
                            yield return (new Cell(span.X, y, span.Z), world.Ids[span.VoxelType]);
                    }
                }

                // Compressed regions first, so edited pages win.
                var micro = new Dictionary<Cell, ushort>();
                long visited = 0;
                foreach (MicroVoxelRegionDescriptor descriptor in compressed)
                {
                    if (!bounds.TryIntersect(descriptor.Bounds, out MicroVoxelRegionBounds part)) continue;
                    visited += ((long)part.MaxX - part.MinX + 1) * ((long)part.MaxY - part.MinY + 1) *
                        ((long)part.MaxZ - part.MinZ + 1);
                    if (visited > 64L * VoxelClip.MaxCells) throw new ArgumentException("Too big");
                    for (int y = part.MinY; y <= part.MaxY; y++)
                    for (int z = part.MinZ; z <= part.MaxZ; z++)
                    for (int x = part.MinX; x <= part.MaxX; x++)
                    {
                        if (!descriptor.TryGetMaterial(x, y, z, out ushort id)) continue;
                        micro[new Cell(x, y, z)] = id;
                        if (micro.Count > VoxelClip.MaxCells) throw new ArgumentException("Too big");
                    }
                }
                foreach ((MicroCell cell, ushort id) in materialized) micro[new Cell(cell.X, cell.Y, cell.Z)] = id;

                return VoxelClip.Capture(min, max, Blocks(), micro.Select(p => (p.Key, world.Ids[p.Value])), lights);
            });
        }
        catch (Exception exception) when (exception is ArgumentException or OverflowException or InvalidDataException
            or OutOfMemoryException)
        {
            System.Diagnostics.Trace.WriteLine($"Copy failed: {exception}");
            ShowStatus("Too big");
            return null;
        }
    }

    /// <summary>Adds the writes of a clip at an origin to a plan.</summary>
    private void AddClip(EditPlan plan, VoxelClip clip, Cell origin, CancellationToken token)
    {
        int seen = 0;
        foreach ((Cell cell, string id) in clip.Blocks(origin))
        {
            if ((++seen & 4095) == 0) token.ThrowIfCancellationRequested();
            if (!InBounds(cell)) continue;
            plan.Blocks.Add(new CellEdit(cell, id));
            plan.LightsKnown.Add(cell);
        }
        foreach ((Cell cell, int range) in clip.Lights(origin))
            if (InBounds(cell)) plan.Lights[cell] = range;
        if (clip.MicroCount == 0) return;
        var parents = new HashSet<Cell>();
        foreach ((Cell cell, string id) in clip.MicroVoxels(origin))
        {
            if ((++seen & 4095) == 0) token.ThrowIfCancellationRequested();
            var parent = new Cell(cell.X >> 4, cell.Y >> 4, cell.Z >> 4);
            if (!InBounds(parent)) continue;
            if (parents.Add(parent))
            {
                plan.Blocks.Add(new CellEdit(parent, ""));
                plan.ClearMicro.Add((parent, parent));
            }
            plan.Micro.Add((cell, id));
        }
    }

    /// <summary>Removes everything inside a box.</summary>
    private static void AddErase(EditPlan plan, WorldCopy world, Cell min, Cell max)
    {
        foreach (RleVoxelSpan span in world.Storage.EnumerateOccupiedSpansInRegion(
            min.X, max.X, Math.Max(0, min.Y), max.Y + 1, min.Z, max.Z))
        {
            int end = Math.Min(span.StartY + span.Length, max.Y + 1);
            for (int y = Math.Max(span.StartY, min.Y); y < end; y++)
                plan.Blocks.Add(new CellEdit(new Cell(span.X, y, span.Z), ""));
        }
        plan.ClearMicro.Add((min, max));
    }

    /// <summary>
    /// Computes a plan off the UI thread and applies it in slices. Nothing is applied if
    /// the world changed meanwhile, and undo is only recorded when something changes.
    /// </summary>
    private async Task<bool> RunEditJobAsync(string name, Func<WorldCopy, EditPlan> compute)
    {
        if (_selectionOperationInProgress) return false;
        var cancellation = new CancellationTokenSource();
        _selectionOperationCancellation = cancellation;
        _selectionOperationInProgress = true;
        SelectionApplyButton.IsEnabled = false;
        SelectionOperationProgressPanel.Visibility = Visibility.Visible;
        CancelSelectionOperationButton.IsEnabled = true;
        SelectionOperationProgressText.Text = $"{name}\u2026";
        SelectionOperationProgressBar.IsIndeterminate = true;

        var primary = new HashSet<RenderChunkKey>();
        var dirty = new HashSet<RenderChunkKey>();
        var lights = new HashSet<RenderChunkKey>();
        var feedback = new List<Cell>(64);
        bool changed = false, completed = false;
        string? message = null;
        var lit = new List<Cell>();
        BeginAutosaveBatch();
        try
        {
            long revision = _voxelRevision;
            WorldCopy world = CopyWorld() with { Token = cancellation.Token };
            EditPlan plan = await Task.Run(() => compute(world));
            cancellation.Token.ThrowIfCancellationRequested();
            if (_voxelRevision != revision) throw new SelectionOperationInterruptedException();

            // Ids become blocks here: variants and colour blocks are created on demand.
            var blocksById = _blocks.ToDictionary(block => block.Id, StringComparer.OrdinalIgnoreCase);
            var resolved = new Dictionary<string, BlockDefinition?>(StringComparer.Ordinal);
            int unknown = 0;
            BlockDefinition? Resolve(string id)
            {
                if (!resolved.TryGetValue(id, out BlockDefinition? block))
                {
                    if (!TryResolveBlock(id, blocksById, out block) || (_isBuildingCustomBlock && block.CustomShapeVoxels is not null))
                    {
                        block = null;
                        unknown++;
                    }
                    else ReviveBlock(block);
                    resolved.Add(id, block);
                }
                return block;
            }
            foreach (string id in plan.Blocks.Select(edit => edit.Id).Concat(plan.Micro.Select(m => m.Id)).Distinct().ToList())
                if (id.Length > 0) Resolve(id);

            // Lights of the written cells before the edit: they end as the plan says.
            var oldLights = _blockAttributes.ToDictionary(p => p.Key, p => p.Value);
            var (runs, added, removed, lightChanges, micro) = await Task.Run(() =>
            {
                var last = new Dictionary<Cell, string>();
                foreach (CellEdit edit in plan.Blocks)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (edit.Id.Length == 0) last[edit.Cell] = "";
                    else if (resolved[edit.Id] is { } block && InBounds(edit.Cell)) last[edit.Cell] = block.Id;
                }
                long more = 0, less = 0;
                var changes = new List<(Cell Cell, int Range)>();
                var written = new List<CellEdit>();
                foreach ((Cell cell, string id) in last)
                {
                    string before = world.Get(cell);
                    int range = id.Length > 0 ? plan.Lights.GetValueOrDefault(cell) : 0;
                    bool differs = !string.Equals(before, id, StringComparison.OrdinalIgnoreCase);
                    if (differs)
                    {
                        written.Add(new CellEdit(cell, id));
                        if (before.Length == 0) more++;
                        else if (id.Length == 0) less++;
                    }
                    // Writing a block drops its light, so a kept one counts as a change then.
                    int had = oldLights.TryGetValue(cell, out BlockAttributeState state) && state.LightEnabled
                        ? state.LightRange : 0;
                    if (differs ? range > 0 || had > 0 : range != had && plan.LightsKnown.Contains(cell))
                        changes.Add((cell, range));
                }
                // The 3D Maker reads single cells only.
                var (pages, single) = MicroPageCompactor.Split(plan.Micro
                    .Where(m => resolved[m.Id] is not null)
                    .Select(m => (m.Cell, _materials.GetId(resolved[m.Id]!))),
                    _isBuildingCustomBlock ? int.MaxValue : WorldLimits.CompactPageCells);
                return (EditPlanning.Runs(written), more, less, changes, (Pages: pages, Single: single));
            });
            cancellation.Token.ThrowIfCancellationRequested();
            if (_voxelRevision != revision) throw new SelectionOperationInterruptedException();
            if (unknown > 0) message = $"{name}: {unknown} unknown";

            var clear = plan.ClearMicro.Where(box => HasMicroIn(box.Min, box.Max)).ToList();
            bool singleFits = WorldLimits.Fits(_smallVoxels.MaterializedCount, micro.Single.Count, 0,
                WorldLimits.MaxSingleMicro);
            bool pagesFit = micro.Pages.Count == 0 || WorldLimits.Fits(_smallVoxels.CompressedRegionCount,
                micro.Pages.Count, 0, WorldLimits.MaxPatternRegions);
            if (!singleFits || !pagesFit)
            {
                // What the edit clears makes room; only counted when it matters.
                (long cells, long regions) = MicroPageCompactor.CountInside(
                    _smallVoxels.CaptureMaterializedCells().Select(p => new Cell(p.Key.X, p.Key.Y, p.Key.Z)),
                    _smallVoxels.CaptureCompressedRegions(), clear);
                singleFits = WorldLimits.Fits(_smallVoxels.MaterializedCount, micro.Single.Count, cells,
                    WorldLimits.MaxSingleMicro);
                pagesFit = micro.Pages.Count == 0 || WorldLimits.Fits(_smallVoxels.CompressedRegionCount,
                    micro.Pages.Count, regions, WorldLimits.MaxPatternRegions);
            }
            int lightsAdded = 0, lightsRemoved = 0;
            foreach ((Cell cell, int range) in lightChanges)
            {
                bool had = oldLights.TryGetValue(cell, out BlockAttributeState state) && state.LightEnabled;
                if (range > 0 && !had) lightsAdded++;
                else if (range <= 0 && had) lightsRemoved++;
            }
            if (!WorldLimits.Fits(_voxels.Count, added, removed, WorldLimits.MaxBlocks) || !singleFits || !pagesFit ||
                !WorldLimits.Fits(oldLights.Count, lightsAdded, lightsRemoved, WorldLimits.MaxLights))
            {
                message = "World full";
                return false;
            }

            if (runs.Count == 0 && clear.Count == 0 && plan.Micro.Count == 0 && lightChanges.Count == 0)
            {
                message ??= $"{name}: nothing to change";
                return false;
            }

            PushUndo();
            _strokeUndoCaptured = false;
            changed = true;
            SelectionOperationProgressBar.IsIndeterminate = false;
            long total = runs.Count + micro.Single.Count, done = 0, slice = Environment.TickCount64;
            SelectionOperationProgressBar.Maximum = Math.Max(1, total);

            async Task SliceAsync()
            {
                if (Environment.TickCount64 - slice < SelectionOperationSliceBudgetMilliseconds) return;
                SelectionOperationProgressBar.Value = done;
                long before = _voxelRevision;
                await Dispatcher.Yield(DispatcherPriority.Background);
                cancellation.Token.ThrowIfCancellationRequested();
                if (_voxelRevision != before) throw new SelectionOperationInterruptedException();
                slice = Environment.TickCount64;
            }

            foreach ((Cell min, Cell max) in clear)
                await ClearMicroBoxAsync(min, max, primary, dirty, cancellation.Token, _ => SliceAsync());

            foreach (BlockRun run in runs)
            {
                if (run.Id.Length == 0)
                    RemoveVerticalVoxelSpan(run.X, run.Z, run.StartY, run.Length, primary, dirty, lights);
                else if (blocksById.TryGetValue(run.Id, out BlockDefinition? block))
                {
                    SetVerticalVoxelSpan(run.X, run.Z, run.StartY, run.Length, block, primary, dirty, lights);
                    if (feedback.Count < 64) feedback.Add(new Cell(run.X, run.StartY, run.Z));
                }
                done++;
                await SliceAsync();
            }

            // Full pages go in as patterns, like generated volumes: fast, small and saveable.
            if (micro.Pages.Count > 0)
            {
                // A repeated region may cover a cleared block with empty cells only.
                _smallVoxels.CutCompressedPages(micro.Pages.Select(page => page.Bounds).ToArray());
                _smallVoxels.AddCompressedRegions(micro.Pages);
                _voxelRevision++;
                _lastPreviewSignature = null;
                RefreshChunksForCompressedMicroRegions(micro.Pages.Select(page => page.Bounds), immediateBuild: true);
            }
            foreach ((Cell cell, ushort material) in micro.Single)
            {
                var small = new MicroCell(cell.X, cell.Y, cell.Z);
                if (SetSmallVoxel(small, _materials.GetBlock(material)))
                    AddMicroCellChunkKey(small, primary, dirty);
                done++;
                await SliceAsync();
            }

            foreach ((Cell cell, int range) in lightChanges)
            {
                if (range > 0 && _voxels.ContainsKey(cell)) _blockAttributes[cell] = new BlockAttributeState(true, range);
                else _blockAttributes.Remove(cell);
                _lightCellsEdited.Add(cell);
                lit.Add(cell);
            }
            completed = true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            message = "Canceled";
        }
        catch (SelectionOperationInterruptedException)
        {
            message = "Stopped";
        }
        catch (OutOfMemoryException exception)
        {
            System.Diagnostics.Trace.WriteLine($"{name} failed: {exception}");
            message = "Too big";
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.WriteLine($"{name} failed: {exception}");
            message = $"{name} failed";
        }
        finally
        {
            if (dirty.Count > 0) RefreshChunksForDirtyChunkKeys(primary, dirty, lights);
            if (lit.Count > 0) RefreshChunksForCells(lit, immediateBuild: true, chunkPadding: 1);
            if (changed)
            {
                if (feedback.Count > 0) EmitEditFeedback(feedback, placing: true);
                ScheduleAutosave();
            }
            UpdateSelectionInfo();
            UpdateSelectionVisual();
            UpdateStats();
            _lastPreviewSignature = null;
            _selectionOperationCancellation = null;
            _selectionOperationInProgress = false;
            SelectionApplyButton.IsEnabled = true;
            SelectionOperationProgressPanel.Visibility = Visibility.Collapsed;
            SelectionOperationProgressBar.IsIndeterminate = false;
            cancellation.Dispose();
            EndAutosaveBatch();
            ShowStatus(message ?? $"\u2714 {name}");
        }
        return completed;
    }

    private void StartEditJob(string name, Func<WorldCopy, EditPlan> compute)
    {
        if (!_selectionOperationInProgress)
            _selectionOperationTask = RunEditJobAsync(name, compute);
    }

    /// <summary>The selection actions other than Fill and Clear.</summary>
    private void ApplySelectionTool(string action)
    {
        if (action == "Curve") { ApplyCurve(); return; }
        if (action == "Flood fill" && _selectionA is Cell seed && _selectionB is null)
        {
            var reach = new Cell(32, 32, 32);
            ApplyFlood(seed, new Cell(seed.X - reach.X, Math.Max(0, seed.Y - reach.Y), seed.Z - reach.Z),
                new Cell(seed.X + reach.X, Math.Min(WorldHeight - 1, seed.Y + reach.Y), seed.Z + reach.Z));
            return;
        }
        if (!TryGetSelectionBox(out Cell min, out Cell max)) return;

        Cell a = _selectionA!.Value, b = _selectionB!.Value;
        string block = PlacementBlock.Id;
        int amount = (int)SelectionAmountSlider.Value;
        EditPlan Fill(IEnumerable<Cell> cells)
        {
            var plan = new EditPlan();
            foreach (Cell cell in cells)
            {
                plan.Blocks.Add(new CellEdit(cell, block));
                if (plan.Blocks.Count > BuildToolShapes.MaxCells) throw new ArgumentException("Too big");
                if ((plan.Blocks.Count & 4095) == 0) _selectionOperationCancellation?.Token.ThrowIfCancellationRequested();
            }
            return plan;
        }
        EditPlan Edits(IEnumerable<CellEdit> edits)
        {
            var plan = new EditPlan();
            plan.Blocks.AddRange(edits);
            return plan;
        }

        switch (action)
        {
            case "Walls": StartEditJob(action, _ => Fill(BuildToolShapes.Walls(min, max))); break;
            case "Outline": StartEditJob(action, _ => Fill(BuildToolShapes.Outline(min, max))); break;
            case "Shell" or "Ceiling" or "Pillars" or "Checkerboard":
                StartEditJob(action, _ => Fill(EditPlanning.Pattern(min, max, action)));
                break;
            case "Line": StartEditJob(action, world => Fill(BuildToolShapes.Line(a, b, amount, world.Token))); break;
            case "Flood fill": ApplyFlood(a, min, max); break;
            case "Replace":
                // Variants of a block count as that block.
                string? from = _replaceFromId;
                StartEditJob(action, world => from is null
                    ? Fill(BoxCells(world, min, max))
                    : Edits(BuildToolShapes.Replace(min, max, cell => BaseId(world.Get(cell)), from, block)));
                break;
            case "Hollow": StartEditJob(action, world => Edits(BuildToolShapes.Hollow(min, max, world.Get, amount))); break;
            case "Overlay":
                StartEditJob(action, world => Edits(BuildToolShapes.Overlay(min, max, world.Get, block, amount)));
                break;
            case "Smooth":
                StartEditJob(action, world => Edits(BuildToolShapes.Smooth(min, max, world.Get, Math.Min(amount, 8))));
                break;
            case "Naturalize":
                StartEditJob(action, world => Edits(BuildToolShapes.Naturalize(min, max, world.Get, "grass_block", "dirt", "stone")));
                break;
            case "Scatter":
                // Turns amount/16 of the blocks in the box into the current block.
                int seedValue = Environment.TickCount;
                StartEditJob(action, world => Edits(BuildToolShapes
                    .Scatter(BoxCells(world, min, max), [(block, amount), ("*", 16 - amount)], seedValue)
                    .Where(edit => edit.Id != "*")));
                break;
        }
    }

    // Occupied cells of a box.
    private static IEnumerable<Cell> BoxCells(WorldCopy world, Cell min, Cell max)
    {
        for (int x = min.X; x <= max.X; x++)
        for (int y = min.Y; y <= max.Y; y++)
        for (int z = min.Z; z <= max.Z; z++)
        {
            var cell = new Cell(x, y, z);
            if (world.Get(cell).Length > 0) yield return cell;
        }
    }

    private static string BaseId(string id) =>
        BlockOrientation.TryParse(id, out string baseId, out _) ? baseId : id;

    private void ApplyFlood(Cell start, Cell min, Cell max)
    {
        string block = PlacementBlock.Id;
        StartEditJob("Flood fill", world =>
        {
            var plan = new EditPlan();
            List<Cell> cells = BuildToolShapes.FloodFill(start, world.Get, min, max, 1_000_000, out bool truncated);
            if (truncated) throw new ArgumentException("Too big");
            plan.Blocks.AddRange(cells.Select(cell => new CellEdit(cell, block)));
            return plan;
        });
    }

    private void ApplyCurve()
    {
        if (_curvePoints.Count < 2) { ShowStatus("\u2934 Tap 2+ points"); return; }
        Cell[] points = [.. _curvePoints];
        _curvePoints.Clear();   // the next tap starts a new curve
        string block = PlacementBlock.Id;
        int thickness = (int)SelectionAmountSlider.Value;
        StartEditJob("Curve", world =>
        {
            var plan = new EditPlan();
            plan.Blocks.AddRange(BuildToolShapes.Curve(points, thickness, world.Token).Select(cell => new CellEdit(cell, block)));
            return plan;
        });
    }

    private string SelectedAction =>
        (SelectionActionBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Fill";

    private void ReplaceFrom_Click(object sender, RoutedEventArgs e)
    {
        _replaceFromId = _replaceFromId is null ? BaseId(PlacementBlock.Id) : null;
        ReplaceFromButton.Content = _replaceFromId is null ? "From: Any" : $"From: {SelectedBlock.Name}";
    }

    private async void CopySelection_Click(object sender, RoutedEventArgs e) => await CopySelectionAsync();

    private async Task<bool> CopySelectionAsync()
    {
        if (_selectionOperationInProgress || !TryGetSelectionBox(out Cell min, out Cell max)) return false;
        return await CopyBoxAsync(min, max);
    }

    private async Task<bool> CopyBoxAsync(Cell min, Cell max)
    {
        VoxelClip? clip = await CaptureClipAsync(min, max);
        if (clip is null) return false;
        if (clip.BlockCount == 0 && clip.MicroCount == 0) { ShowStatus("Empty"); return false; }
        _clipboard = clip;
        ShowStatus($"\u2398 {clip.SizeX}\u00D7{clip.SizeY}\u00D7{clip.SizeZ}");
        return true;
    }

    private async void CutSelection_Click(object sender, RoutedEventArgs e) => await CutSelectionAsync();

    private async Task CutSelectionAsync()
    {
        // The selection is only visible, and so only cut, in the modes that use it.
        if (!BuildModeRules.UsesRegionSelection(_editorMode) || _selectionOperationInProgress ||
            !TryGetSelectionBox(out Cell min, out Cell max)) return;
        // Erase exactly what was copied, even if the selection moves while copying.
        long revision = _voxelRevision;
        if (!await CopyBoxAsync(min, max)) return;
        if (_voxelRevision != revision) { ShowStatus("Stopped"); return; }
        StartEditJob("Cut", world =>
        {
            var plan = new EditPlan();
            AddErase(plan, world, min, max);
            return plan;
        });
    }

    private void PasteSelection_Click(object sender, RoutedEventArgs e) => PasteClipboard();

    private void PasteClipboard()
    {
        if (_clipboard is null) { ShowStatus("Copy first"); return; }
        SetGhost(_clipboard, GhostKind.Paste);
    }

    private async void MoveSelection_Click(object sender, RoutedEventArgs e)
    {
        if (_selectionOperationInProgress || !TryGetSelectionBox(out Cell min, out Cell max)) return;
        long revision = _voxelRevision;
        VoxelClip? clip = await CaptureClipAsync(min, max);
        if (clip is null || _voxelRevision != revision) return;
        SetGhost(clip, GhostKind.Move);
        _moveSource = (min, max);
        _moveRevision = revision;
    }

    private async void RotateSelection_Click(object sender, RoutedEventArgs e) =>
        await TransformSelectionAsync("Rotate", clip => clip.RotateY(1, EditPlanning.OrientId));

    private async void FlipSelection_Click(object sender, RoutedEventArgs e) =>
        await TransformSelectionAsync("Flip", clip => clip.FlipY(EditPlanning.OrientId));

    private async void MirrorSelectionX_Click(object sender, RoutedEventArgs e) => await MirrorSelectionAsync(ClipMirrorAxis.X);

    private async void MirrorSelectionZ_Click(object sender, RoutedEventArgs e) => await MirrorSelectionAsync(ClipMirrorAxis.Z);

    private async Task MirrorSelectionAsync(ClipMirrorAxis axis) =>
        await TransformSelectionAsync("Mirror", MirrorTransform(axis));

    /// <summary>Turns or mirrors the content of the selection around its minimum corner.</summary>
    private async Task TransformSelectionAsync(string name, Func<VoxelClip, VoxelClip> transform)
    {
        if (_selectionOperationInProgress || !TryGetSelectionBox(out Cell min, out Cell max)) return;
        long revision = _voxelRevision;
        VoxelClip? clip = await CaptureClipAsync(min, max);
        if (clip is null || _voxelRevision != revision) return;
        VoxelClip result;
        try { result = await Task.Run(() => transform(clip)); }
        catch (OutOfMemoryException) { ShowStatus("Too big"); return; }
        if (_selectionOperationInProgress || _voxelRevision != revision) return;
        // The source is erased, so nothing of the result may fall outside the world.
        if (!WorldLimits.TryClampOrigin(min, result.SizeX, result.SizeY, result.SizeZ, WorldHeight,
                MaxHorizontalBlockCoordinate, out Cell inside) || inside != min)
        {
            ShowStatus("Outside world");
            return;
        }
        var newMax = new Cell(min.X + result.SizeX - 1, min.Y + result.SizeY - 1, min.Z + result.SizeZ - 1);
        _selectionOperationTask = RunEditJobAsync(name, world =>
        {
            var plan = new EditPlan();
            AddErase(plan, world, min, max);
            AddClip(plan, result, min, world.Token);
            return plan;
        });
        if (await (Task<bool>)_selectionOperationTask)
        {
            _selectionA = min;
            _selectionB = newMax;
            UpdateSelectionInfo();
            UpdateSelectionVisual();
        }
    }

    /// <summary>
    /// The mirror as a function safe to run off the UI thread: the block shapes are
    /// collected here, the transform only reads them.
    /// </summary>
    private Func<VoxelClip, VoxelClip> MirrorTransform(ClipMirrorAxis axis)
    {
        var shapes = new Dictionary<string, (bool[] Voxels, byte[]? Materials)>(StringComparer.OrdinalIgnoreCase);
        foreach (BlockDefinition block in _blocks)
            if (block.CustomShapeVoxels is { Length: 4096 } voxels)
                shapes[block.Id] = (voxels, block.CustomShapeMaterials);
        return clip =>
        {
            VoxelClip result = clip.Mirror(axis, EditPlanning.OrientId, id =>
            {
                // A variant not made yet has the shape of its base, turned.
                bool turned = false;
                BlockOrientation orientation = default;
                if (!shapes.TryGetValue(id, out var found))
                {
                    if (!BlockOrientation.TryParse(id, out string baseId, out orientation) ||
                        !shapes.TryGetValue(baseId, out found)) return null;
                    turned = true;
                }
                bool[] voxels = turned ? orientation.Apply(found.Voxels) : found.Voxels;
                byte[]? materials = turned && found.Materials is not null ? orientation.Apply(found.Materials) : found.Materials;
                var shape = new ushort[4096];
                for (int i = 0; i < 4096; i++)
                    if (voxels[i]) shape[i] = (ushort)(1 + (materials?[i] ?? 0));
                return shape;
            }, out int unmatched);
            if (unmatched > 0) Dispatcher.BeginInvoke(() => ShowStatus("Partly mirrored"));
            return result;
        };
    }

    /// <summary>Repeats the selection away from the camera, along its main view axis.</summary>
    private async void StackSelection_Click(object sender, RoutedEventArgs e)
    {
        if (_selectionOperationInProgress || !TryGetSelectionBox(out Cell min, out Cell max)) return;
        Vector3D look = (CurrentCamera as ProjectionCamera)?.LookDirection ?? new Vector3D(0, 0, -1);
        look.Normalize();
        // Looking moderately down still stacks sideways.
        Cell direction = Math.Abs(look.Y) > 0.8 ? new Cell(0, Math.Sign(look.Y), 0)
            : Math.Abs(look.X) >= Math.Abs(look.Z) ? new Cell(Math.Sign(look.X), 0, 0) : new Cell(0, 0, Math.Sign(look.Z));
        int count = (int)SelectionAmountSlider.Value;
        long revision = _voxelRevision;
        VoxelClip? clip = await CaptureClipAsync(min, max);
        if (clip is null || _voxelRevision != revision) return;
        if ((long)(clip.BlockCount + clip.MicroCount) * count > VoxelClip.MaxCells) { ShowStatus("Too big"); return; }
        StartEditJob("Stack", world =>
        {
            var plan = new EditPlan();
            foreach (Cell offset in BuildToolShapes.StackOffsets(clip.SizeX, clip.SizeY, clip.SizeZ, direction, count))
                AddClip(plan, clip, new Cell(min.X + offset.X, min.Y + offset.Y, min.Z + offset.Z), world.Token);
            return plan;
        });
    }

    private void SelectionAmount_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SelectionAmountValue is not null) SelectionAmountValue.Text = ((int)e.NewValue).ToString();
    }
}

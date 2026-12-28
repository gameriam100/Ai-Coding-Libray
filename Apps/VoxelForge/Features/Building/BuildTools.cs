using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Media3D;

namespace VoxelForge.Native;

/// <summary>
/// Selection tools and the clipboard. A tool reads a private copy of the world off the
/// UI thread and returns an edit plan; the result is prepared off the UI thread too and
/// swapped in as one undo step (WorldApply.cs).
/// </summary>
public partial class MainWindow
{
    private VoxelClip? _clipboard;
    private string? _replaceFromId;
    private readonly List<Cell> _curvePoints = [];

    private sealed class EditPlan
    {
        /// <summary>Applied in this order: boxes erased, boxes filled, single blocks, clips (their air keeps what is there).</summary>
        public List<(Cell Min, Cell Max)> Erase { get; } = [];
        public List<(Cell Min, Cell Max, string Id)> Boxes { get; } = [];
        public List<CellEdit> Blocks { get; } = [];
        public List<(VoxelClip Clip, Cell Origin)> Clips { get; } = [];
        /// <summary>Cells the clips leave as they are (the player stands there).</summary>
        public HashSet<Cell> ClipSkips { get; } = [];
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

    /// <summary>A filled box as one vertical run per column, leaving out the given cells.</summary>
    private static void AddBoxRuns(EditOps ops, Cell min, Cell max, ushort material, IReadOnlySet<Cell> skip,
        CancellationToken token)
    {
        var skipColumns = skip.Select(cell => (cell.X, cell.Z)).ToHashSet();
        for (int x = min.X; x <= max.X; x++)
        {
            token.ThrowIfCancellationRequested();
            for (int z = min.Z; z <= max.Z; z++)
            {
                if (!skipColumns.Contains((x, z)))
                {
                    ops.Runs.Add((x, z, min.Y, max.Y - min.Y + 1, material));
                    continue;
                }
                for (int y = min.Y; y <= max.Y; y++)
                    if (!skip.Contains(new Cell(x, y, z))) ops.Runs.Add((x, z, y, 1, material));
            }
        }
    }

    private static MicroVoxelRegionBounds MicroBounds(Cell min, Cell max) => new(
        checked(min.X * 16), checked(min.Y * 16), checked(min.Z * 16),
        checked(max.X * 16 + 15), checked(max.Y * 16 + 15), checked(max.Z * 16 + 15));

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

    /// <summary>
    /// Computes a plan and its result off the UI thread and swaps it in at once. Nothing
    /// is applied if the world changed meanwhile, and undo is only recorded when something
    /// changes.
    /// </summary>
    private async Task<bool> RunEditJobAsync(string name, Func<WorldCopy, EditPlan> compute)
    {
        if (_selectionOperationInProgress) return false;
        var cancellation = new CancellationTokenSource();
        _selectionOperationCancellation = cancellation;
        _selectionOperationInProgress = true;
        SelectionApplyButton.IsEnabled = false;
        CancelSelectionOperationButton.IsEnabled = true;
        SelectionOperationProgressText.Text = $"{name}\u2026";
        SelectionOperationProgressBar.IsIndeterminate = true;
        // Shown only for a long job: showing and hiding it lays out the window twice.
        var progress = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        progress.Tick += (_, _) =>
        {
            progress.Stop();
            SelectionOperationProgressPanel.Visibility = Visibility.Visible;
        };
        progress.Start();

        bool completed = false;
        string? message = null;
        BeginAutosaveBatch();
        try
        {
            CancellationToken token = cancellation.Token;
            long revision = _voxelRevision;
            void StillCurrent()
            {
                token.ThrowIfCancellationRequested();
                if (_voxelRevision != revision) throw new SelectionOperationInterruptedException();
            }

            WorldCopy world = CopyWorld() with { Token = token };
            (EditPlan plan, List<string> ids) = await Task.Run(() =>
            {
                EditPlan made = compute(world);
                var used = new HashSet<string>(StringComparer.Ordinal);
                foreach ((_, _, string id) in made.Boxes) used.Add(id);
                foreach (CellEdit edit in made.Blocks) used.Add(edit.Id);
                foreach ((VoxelClip clip, _) in made.Clips) used.UnionWith(clip.Palette);
                used.Remove("");
                return (made, used.ToList());
            });
            StillCurrent();

            // Ids become materials here: variants and colour blocks are created on demand.
            var blocksById = _blocks.ToDictionary(block => block.Id, StringComparer.OrdinalIgnoreCase);
            var materials = new Dictionary<string, ushort>(StringComparer.Ordinal) { [""] = 0 };
            int unknown = 0;
            foreach (string id in ids)
            {
                if (!TryResolveBlock(id, blocksById, out BlockDefinition? block) ||
                    (_isBuildingCustomBlock && block.CustomShapeVoxels is not null))
                {
                    unknown++;
                    continue;
                }
                ReviveBlock(block);
                materials[id] = _materials.GetId(block);
            }

            EditWorld bounds = EditBounds;
            // Nothing is built into the player.
            HashSet<Cell> body = PlayerBody()?.Cells().ToHashSet() ?? [];
            var (ops, columns) = await Task.Run(() =>
            {
                var made = new EditOps();
                made.Erase.AddRange(plan.Erase);
                made.Keep.UnionWith(body);
                foreach ((Cell min, Cell max, string id) in plan.Boxes)
                    if (materials.TryGetValue(id, out ushort filled))
                    {
                        // What the box held in small blocks goes too.
                        made.EraseMicro.Add((min, max));
                        AddBoxRuns(made, min, max, filled, body, token);
                    }
                // An unknown id leaves its cell alone.
                foreach (BlockRun run in EditPlanning.Runs(plan.Blocks.Where(edit =>
                    materials.ContainsKey(edit.Id) && (edit.Id.Length == 0 || !body.Contains(edit.Cell)))))
                    made.Runs.Add((run.X, run.Z, run.StartY, run.Length, materials[run.Id]));
                foreach ((VoxelClip clip, Cell origin) in plan.Clips)
                    made.Clips.Add(new ClipStamp(clip, origin,
                        clip.Palette.Select(id => materials.GetValueOrDefault(id)).ToArray(),
                        plan.ClipSkips.Count > 0 ? plan.ClipSkips : null));
                return (made, EditCompiler.Footprint(made, bounds, token));
            });
            StillCurrent();

            EditSource source = CaptureEditSource(columns);
            Dictionary<ushort, bool[]> shapes = CaptureCustomShapes();
            // The 3D Maker reads single cells only.
            int compactMinimum = _isBuildingCustomBlock ? int.MaxValue : WorldLimits.CompactPageCells;
            PreparedEdit prepared = await Task.Run(() => PrepareEdit(source,
                EditCompiler.Compile(source, ops, bounds, compactMinimum, token), shapes, _customShapeCollision, token));
            StillCurrent();
            if (unknown > 0) message = $"{name}: {unknown} unknown";

            if (prepared.Target.IsEmpty)
            {
                message ??= $"{name}: nothing to change";
                return false;
            }
            if (!FitsWorldLimits(prepared))
            {
                message = "World full";
                return false;
            }

            PushUndo();
            _strokeUndoCaptured = false;
            SwapInEdit(prepared);
            completed = true;
            List<Cell> placed = prepared.Analysis.ChangedCellSample.Where(_voxels.ContainsKey).ToList();
            if (placed.Count > 0) EmitEditFeedback(placed, placing: true);
            ScheduleAutosave();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            message = "Canceled";
        }
        catch (SelectionOperationInterruptedException)
        {
            message = "Stopped";
        }
        catch (Exception exception) when (exception is OutOfMemoryException ||
            exception is ArgumentException { Message: "Too big" })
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
            progress.Stop();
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

    private bool FitsWorldLimits(PreparedEdit edit)
    {
        EditAnalysis change = edit.Analysis;
        int lightsAdded = 0, lightsRemoved = 0;
        foreach ((Cell cell, LightValue? light) in edit.Target.Lights)
        {
            bool had = _blockAttributes.ContainsKey(cell);
            if (light is not null && !had) lightsAdded++;
            else if (light is null && had) lightsRemoved++;
        }
        long regions = (edit.Target.Regions?.Length - _smallVoxels.CompressedRegionCount) ?? 0;
        return WorldLimits.Fits(_voxels.Count, change.BlocksAdded, change.BlocksRemoved, WorldLimits.MaxBlocks) &&
            WorldLimits.Fits(_smallVoxels.MaterializedCount, Math.Max(0, change.SingleMicroDelta),
                Math.Max(0, -change.SingleMicroDelta), WorldLimits.MaxSingleMicro) &&
            WorldLimits.Fits(_smallVoxels.CompressedRegionCount, Math.Max(0, regions), Math.Max(0, -regions),
                WorldLimits.MaxPatternRegions) &&
            WorldLimits.Fits(_blockAttributes.Count, lightsAdded, lightsRemoved, WorldLimits.MaxLights);
    }

    private void StartEditJob(string name, Func<WorldCopy, EditPlan> compute)
    {
        if (!_selectionOperationInProgress)
            _selectionOperationTask = RunEditJobAsync(name, compute);
    }

    /// <summary>Fill and Clear take a box of any size: only what is really there costs time.</summary>
    private void ApplyBoxAction(bool fill)
    {
        if (_selectionA is not Cell a || _selectionB is not Cell b)
        {
            ShowStatus("\u2B1A Pick 2 corners");
            return;
        }
        (Cell min, Cell max) = Corners(a, b);
        if (!fill)
        {
            PlayUi("tool_delete_selection");
            StartEditJob("Clear", _ =>
            {
                var plan = new EditPlan();
                plan.Erase.Add((min, max));
                return plan;
            });
            return;
        }

        BlockDefinition block = PlacementBlock;
        if (!CanBeBuilt(block))
        {
            ShowStatus(_isBuildingCustomBlock ? "No 3D blocks here" : "Empty 3D block");
            return;
        }
        // Counted before anything is prepared: a huge box must not take long only to be refused.
        EditWorld world = EditBounds;
        min = new Cell(Math.Max(min.X, world.MinHorizontal), Math.Max(min.Y, 0), Math.Max(min.Z, world.MinHorizontal));
        max = new Cell(Math.Min(max.X, world.MaxHorizontal), Math.Min(max.Y, world.Height - 1), Math.Min(max.Z, world.MaxHorizontal));
        if (min.X > max.X || min.Y > max.Y || min.Z > max.Z) { ShowStatus("Outside world"); return; }
        double volume = ((double)max.X - min.X + 1) * ((double)max.Y - min.Y + 1) * ((double)max.Z - min.Z + 1);
        long present = _voxels.Count + volume <= WorldLimits.MaxBlocks ? 0
            : _voxels.EnumerateOccupiedSpansInRegion(min.X, max.X, min.Y, max.Y + 1, min.Z, max.Z)
                .Sum(span => (long)(Math.Min(span.StartY + span.Length, max.Y + 1) - Math.Max(span.StartY, min.Y)));
        if (volume - present > Math.Max(0, WorldLimits.MaxBlocks - _voxels.Count))
        {
            ShowStatus("World full");
            return;
        }
        PlayUi("tool_fill");
        StartEditJob("Fill", _ =>
        {
            var plan = new EditPlan();
            plan.Boxes.Add((min, max, block.Id));
            return plan;
        });
    }

    private void ApplySelectionTool(string action)
    {
        if (action is "Fill" or "Clear") { ApplyBoxAction(action == "Fill"); return; }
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
        PlayUi("tool_copy");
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
        StartEditJob("Cut", _ =>
        {
            var plan = new EditPlan();
            plan.Erase.Add((min, max));
            return plan;
        });
    }

    private void PasteSelection_Click(object sender, RoutedEventArgs e) => PasteClipboard();

    private void PasteClipboard()
    {
        if (_clipboard is null) { PlayUi("ui_error"); ShowStatus("Copy first"); return; }
        PlayUi("tool_paste");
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
        if (!WorldLimits.TryClampOrigin(min, result.SizeX, result.SizeY, result.SizeZ, EditBounds,
                out Cell inside) || inside != min)
        {
            ShowStatus("Outside world");
            return;
        }
        var newMax = new Cell(min.X + result.SizeX - 1, min.Y + result.SizeY - 1, min.Z + result.SizeZ - 1);
        _selectionOperationTask = RunEditJobAsync(name, _ =>
        {
            var plan = new EditPlan();
            plan.Erase.Add((min, max));
            plan.Clips.Add((result, min));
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
        StartEditJob("Stack", _ =>
        {
            var plan = new EditPlan();
            foreach (Cell offset in BuildToolShapes.StackOffsets(clip.SizeX, clip.SizeY, clip.SizeZ, direction, count))
                plan.Clips.Add((clip, new Cell(min.X + offset.X, min.Y + offset.Y, min.Z + offset.Z)));
            return plan;
        });
    }

    private void SelectionAmount_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SelectionAmountValue is not null) SelectionAmountValue.Text = ((int)e.NewValue).ToString();
    }
}

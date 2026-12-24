using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private readonly DispatcherTimer _sessionTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(3) };
    private readonly Dictionary<string, string> _sessionWritten = new();
    private bool _sessionReady;
    private bool _makerDraftActive;

    private string SessionPath => Path.Combine(AppDataFolder, "session.json");
    private string ViewPath => Path.Combine(ActiveWorldFolder, "view.json");
    private string MakerDraftPath => Path.Combine(ActiveWorldFolder, "maker-draft.json");

    private sealed record SessionDto(int HotbarIndex, string Category, bool PaletteOpen, int PaletteIndex,
        int SelectionAction, double? SkyTime, double Left, double Top, double Width, double Height, bool Maximized);
    private sealed record ViewDto(double[] Eye, double Yaw, double Pitch, Cell? SelectionA, Cell? SelectionB, bool SelectionVisible);
    private sealed record DraftVoxel(int X, int Y, int Z, string Id, bool Solid, byte R, byte G, byte B);
    private sealed record DraftDto(string Name, List<DraftVoxel> Blocks, List<DraftVoxel> Small);

    private void StartSessionSaving()
    {
        RestoreSession();
        RestoreWorldState();
        _sessionReady = true;
        _sessionTimer.Tick += (_, _) => SaveSessionState();
        _sessionTimer.Start();
    }

    private void PauseSessionSaving()
    {
        SaveSessionState();
        _sessionReady = false;
        _makerDraftActive = false;
    }

    private void ResumeSessionSaving()
    {
        RestoreWorldState();
        _sessionReady = true;
    }

    private void SaveSessionState()
    {
        if (!_sessionReady || _loadingProject) return;
        try
        {
            Rect bounds = RestoreBounds.IsEmpty ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            WriteIfChanged(SessionPath, new SessionDto(_hotbarIndex, _activeCategory,
                BlockPaletteScreen.Visibility == Visibility.Visible, _activePaletteIndex,
                SelectionActionBox.SelectedIndex, _renderBackend.GetSkyTime() ?? _savedSkyTime,
                bounds.Left, bounds.Top, bounds.Width, bounds.Height, WindowState == WindowState.Maximized));

            if (_isBuildingCustomBlock)
            {
                WriteIfChanged(MakerDraftPath, CaptureMakerDraft());
                _makerDraftActive = true;
                return;
            }
            if (_makerDraftActive)
            {
                File.Delete(MakerDraftPath);
                _sessionWritten.Remove(MakerDraftPath);
                _makerDraftActive = false;
            }
            WriteIfChanged(ViewPath, new ViewDto(new[] { _cameraEye.X, _cameraEye.Y, _cameraEye.Z },
                _yaw, _pitch, _selectionA, _selectionB, _selectionVisible));
        }
        catch (Exception ex) { LogUserSettingsFailure("session save", ex); }
    }

    private void WriteIfChanged<T>(string path, T data)
    {
        string json = JsonSerializer.Serialize(data, JsonOptions);
        if (_sessionWritten.TryGetValue(path, out string? last) && last == json) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", json);
        File.Move(path + ".tmp", path, true);
        _sessionWritten[path] = json;
    }

    private T? ReadSessionFile<T>(string path) where T : class =>
        File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOptions) : null;

    private void RestoreSession()
    {
        try
        {
            if (ReadSessionFile<SessionDto>(SessionPath) is not { } data) return;
            _hotbarIndex = Math.Clamp(data.HotbarIndex, 0, HotbarSize - 1);
            _activeCategory = data.Category;
            PopulateBlockPalette();
            _activePaletteIndex = Math.Clamp(data.PaletteIndex, 0, Math.Max(0, GetActivePaletteBlocks().Count - 1));
            if (data.PaletteOpen)
            {
                BlockPaletteTitle.Text = data.Category switch { "terrain" => "Nature", "wool" => "Wool", "color" => "Color Blocks", "custom" => "Custom Blocks", _ => "Concrete" };
                BlockHomeScreen.Visibility = Visibility.Collapsed;
                BlockPaletteScreen.Visibility = Visibility.Visible;
            }
            SelectionActionBox.SelectedIndex = data.SelectionAction;
            if (data.SkyTime is double time && time >= 0 && time < 1)
            {
                _savedSkyTime = time;
                _renderBackend.SetSkyTime(time);
            }
            var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            if (data.Width >= MinWidth && data.Height >= MinHeight && screen.Contains(new Point(data.Left + 40, data.Top + 10)))
            {
                Left = data.Left; Top = data.Top; Width = data.Width; Height = data.Height;
            }
            if (data.Maximized) WindowState = WindowState.Maximized;
        }
        catch (Exception ex) { LogUserSettingsFailure("session load", ex); }
    }

    private void RestoreWorldState()
    {
        try
        {
            if (ReadSessionFile<ViewDto>(ViewPath) is { Eye.Length: 3 } view)
            {
                _cameraEye = new Point3D(view.Eye[0], view.Eye[1], view.Eye[2]);
                _yaw = view.Yaw; _pitch = view.Pitch;
                _hasInteractiveCameraPose = true;
                _selectionA = view.SelectionA; _selectionB = view.SelectionB; _selectionVisible = view.SelectionVisible;
                _suppressUiEvents = true;
                SelectionVisibleBox.IsChecked = _selectionVisible;
                _suppressUiEvents = false;
                UpdateCamera();
                UpdateSelectionInfo();
                UpdateSelectionVisual();
                UpdateChunkVisibility(true);
            }
            if (!_isBuildingCustomBlock && ReadSessionFile<DraftDto>(MakerDraftPath) is { } draft)
                RestoreMakerDraft(draft);
        }
        catch (Exception ex) { LogUserSettingsFailure("view load", ex); }
    }

    private DraftDto CaptureMakerDraft()
    {
        static DraftVoxel Voxel(int x, int y, int z, BlockDefinition b) =>
            new(x, y, z, b.Id, b.ColorSourceId == SolidColorSource, b.Color.R, b.Color.G, b.Color.B);
        string name = FindName("CustomBlockNameBox") is System.Windows.Controls.TextBox box ? box.Text : _customBlockName;
        var blocks = new List<DraftVoxel>();
        foreach (var pair in _voxels) blocks.Add(Voxel(pair.Key.X, pair.Key.Y, pair.Key.Z, pair.Value));
        var small = new List<DraftVoxel>();
        foreach (var pair in _smallVoxels) small.Add(Voxel(pair.Key.X, pair.Key.Y, pair.Key.Z, _materials.GetBlock(pair.Value)));
        return new DraftDto(name, blocks, small);
    }

    private void RestoreMakerDraft(DraftDto draft)
    {
        EnterCustomBlockBuildChunk();
        BlockDefinition Resolve(DraftVoxel v) =>
            v.Solid ? CreateSolidColorBlock(Color.FromRgb(v.R, v.G, v.B)) : FindBlock(v.Id);
        var blocks = draft.Blocks.Select(v => new KeyValuePair<Cell, BlockDefinition>(new Cell(v.X, v.Y, v.Z), Resolve(v))).ToList();
        var small = draft.Small.Select(v => (Cell: new MicroCell(v.X, v.Y, v.Z), Block: Resolve(v))).ToList();
        _glAtlasRevision++;
        _voxels.ReplaceAll(blocks);
        foreach (var item in small) _smallVoxels[item.Cell] = _materials.GetId(item.Block);
        if (FindName("CustomBlockNameBox") is System.Windows.Controls.TextBox box) box.Text = draft.Name;
        _makerDraftActive = true;
        RebuildWorldVisuals();
        UpdateStats();
    }
}

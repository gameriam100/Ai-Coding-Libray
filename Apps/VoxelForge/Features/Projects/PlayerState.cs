namespace VoxelForge.Native;

public partial class MainWindow
{
    /// <summary>What is the player's, not the world's, among the things a project file holds.</summary>
    private sealed record PlayerState(
        string[] Favorites, string[] Recent, BlockDefinition Selected, string BrushMode, string EditorMode,
        bool SelectionMode, bool Connected, string DrawingPlane, string BrushShape, int BrushSize,
        bool MirrorX, bool MirrorY, double MoveSpeed, double Sensitivity, double FieldOfView, double Range,
        bool InfiniteRange, bool NoClip, bool TwoD, bool PlaceSounds, bool BreakSounds, bool Particles,
        double Volume, string Tab);

    private PlayerState CapturePlayerState() => new(
        [.. _favoriteIds], [.. _recentIds], SelectedBlock, _brushMode, _editorMode,
        _selectionModeEnabled, _connectedBlocks, _drawingPlane, _brushShape, _brushSize,
        _mirrorX, _mirrorY, _moveSpeed, _mouseSensitivity, _fieldOfView, _blockRange,
        _infiniteRange, _noClip, _twoDMode, _placeSounds, _breakSounds, _particlesEnabled,
        _effectsVolume, _activeTab);

    private void RestorePlayerState(PlayerState state)
    {
        _favoriteIds.Clear();
        _favoriteIds.UnionWith(state.Favorites);
        _recentIds.Clear();
        foreach (string id in state.Recent) _recentIds.AddLast(id);
        // A custom block of the old world may not exist here.
        if (!state.Selected.IsDeleted) SelectedBlock = state.Selected;
        _brushMode = state.BrushMode; _editorMode = state.EditorMode;
        _selectionModeEnabled = state.SelectionMode; _connectedBlocks = state.Connected;
        _drawingPlane = state.DrawingPlane; _brushShape = state.BrushShape; _brushSize = state.BrushSize;
        _mirrorX = state.MirrorX; _mirrorY = state.MirrorY;
        _moveSpeed = state.MoveSpeed; _mouseSensitivity = state.Sensitivity;
        _fieldOfView = state.FieldOfView; _blockRange = state.Range; _infiniteRange = state.InfiniteRange;
        _noClip = state.NoClip; _twoDMode = state.TwoD;
        _placeSounds = state.PlaceSounds; _breakSounds = state.BreakSounds;
        _particlesEnabled = state.Particles; _effectsVolume = state.Volume;
        _activeTab = state.Tab;
    }
}

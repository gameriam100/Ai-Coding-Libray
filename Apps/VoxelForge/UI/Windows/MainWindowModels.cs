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

public partial class MainWindow : Window
{
    private readonly record struct RenderChunkKey(int X, int Y, int Z);

    private readonly record struct SkylightHeightSnapshot(
        int[] SurfaceHeights, int MinX, int MinZ, int SizeX, int SizeZ)
    {
        public int GetSurfaceHeight(int x, int z)
        {
            int sx = x - MinX, sz = z - MinZ;
            if ((uint)sx >= (uint)SizeX || (uint)sz >= (uint)SizeZ)
                return -1;
            return SurfaceHeights[sx + SizeX * sz];
        }
    }

    private readonly struct GreedyQuad
    {
        private readonly Point3D _p0, _p1, _p2, _p3;
        private readonly Point _uv0, _uv1, _uv2, _uv3;
        public Vector3D Normal { get; }

        public GreedyQuad(Point3D p0, Point3D p1, Point3D p2, Point3D p3, Vector3D normal,
            Point uv0, Point uv1, Point uv2, Point uv3)
        {
            _p0 = p0; _p1 = p1; _p2 = p2; _p3 = p3; Normal = normal;
            _uv0 = uv0; _uv1 = uv1; _uv2 = uv2; _uv3 = uv3;
        }

        public Point3D GetPoint(int index) => index switch
        {
            0 => _p0, 1 => _p1, 2 => _p2, _ => _p3
        };

        public Point GetUv(int index) => index switch
        {
            0 => _uv0, 1 => _uv1, 2 => _uv2, _ => _uv3
        };
    }

    private readonly record struct BlockCellSnapshot(Cell Cell, string BlockId);
    private readonly record struct BlockAttributeState(bool LightEnabled, int LightRange);
    private readonly record struct BlockLightSource(Cell Cell, int Range);
    private readonly record struct SmallBlockSnapshot(MicroCell Cell, string BlockId);
    private readonly record struct MicroCell(int X, int Y, int Z);
    private readonly record struct SurfaceKey(int TextureLayer, int Face, int Plane, int SunlightBucket, byte BlockLightBucket);
    private readonly record struct FaceCell(int U, int V);
    private readonly record struct Ray3D(Point3D Origin, Vector3D Direction);
    private sealed record HitInfo(Cell Cell, Vector3D Normal, Point3D Point, bool IsFloor, double Distance, MicroCell? SmallCell = null);
    private sealed class BlockDto { public int X { get; set; } public int Y { get; set; } public int Z { get; set; } public string Id { get; set; } = ""; }
    private sealed class SmallBlockDto { public int X { get; set; } public int Y { get; set; } public int Z { get; set; } public string Id { get; set; } = ""; }
    private sealed class BlockAttributeDto { public int X { get; set; } public int Y { get; set; } public int Z { get; set; } public bool LightEnabled { get; set; } public int LightRange { get; set; } = 6; }
    private sealed class ColorBlockTintDto { public string Id { get; set; } = ""; public int R { get; set; } = 255; public int G { get; set; } = 255; public int B { get; set; } = 255; }
    private sealed class CustomColorBlockDto { public string Id { get; set; } = ""; public string SourceId { get; set; } = ""; public int R { get; set; } = 255; public int G { get; set; } = 255; public int B { get; set; } = 255; }
    private sealed class CustomTextureBlockDto
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "Custom Block";
        public string TopPixels { get; set; } = "";
        public string MiddlePixels { get; set; } = "";
        public string BottomPixels { get; set; } = "";
        public string ShapeBits { get; set; } = "";
        public string ShapeMaterials { get; set; } = "";
        public List<string> ShapeColors { get; set; } = [];
    }
    private sealed class ProjectDto
    {
        public int ChunkCount { get; set; } = 1;
        public List<BlockDto> Blocks { get; set; } = [];
        public List<SmallBlockDto> SmallBlocks { get; set; } = [];
        public List<MicroVoxelRegionArchiveRecord> MicroVoxelRegions { get; set; } = [];
        public List<BlockAttributeDto> BlockAttributes { get; set; } = [];
        public List<ColorBlockTintDto> ColorBlockTints { get; set; } = [];
        /// <summary>Current colour of each palette colour tile; placed cells use their own ids.</summary>
        public List<ColorBlockTintDto> TileColors { get; set; } = [];
        public List<CustomColorBlockDto> CustomColorBlocks { get; set; } = [];
        public List<CustomTextureBlockDto> CustomTextureBlocks { get; set; } = [];
        public string SelectedBlockId { get; set; } = "grass_block";
        public string BrushMode { get; set; } = "Vanilla";
        public string DrawingPlane { get; set; } = "Floor";
        public string BrushShape { get; set; } = "Cube";
        public int BrushSize { get; set; } = 1;
        public bool MirrorX { get; set; }
        public bool MirrorY { get; set; }
        public bool ConnectedBlocks { get; set; }
        public Cell? SelectionA { get; set; }
        public Cell? SelectionB { get; set; }
        public bool SelectionVisible { get; set; } = true;
        public double MoveSpeed { get; set; } = 1;
        public double MouseSensitivity { get; set; } = 1;
        public int MouseSensitivityScaleVersion { get; set; }
        public double FieldOfView { get; set; } = 70;
        public double BlockRange { get; set; } = 6;
        public bool InfiniteRange { get; set; }
        public bool NoClip { get; set; }
        public bool TwoDMode { get; set; }
        public bool PlaceSounds { get; set; } = true;
        public bool BreakSounds { get; set; } = true;
        public bool Particles { get; set; } = true;
        public double EffectsVolume { get; set; } = 0.6;
        public double[] CameraEye { get; set; } = [8, 5, 28];
        public double Yaw { get; set; } = 0.78;
        public double Pitch { get; set; } = 0.48;
        public List<string> Favorites { get; set; } = [];
        public List<string> Recent { get; set; } = [];
        public string ActiveTab { get; set; } = "blocks";
        public string ExportName { get; set; } = "my_chunk_build";
    }
    private sealed class UserSettingsDto
    {
        public int ChunkCount { get; set; } = 1;
        public string SelectedBlockId { get; set; } = "grass_block";
        public string BrushMode { get; set; } = "Vanilla";
        public string EditorMode { get; set; } = "";
        public bool SelectionModeEnabled { get; set; }
        public string DrawingPlane { get; set; } = "Floor";
        public string BrushShape { get; set; } = "Cube";
        public int BrushSize { get; set; } = 1;
        public bool MirrorX { get; set; }
        public bool MirrorY { get; set; }
        public bool ConnectedBlocks { get; set; }
        public double MoveSpeed { get; set; } = 1;
        public double MouseSensitivity { get; set; } = 1;
        public int MouseSensitivityScaleVersion { get; set; }
        public double FieldOfView { get; set; } = 70;
        public double BlockRange { get; set; } = 6;
        public bool InfiniteRange { get; set; }
        public bool NoClip { get; set; }
        public bool TwoDMode { get; set; }
        public bool PlaceSounds { get; set; } = true;
        public bool BreakSounds { get; set; } = true;
        public bool Particles { get; set; } = true;
        public double EffectsVolume { get; set; } = 0.6;
        public bool IsPinned { get; set; }
        public string ActiveTab { get; set; } = "blocks";
        public string ActiveSettingsPage { get; set; } = "menu";
        public string ActiveWorldId { get; set; } = "";
        public int MaxFrameRate { get; set; } = 60;
        public int AntiAliasingSamples { get; set; }
        public double RenderDistanceBlocks { get; set; } = DefaultRenderDistance;
        public int VerticalRenderDistanceChunks { get; set; } = DefaultVerticalRenderDistanceChunks;
        public double RenderResolutionScale { get; set; } = 1.0;
        public int RenderScaleMigrationVersion { get; set; }
        public int MotionResolutionPercent { get; set; }
        public int VisualQualityMigrationVersion { get; set; }
        public int SkylightLightingVersion { get; set; }
        public bool ShowEditorGrid { get; set; } = true;
        public int GridDetail { get; set; } = 2;
        public bool RenderSkyEnabled { get; set; } = true;
        public bool RenderVoidEnabled { get; set; } = true;
        public bool RenderFloorEnabled { get; set; } = true;
        public bool RenderGridEnabled { get; set; } = true;
        public bool RenderChunksEnabled { get; set; } = true;
        public bool GridRegionCacheEnabled { get; set; } = true;
        public bool PixelCrispUpscalingEnabled { get; set; } = true;
        public bool GreedyMeshingEnabled { get; set; } = true;
        public bool BlockFaceCullingEnabled { get; set; } = true;
        public bool BlockAmbientOcclusionEnabled { get; set; } = true;
        public bool BlockSunlightShadingEnabled { get; set; } = true;
        public bool BlockAtmosphericFadeEnabled { get; set; }
        public bool NearestBlockTexturesEnabled { get; set; } = true;
        public bool MicrovoxelLodEnabled { get; set; } = true;
        public bool RenderParticlesEnabled { get; set; } = true;
        public bool RenderEditorOverlaysEnabled { get; set; } = true;
        public bool AdaptiveMeshWorkersEnabled { get; set; } = true;
        public bool EmergencyFallbackEnabled { get; set; }
        public string GraphicsPreset { get; set; } = "";
        public int MemoryBudgetGb { get; set; } = 2;
        public double? SkyTime { get; set; }
        public double? SkyTimeSpeed { get; set; }
    }
    private sealed class QuickAccessDto { public List<string> Favorites { get; set; } = []; public List<string> Recent { get; set; } = []; }
    private sealed record SelectionHandleDescriptor(string Kind, string Axis, Point3D Origin, Point3D Start, Point3D End, double Scale);
    private sealed record SelectionHandleHit(string Kind, string Axis, int Side, Vector ScreenAxis, double AxisLengthSquared);
    private sealed class SelectionDragState
    {
        public string Kind { get; set; } = "";
        public string Axis { get; set; } = "";
        public int Side { get; set; }
        public Cell StartA { get; set; }
        public Cell StartB { get; set; }
        public Point StartPoint { get; set; }
        public Vector ScreenAxis { get; set; }
        public double AxisLengthSquared { get; set; }
        public Vector ScreenXAxis { get; set; }
        public Vector ScreenZAxis { get; set; }
        public double ScreenBasisDeterminant { get; set; }
    }

    private sealed class StructureRecord
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "Structure";
        public int[] Size { get; set; } = [1, 1, 1];
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public List<string?>? Blocks { get; set; }
        public List<string> Palette { get; set; } = [];
        public List<StructureRun> Runs { get; set; } = [];
        public int BlockCount { get; set; }
        public DateTime SavedAt { get; set; } = DateTime.UtcNow;
        public string? FilePath { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public bool NeedsMigration { get; set; }
        public string Summary => $"{Size[0]} × {Size[1]} × {Size[2]}  ·  {BlockCount:N0} blocks";
    }
    private sealed class StructureRun
    {
        public int PaletteIndex { get; set; }
        public int Length { get; set; }
    }

    private sealed class WaypointRecord
    {
        public string Name { get; set; } = "Waypoint";
        public double X { get; set; } = 8; public double Y { get; set; } = 5; public double Z { get; set; } = 28;
        public double Yaw { get; set; } = 0.78; public double Pitch { get; set; } = 0.48; public double Distance { get; set; } = 25;
        public override string ToString() => Name;
    }

    private sealed class ParticleState
    {
        public Vector3D Position { get; set; }
        public Vector3D Velocity { get; set; }
        public Vector3D Rotation { get; set; }
        public Vector3D Spin { get; set; }
        public Color Color { get; set; }
        public double Size { get; set; }
        public double Age { get; set; }
        public double MaxLife { get; set; }
        public double Gravity { get; set; }
        public double Drag { get; set; }
        public bool IsEditAnimation { get; set; }
        public bool IsFadeIn { get; set; }
    }

}

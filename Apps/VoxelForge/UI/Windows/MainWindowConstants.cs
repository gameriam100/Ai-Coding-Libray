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
    private static readonly string[] ResourceByteUnits = ["B", "KB", "MB", "GB", "TB"];
    private const int WorldHeight = 300;
    private const int RenderChunkSize = 16;
    private static readonly CpuHardwareProfile CpuHardware = CpuHardwareProfile.Detect();
    private static readonly int MaximumConcurrentChunkBuildJobs = CpuHardware.MaximumSafeMeshWorkers;
    private const int MinRenderDistanceChunks = 2;
    private const int MaxRenderDistanceChunks = 31;
    private const int DefaultRenderDistanceChunks = 12;
    private const int DefaultVerticalRenderDistanceChunks = 8;
    // Dispatch chunk builds at frame cadence. The former 120 ms throttle
    // exposed the world as a slow trickle of individual chunks even when worker
    // and memory budgets had capacity for a complete nearby chunk ring.
    private const int ChunkStreamDelayMilliseconds = 16;
    private const double DefaultRenderDistance = DefaultRenderDistanceChunks * RenderChunkSize;
    private const double PlayerWidth = 0.6;
    private const double PlayerHeight = 1.8;
    private const double PlayerEyeHeight = 1.62;
    // Native first-person control values tuned against the original HTML reference.
    private const double ReferenceMouseDegreesPerRawCount = 0.15;
    private const double CameraBoundaryPadding = 10.0;
    private const double CameraBoundaryInset = 0.35;
    private static readonly (int X, int Y, int Z)[] ParticleFaceNormals =
    [
        (1, 0, 0), (-1, 0, 0),
        (0, 1, 0), (0, -1, 0),
        (0, 0, 1), (0, 0, -1)
    ];
    private static readonly Color PreviewValidColor = Color.FromRgb(0, 0, 0);
    private static readonly Color PreviewWarningColor = Color.FromRgb(0, 0, 0);
    private static readonly Color PreviewInvalidColor = Color.FromRgb(0, 0, 0);
    private static readonly Color PreviewBreakTargetColor = Color.FromRgb(0, 0, 0);
    private static readonly SolidColorBrush PlacementHintValidBackground = CreateFrozenBrush(Color.FromArgb(232, 240, 253, 244));
    private static readonly SolidColorBrush PlacementHintWarningBackground = CreateFrozenBrush(Color.FromArgb(238, 255, 251, 235));
    private static readonly SolidColorBrush PlacementHintBlockedBackground = CreateFrozenBrush(Color.FromArgb(238, 254, 242, 242));
    private static readonly SolidColorBrush PlacementHintValidBorder = CreateFrozenBrush(Color.FromRgb(34, 197, 94));
    private static readonly SolidColorBrush PlacementHintWarningBorder = CreateFrozenBrush(Color.FromRgb(217, 119, 6));
    private static readonly SolidColorBrush PlacementHintBlockedBorder = CreateFrozenBrush(Color.FromRgb(220, 38, 38));
    private static readonly SolidColorBrush PlacementHintValidText = CreateFrozenBrush(Color.FromRgb(22, 101, 52));
    private static readonly SolidColorBrush PlacementHintWarningText = CreateFrozenBrush(Color.FromRgb(146, 64, 14));
    private static readonly SolidColorBrush PlacementHintBlockedText = CreateFrozenBrush(Color.FromRgb(153, 27, 27));

}

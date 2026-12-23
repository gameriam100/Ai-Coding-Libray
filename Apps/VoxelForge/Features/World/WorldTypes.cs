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

internal readonly record struct BakedBlockInstance(Cell Cell, string BlockId, BakedBlockShape Shape);
internal readonly record struct BakedCustomShapeSnapshot(bool[] Occupancy, byte[]? Materials, string[]? MaterialIds);

public partial class MainWindow
{
}

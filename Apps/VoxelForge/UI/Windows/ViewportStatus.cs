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
    private void UpdateStats()
    {
        if (StatsLabel is not null) StatsLabel.Text = $"{_voxels.Count:N0} blocks";
        if (WorldSizeLabel is not null) WorldSizeLabel.Text = string.Empty;
    }

}

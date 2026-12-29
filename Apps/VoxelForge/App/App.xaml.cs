using System.IO;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace VoxelForge.Native;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        (int ramLimitGb, string theme) = ReadStartupSettings();
        string configuredLimit = ramLimitGb.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string appliedLimit = Environment.GetEnvironmentVariable("VOXELFORGE_RAM_LIMIT_GB") ?? string.Empty;

        if (!string.Equals(appliedLimit, configuredLimit, StringComparison.Ordinal))
        {
            try
            {
                string? executable = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(executable))
                {
                    var start = new ProcessStartInfo(executable)
                    {
                        UseShellExecute = false,
                        WorkingDirectory = Environment.CurrentDirectory
                    };
                    string[] args = Environment.GetCommandLineArgs();
                    for (int i = 1; i < args.Length; i++) start.ArgumentList.Add(args[i]);
                    string heapLimitHex = ((long)ramLimitGb * 1024L * 1024L * 1024L).ToString("X", System.Globalization.CultureInfo.InvariantCulture);
                    start.Environment["DOTNET_GCHeapHardLimit"] = heapLimitHex;
                    start.Environment["COMPlus_GCHeapHardLimit"] = heapLimitHex;
                    start.Environment["VOXELFORGE_RAM_LIMIT_GB"] = configuredLimit;
                    Process.Start(start);
                    Shutdown();
                    return;
                }
            }
            catch
            {
                // Continue in the current process when relaunch is unavailable.
            }
        }

        DiagnosticResultMaintenance.CleanupPreviousResults();

        // Before the first window exists, so nothing shows in the other colours.
        AppTheme.Apply(theme);
        var mainWindow = new MainWindow();
        var loadingWindow = new StartupLoadingWindow { Owner = mainWindow };
        bool loadingClosed = false;
        var loadingTimeout = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(90)
        };

        void CloseLoadingWindow()
        {
            if (loadingClosed) return;
            loadingClosed = true;
            loadingTimeout.Stop();
            if (loadingWindow.IsVisible) loadingWindow.Close();
        }

        mainWindow.StartupReady += (_, _) =>
            mainWindow.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(CloseLoadingWindow));
        mainWindow.Closed += (_, _) => CloseLoadingWindow();
        loadingTimeout.Tick += (_, _) => CloseLoadingWindow();

        AppTheme.Follow(mainWindow);
        MainWindow = mainWindow;
        mainWindow.Show();
        loadingWindow.Show();
        loadingTimeout.Start();
    }

    /// <summary>The two settings needed before the editor exists.</summary>
    private static (int RamLimitGb, string Theme) ReadStartupSettings()
    {
        // Automatic default: a quarter of the memory this PC offers, 1 to 4 GB.
        int ramLimitGb = (int)Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (4L << 30), 1, 4);
        string theme = ThemePalette.Dark;
        try
        {
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VoxelForge", "settings.json");
            if (!File.Exists(path)) return (ramLimitGb, theme);
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, "RamLimitGb", StringComparison.OrdinalIgnoreCase))
                {
                    if (property.Value.TryGetInt32(out int value)) ramLimitGb = Math.Clamp(value, 1, 10);
                }
                else if (string.Equals(property.Name, "Theme", StringComparison.OrdinalIgnoreCase) &&
                    property.Value.ValueKind == JsonValueKind.String)
                    theme = ThemePalette.Normalize(property.Value.GetString());
            }
        }
        catch { }
        return (ramLimitGb, theme);
    }
}

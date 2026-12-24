using System.IO;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;

namespace VoxelForge.Native;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        int ramLimitGb = ReadRamLimitGb();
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

        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    private static int ReadRamLimitGb()
    {
        try
        {
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VoxelForge", "settings.json");
            if (!File.Exists(path)) return 4;
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (!string.Equals(property.Name, "RamLimitGb", StringComparison.OrdinalIgnoreCase)) continue;
                if (property.Value.TryGetInt32(out int value)) return Math.Clamp(value, 1, 10);
            }
        }
        catch { }
        return 4;
    }
}

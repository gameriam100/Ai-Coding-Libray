using System.IO;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace VoxelForge.Native;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Exception exception = args.ExceptionObject as Exception
                ?? new InvalidOperationException("An unknown application error occurred.");
            WriteStartupFailure("Unhandled background error", exception);
        };
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        try
        {
            base.OnStartup(e);
            StartEditor();
        }
        catch (Exception exception)
        {
            ReportStartupFailure("Application startup", exception);
            Shutdown(-1);
        }
    }

    private void StartEditor()
    {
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

                    Process? relaunched = Process.Start(start);
                    if (relaunched is not null)
                    {
                        Shutdown();
                        return;
                    }

                    WriteStartupFailure(
                        "Memory-limit relaunch",
                        new InvalidOperationException("Windows did not return a process for the VoxelForge relaunch. The current process will continue."));
                }
            }
            catch (Exception exception)
            {
                // A failed memory-limit relaunch must not close the only running app.
                WriteStartupFailure("Memory-limit relaunch", exception);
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

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        ReportStartupFailure("WPF UI error", e.Exception);
        e.Handled = true;
        Shutdown(-1);
    }

    private static void ReportStartupFailure(string stage, Exception exception)
    {
        WriteStartupFailure(stage, exception);
        try
        {
            MessageBox.Show(
                "VoxelForge could not continue during " + stage + ".\n\n" +
                exception.Message + "\n\nFull details were saved to:\n" + StartupLogPath,
                "VoxelForge startup error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch
        {
            // The log remains available even when Windows cannot show a dialog.
        }
    }

    private static void WriteStartupFailure(string stage, Exception exception)
    {
        try
        {
            string directory = Path.GetDirectoryName(StartupLogPath)!;
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                StartupLogPath,
                DateTimeOffset.Now.ToString("O") + " [" + stage + "]\r\n" +
                exception + "\r\n\r\n");
        }
        catch
        {
            // Startup reporting must never cause another startup failure.
        }
    }

    private static string StartupLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VoxelForge",
        "Logs",
        "startup-error.log");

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

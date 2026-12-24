using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;

namespace VoxelForge.Native;

public partial class App : Application
{
    private static readonly object StartupLogLock = new();

    private static string StartupLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VoxelForge", "Logs", "startup.log");

    protected override void OnStartup(StartupEventArgs e)
    {
        RegisterExceptionHandlers();

        try
        {
            // File-based runtime assets are deployed beside the published executable.
            // Use that location consistently for Explorer, shortcut, and batch launches.
            Environment.CurrentDirectory = AppContext.BaseDirectory;
            WriteStartupLog($"Starting {Environment.ProcessPath ?? "VoxelForge"}.");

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
                            WorkingDirectory = AppContext.BaseDirectory
                        };
                        string[] args = Environment.GetCommandLineArgs();
                        for (int i = 1; i < args.Length; i++) start.ArgumentList.Add(args[i]);

                        string heapLimitHex = ((long)ramLimitGb * 1024L * 1024L * 1024L)
                            .ToString("X", System.Globalization.CultureInfo.InvariantCulture);
                        start.Environment["DOTNET_GCHeapHardLimit"] = heapLimitHex;
                        start.Environment["COMPlus_GCHeapHardLimit"] = heapLimitHex;
                        start.Environment["VOXELFORGE_RAM_LIMIT_GB"] = configuredLimit;

                        using Process? relaunchedProcess = Process.Start(start);
                        if (relaunchedProcess is null)
                            throw new InvalidOperationException("Windows did not create the RAM-limited VoxelForge process.");

                        // Do not close this process until the replacement is still alive
                        // after its WPF message queue has initialized. If it exits early,
                        // continue startup in this process without the optional GC hard cap.
                        try
                        {
                            relaunchedProcess.WaitForInputIdle(8000);
                        }
                        catch (Exception waitException)
                        {
                            // A process that exits before creating its message queue is
                            // checked below; other wait errors are diagnostic only.
                            WriteStartupLog("Could not confirm the replacement process message queue.", waitException);
                        }

                        if (!relaunchedProcess.HasExited)
                        {
                            WriteStartupLog($"RAM-limited process started (limit: {ramLimitGb} GB).");
                            Shutdown();
                            return;
                        }

                        WriteStartupLog(
                            $"RAM-limited relaunch exited during startup (exit code {relaunchedProcess.ExitCode}); continuing without the GC hard cap.");
                    }
                }
                catch (Exception exception)
                {
                    // The memory cap is optional. A failed relaunch must not prevent
                    // the original process from opening the editor.
                    WriteStartupLog("RAM-limited relaunch failed; continuing in the current process.", exception);
                }
            }

            DiagnosticResultMaintenance.CleanupPreviousResults();

            var mainWindow = new MainWindow();
            MainWindow = mainWindow;
            mainWindow.Show();
            WriteStartupLog("Main window was created and shown.");
        }
        catch (Exception exception)
        {
            WriteStartupLog("Application startup failed.", exception);
            ShowStartupError(exception);
            Shutdown(-1);
        }
    }

    private void RegisterExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            WriteStartupLog("Unhandled WPF dispatcher exception.", args.Exception);
            args.Handled = true;
            ShowStartupError(args.Exception);
            Shutdown(-1);
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception exception)
                WriteStartupLog("Unhandled application-domain exception.", exception);
            else
                WriteStartupLog($"Unhandled application-domain exception: {args.ExceptionObject}");
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            WriteStartupLog("Unobserved task exception.", args.Exception);
            args.SetObserved();
        };
    }

    private static void ShowStartupError(Exception exception)
    {
        try
        {
            MessageBox.Show(
                $"VoxelForge could not finish starting.\n\n{exception.Message}\n\nDetails were saved to:\n{StartupLogPath}",
                "VoxelForge startup error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch
        {
            // Logging must remain available even when the desktop message service fails.
        }
    }

    private static void WriteStartupLog(string message, Exception? exception = null)
    {
        try
        {
            lock (StartupLogLock)
            {
                string directory = Path.GetDirectoryName(StartupLogPath)!;
                Directory.CreateDirectory(directory);
                string details = exception is null ? string.Empty : Environment.NewLine + exception;
                File.AppendAllText(
                    StartupLogPath,
                    $"[{DateTimeOffset.Now:O}] {message}{details}{Environment.NewLine}{Environment.NewLine}");
            }
        }
        catch
        {
            // A logging failure must never prevent the application from starting.
        }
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

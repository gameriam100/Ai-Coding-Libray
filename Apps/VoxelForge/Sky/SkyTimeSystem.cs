using System.IO;
using System.Diagnostics;
using System.Text.Json;

namespace VoxelForge.Native;

/// <summary>
/// Monotonic, normalized day/night clock for VoxelForge.
/// Time is in the range [0, 1): 0.00 midnight, 0.25 sunrise,
/// 0.50 noon, and 0.75 sunset. The clock advances without a
/// background timer; consumers call getTime() when they need the phase.
/// </summary>
public sealed class SkyTimeSystem
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly object _sync = new();
    private readonly double _dayLengthSeconds;
    private readonly bool _autoAdvance;
    private double _anchorTime;
    private double _speedMultiplier;
    private long _anchorTimestamp;

    /// <summary>Configured duration of one complete in-game day at speed 1.</summary>
    public double DayLengthSeconds => _dayLengthSeconds;

    /// <summary>Whether the clock advances automatically.</summary>
    public bool AutoAdvance => _autoAdvance;

    /// <summary>Current runtime speed multiplier. 0 pauses; negative reverses.</summary>
    public double Speed
    {
        get
        {
            lock (_sync) return _speedMultiplier;
        }
    }

    public SkyTimeSystem(SkyTimeConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (!double.IsFinite(config.DayLengthSeconds) || config.DayLengthSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(config), "DayLengthSeconds must be a finite value greater than zero.");
        if (!double.IsFinite(config.SpeedMultiplier))
            throw new ArgumentOutOfRangeException(nameof(config), "SpeedMultiplier must be finite.");

        _dayLengthSeconds = config.DayLengthSeconds;
        _autoAdvance = config.AutoAdvance;
        _anchorTime = Normalize(config.InitialTime);
        _speedMultiplier = config.SpeedMultiplier;
        _anchorTimestamp = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// Loads Sky/sky.config.json from the application directory, current
    /// directory, or the VoxelForge project directory.
    /// </summary>
    public static SkyTimeSystem LoadDefault()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "Sky", "sky.config.json"),
            Path.Combine(Environment.CurrentDirectory, "Sky", "sky.config.json"),
            Path.Combine(Environment.CurrentDirectory, "Apps", "VoxelForge", "Sky", "sky.config.json")
        ];

        string? path = candidates.FirstOrDefault(File.Exists);
        if (path is null)
        {
            throw new FileNotFoundException(
                "Could not find Sky/sky.config.json. Ensure the VoxelForge sky configuration is deployed with the application.",
                candidates[0]);
        }

        return Load(path);
    }

    /// <summary>Loads a clock from an explicit JSON configuration path.</summary>
    public static SkyTimeSystem Load(string configPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);

        string json = File.ReadAllText(configPath);
        SkyTimeConfig? config = JsonSerializer.Deserialize<SkyTimeConfig>(json, JsonOptions);
        if (config is null)
            throw new InvalidDataException($"Sky configuration '{configPath}' is empty or invalid.");

        return new SkyTimeSystem(config);
    }

    /// <summary>Returns normalized in-game time in [0, 1).</summary>
    public double getTime()
    {
        lock (_sync)
        {
            if (!_autoAdvance || _speedMultiplier == 0)
                return Normalize(_anchorTime);

            double elapsedSeconds = (Stopwatch.GetTimestamp() - _anchorTimestamp) /
                (double)Stopwatch.Frequency;
            double elapsedDays = elapsedSeconds * _speedMultiplier / _dayLengthSeconds;
            return Normalize(_anchorTime + elapsedDays);
        }
    }

    /// <summary>
    /// Sets the current normalized time and restarts the elapsed-time anchor.
    /// Values outside [0, 1] wrap around the day.
    /// </summary>
    public void setTime(double normalizedTime)
    {
        if (!double.IsFinite(normalizedTime))
            throw new ArgumentOutOfRangeException(nameof(normalizedTime), "Time must be finite.");

        lock (_sync)
        {
            _anchorTime = Normalize(normalizedTime);
            _anchorTimestamp = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>
    /// Sets the clock rate multiplier. 1 is normal speed, 0 pauses,
    /// and a negative value runs the day/night cycle backwards.
    /// </summary>
    public void setSpeed(double multiplier)
    {
        if (!double.IsFinite(multiplier))
            throw new ArgumentOutOfRangeException(nameof(multiplier), "Speed must be finite.");

        lock (_sync)
        {
            // Preserve the exact current phase when changing the rate.
            if (_autoAdvance && _speedMultiplier != 0)
            {
                double elapsedSeconds = (Stopwatch.GetTimestamp() - _anchorTimestamp) /
                    (double)Stopwatch.Frequency;
                _anchorTime = Normalize(
                    _anchorTime + elapsedSeconds * _speedMultiplier / _dayLengthSeconds);
            }

            _speedMultiplier = multiplier;
            _anchorTimestamp = Stopwatch.GetTimestamp();
        }
    }

    private static double Normalize(double value)
    {
        double wrapped = value % 1.0;
        return wrapped < 0 ? wrapped + 1.0 : wrapped;
    }
}

/// <summary>JSON-backed settings for the Stage A real-time day/night clock.</summary>
public sealed class SkyTimeConfig
{
    /// <summary>Clock mode selected for Stage A.</summary>
    public string Mode { get; set; } = "realTimeLoop";

    /// <summary>Real-world seconds for one complete in-game day at speed 1.</summary>
    public double DayLengthSeconds { get; set; } = 1200.0;

    /// <summary>Initial normalized phase. 0 is midnight.</summary>
    public double InitialTime { get; set; } = 0.0;

    /// <summary>Runtime rate multiplier; 1.0 is normal real-time loop speed.</summary>
    public double SpeedMultiplier { get; set; } = 1.0;

    /// <summary>When false, the clock holds its configured/set phase.</summary>
    public bool AutoAdvance { get; set; } = true;
}

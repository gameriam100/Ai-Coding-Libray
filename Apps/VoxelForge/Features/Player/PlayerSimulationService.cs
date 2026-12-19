using System.Runtime.InteropServices;
using System.Windows.Media.Media3D;

namespace VoxelForge.Native;

internal sealed class PlayerSimulationService
{
    private const double MouseDegreesPerRawCount = 0.15;
    private const double WalkSpeedBlocksPerSecond = 4.3;
    private const double SprintMultiplier = 1.3;
    private const double MaxFrameDeltaSeconds = 0.05;

    private readonly AtomicMouseDeltaBuffer _mouseInput;
    private readonly PlayerMotionMailbox _snapshots;
    private readonly Func<double> _getMouseSensitivity;
    private readonly Func<double> _getMoveSpeed;
    private readonly Func<int> _getCurrentRevision;
    private readonly Action<long> _recordInputTimestamp;
    private readonly Action _requestCameraFrame;
    private readonly Func<Point3D, Vector3D, Point3D> _moveWithCollision;
    private readonly PerformancePhaseCollector _phaseTimings;

    public PlayerSimulationService(
        AtomicMouseDeltaBuffer mouseInput,
        PlayerMotionMailbox snapshots,
        Func<double> getMouseSensitivity,
        Func<double> getMoveSpeed,
        Func<int> getCurrentRevision,
        Action<long> recordInputTimestamp,
        Action requestCameraFrame,
        Func<Point3D, Vector3D, Point3D> moveWithCollision,
        PerformancePhaseCollector phaseTimings)
    {
        _mouseInput = mouseInput;
        _snapshots = snapshots;
        _getMouseSensitivity = getMouseSensitivity;
        _getMoveSpeed = getMoveSpeed;
        _getCurrentRevision = getCurrentRevision;
        _recordInputTimestamp = recordInputTimestamp;
        _requestCameraFrame = requestCameraFrame;
        _moveWithCollision = moveWithCollision;
        _phaseTimings = phaseTimings;
    }

    public async Task RunAsync(int revision, Point3D eye, double yaw, double pitch, CancellationToken token)
    {
        bool fastPolling = false;
        PeriodicTimer timer = new(TimeSpan.FromMilliseconds(16));
        long previousTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                long simulationStart = System.Diagnostics.Stopwatch.GetTimestamp();
                long nowTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                double dt = Math.Clamp((nowTimestamp - previousTimestamp) /
                    (double)System.Diagnostics.Stopwatch.Frequency, 0.0, MaxFrameDeltaSeconds);
                previousTimestamp = nowTimestamp;

                (double rawDx, double rawDy) = _mouseInput.Consume();
                bool cameraChanged = ApplyLookDelta(ref yaw, ref pitch, rawDx, rawDy, _getMouseSensitivity());

                bool forwardKey = IsVirtualKeyDown(0x57);
                bool leftKey = IsVirtualKeyDown(0x41);
                bool backKey = IsVirtualKeyDown(0x53);
                bool rightKey = IsVirtualKeyDown(0x44);
                bool upKey = IsVirtualKeyDown(0x20);
                bool downKey = IsVirtualKeyDown(0xA0) || IsVirtualKeyDown(0xA1);
                bool sprintKey = IsVirtualKeyDown(0xA2) || IsVirtualKeyDown(0xA3);
                bool inputActive = Math.Abs(rawDx) + Math.Abs(rawDy) > 0.001 ||
                    forwardKey || leftKey || backKey || rightKey || upKey || downKey || sprintKey;

                if (inputActive) _recordInputTimestamp(nowTimestamp);

                var move = new Vector3D();
                if (forwardKey) move += new Vector3D(-Math.Sin(yaw), 0, -Math.Cos(yaw));
                if (backKey) move -= new Vector3D(-Math.Sin(yaw), 0, -Math.Cos(yaw));
                if (rightKey) move += new Vector3D(Math.Cos(yaw), 0, -Math.Sin(yaw));
                if (leftKey) move -= new Vector3D(Math.Cos(yaw), 0, -Math.Sin(yaw));
                if (upKey) move.Y += 1;
                if (downKey) move.Y -= 1;
                if (move.LengthSquared > 1e-8 && dt > 0)
                {
                    move.Normalize();
                    double speed = WalkSpeedBlocksPerSecond * _getMoveSpeed() * (sprintKey ? SprintMultiplier : 1.0);
                    Point3D movedEye = _moveWithCollision(eye, move * (speed * dt));
                    cameraChanged |= (movedEye - eye).LengthSquared > 1e-12;
                    eye = movedEye;
                }

                if (cameraChanged && revision == _getCurrentRevision())
                {
                    _snapshots.Publish(new PlayerMotionSnapshot(revision, eye, yaw, pitch));
                    _requestCameraFrame();
                }

                double simulationMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - simulationStart) *
                    1000.0 / System.Diagnostics.Stopwatch.Frequency;
                _phaseTimings.RecordSimulation(simulationMilliseconds, inputActive);

                if (inputActive != fastPolling)
                {
                    fastPolling = inputActive;
                    timer.Dispose();
                    timer = new PeriodicTimer(TimeSpan.FromMilliseconds(fastPolling ? 8 : 16));
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        finally { timer.Dispose(); }
    }

    private static bool ApplyLookDelta(ref double yaw, ref double pitch, double rawDx, double rawDy, double sensitivity)
    {
        if (Math.Abs(rawDx) + Math.Abs(rawDy) <= 0.001) return false;
        double curve = sensitivity * 0.6 + 0.2;
        double minecraftGain = curve * curve * curve * 8.0;
        double radiansPerCount = MouseDegreesPerRawCount * Math.PI / 180.0;
        double lookGain = radiansPerCount * minecraftGain;
        yaw -= rawDx * lookGain;
        pitch = Math.Clamp(pitch - rawDy * lookGain,
            -Math.PI / 2 + 0.01, Math.PI / 2 - 0.01);
        return true;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    private static bool IsVirtualKeyDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
}

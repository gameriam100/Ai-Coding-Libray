using System.Runtime.InteropServices;
using System.Windows.Media.Media3D;

namespace VoxelForge.Native;

internal sealed class PlayerSimulationService
{
    private const double MouseDegreesPerRawCount = 0.15;

    private readonly object _poseSync = new();
    private readonly AtomicMouseDeltaBuffer _mouseInput;
    private readonly PlayerMotionMailbox _snapshots;
    private readonly Func<double> _getMouseSensitivity;
    private readonly Func<double> _getMoveSpeed;
    private readonly Func<int> _getCurrentRevision;
    private readonly Action<long> _recordInputTimestamp;
    private readonly Action _requestCameraFrame;
    private readonly Action<double>? _recordMovementSpeed;
    private readonly Func<Point3D, Vector3D, Point3D> _moveWithCollision;
    private readonly PerformancePhaseCollector _phaseTimings;
    private int _poseRevision;
    private Point3D _eye;
    private double _yaw;
    private double _pitch;
    private long _poseSequence;
    private long _inputSequence;
    private bool _poseInitialized;

    public PlayerSimulationService(
        AtomicMouseDeltaBuffer mouseInput,
        PlayerMotionMailbox snapshots,
        Func<double> getMouseSensitivity,
        Func<double> getMoveSpeed,
        Func<int> getCurrentRevision,
        Action<long> recordInputTimestamp,
        Action requestCameraFrame,
        Func<Point3D, Vector3D, Point3D> moveWithCollision,
        PerformancePhaseCollector phaseTimings,
        Action<double>? recordMovementSpeed = null)
    {
        _mouseInput = mouseInput;
        _snapshots = snapshots;
        _getMouseSensitivity = getMouseSensitivity;
        _getMoveSpeed = getMoveSpeed;
        _getCurrentRevision = getCurrentRevision;
        _recordInputTimestamp = recordInputTimestamp;
        _requestCameraFrame = requestCameraFrame;
        _recordMovementSpeed = recordMovementSpeed;
        _moveWithCollision = moveWithCollision;
        _phaseTimings = phaseTimings;
    }

    public void InitializePose(
        int revision, Point3D eye, double yaw, double pitch, long poseSequence, long inputSequence)
    {
        lock (_poseSync)
        {
            _poseRevision = revision;
            _eye = eye;
            _yaw = yaw;
            _pitch = pitch;
            _poseSequence = poseSequence;
            _inputSequence = inputSequence;
            _poseInitialized = true;
        }
    }

    // The simulation worker and pointer actions share this lock. A click drains
    // all deltas queued before it and receives the newest canonical pose, even
    // when the worker has consumed input but its WPF snapshot is still pending.
    public PlayerMotionSnapshot? ApplyPendingLookBeforeAction(int revision)
    {
        bool requestCameraFrame = false;
        PlayerMotionSnapshot snapshot;
        lock (_poseSync)
        {
            if (!_poseInitialized || _poseRevision != revision ||
                revision != _getCurrentRevision())
                return null;

            OrderedMouseDeltaSnapshot input = _mouseInput.ConsumeOrdered();
            long previousInputSequence = _inputSequence;
            requestCameraFrame = ApplyLookDelta(
                ref _yaw, ref _pitch, input.X, input.Y, _getMouseSensitivity());
            _inputSequence = input.Sequence;
            if (requestCameraFrame)
                _poseSequence++;
            snapshot = new PlayerMotionSnapshot(
                revision, _eye, _yaw, _pitch, _poseSequence, _inputSequence);
            if (requestCameraFrame || input.Sequence != previousInputSequence)
                _snapshots.Publish(snapshot);
        }

        if (requestCameraFrame)
            _requestCameraFrame();
        return snapshot;
    }

    public PlayerMotionSnapshot? GetLatestPose(int revision)
    {
        lock (_poseSync)
        {
            return _poseInitialized && _poseRevision == revision
                ? new PlayerMotionSnapshot(
                    revision, _eye, _yaw, _pitch, _poseSequence, _inputSequence)
                : null;
        }
    }

    public async Task RunAsync(int revision, CancellationToken token)
    {
        PeriodicTimer timer = new(TimeSpan.FromMilliseconds(PlayerMovementRules.SimulationTickMilliseconds));
        long previousTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        var movementInputGate = new MovementKeyReleaseGate();
        movementInputGate.Reset(ReadMovementKeys().AnyMovementKeyDown);
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                long simulationStart = System.Diagnostics.Stopwatch.GetTimestamp();
                long nowTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                double dt = PlayerMovementRules.ClampFrameDeltaSeconds(
                    (nowTimestamp - previousTimestamp) /
                    (double)System.Diagnostics.Stopwatch.Frequency);
                previousTimestamp = nowTimestamp;

                bool inputActive = false;
                bool requestCameraFrame = false;
                double actualMovementSpeed = 0;
                lock (_poseSync)
                {
                    if (!_poseInitialized || _poseRevision != revision ||
                        revision != _getCurrentRevision())
                        break;

                    OrderedMouseDeltaSnapshot input = _mouseInput.ConsumeOrdered();
                    bool cameraChanged = ApplyLookDelta(
                        ref _yaw, ref _pitch, input.X, input.Y, _getMouseSensitivity());
                    _inputSequence = input.Sequence;

                    PlayerMovementKeys movementKeys = ReadMovementKeys();
                    bool movementAllowed = movementInputGate.IsMovementInputEnabled(
                        movementKeys.AnyMovementKeyDown);
                    if (!movementAllowed)
                        movementKeys = default;

                    inputActive = Math.Abs(input.X) + Math.Abs(input.Y) > 0.001 ||
                        (movementAllowed && movementKeys.AnyMovementKeyDown);
                    if (inputActive) _recordInputTimestamp(nowTimestamp);

                    PlayerMovementVector move = PlayerMovementRules.CalculateDisplacement(
                        _yaw, movementKeys, dt, _getMoveSpeed());
                    if (move.LengthSquared > 1e-8)
                    {
                        Point3D previousEye = _eye;
                        Point3D movedEye = _moveWithCollision(
                            _eye, new Vector3D(move.X, move.Y, move.Z));
                        Vector3D actualDelta = movedEye - previousEye;
                        cameraChanged |= actualDelta.LengthSquared > 1e-12;
                        _eye = movedEye;
                        if (dt > 1e-5)
                            actualMovementSpeed = actualDelta.Length / dt;
                    }

                    if (cameraChanged && revision == _getCurrentRevision())
                    {
                        _poseSequence++;
                        var snapshot = new PlayerMotionSnapshot(
                            revision, _eye, _yaw, _pitch, _poseSequence, _inputSequence);
                        requestCameraFrame = _snapshots.Publish(snapshot);
                    }
                }

                // Report collision-resolved velocity, not held keys or requested input.
                _recordMovementSpeed?.Invoke(actualMovementSpeed);

                if (requestCameraFrame)
                    _requestCameraFrame();

                double simulationMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - simulationStart) *
                    1000.0 / System.Diagnostics.Stopwatch.Frequency;
                _phaseTimings.RecordSimulation(simulationMilliseconds, inputActive);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            timer.Dispose();
            _recordMovementSpeed?.Invoke(0);
        }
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


    /// <summary>Movement held on the touch pad: forward, left, back, right, up, down as bits 1..32.</summary>
    public static volatile int VirtualKeys;

    private static PlayerMovementKeys ReadMovementKeys()
    {
        int pad = VirtualKeys;
        return new(
            Forward: (pad & 1) != 0 || IsVirtualKeyDown(0x57),
            Left: (pad & 2) != 0 || IsVirtualKeyDown(0x41),
            Back: (pad & 4) != 0 || IsVirtualKeyDown(0x53),
            Right: (pad & 8) != 0 || IsVirtualKeyDown(0x44),
            Up: (pad & 16) != 0 || IsVirtualKeyDown(0x20),
            Down: (pad & 32) != 0 || PlayerMovementRules.IsDownMovementKeyPressed(
                IsVirtualKeyDown(PlayerMovementRules.VirtualKeyLeftShift),
                IsVirtualKeyDown(PlayerMovementRules.VirtualKeyRightShift)),
            Sprint: IsVirtualKeyDown(0xA2) || IsVirtualKeyDown(0xA3));
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    private static bool IsVirtualKeyDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
}

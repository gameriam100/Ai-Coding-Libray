using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace VoxelForge.Native;

internal sealed class RawMouseInputService : IDisposable
{
    private const int BufferCapacity = 256;
    private const int WmInput = 0x00FF;
    private const int WmDpiChanged = 0x02E0;
    private const uint RidInput = 0x10000003;
    private const uint RidevInputSink = 0x00000100;
    private const ushort MouseMoveAbsolute = 0x0001;
    private const ushort MouseVirtualDesktop = 0x0002;
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    private readonly Window _owner;
    private readonly Func<bool> _shouldProcessInput;
    private readonly Action _dpiChanged;
    private readonly Action _inputReceived;
    private readonly Action _recenterCursor;
    private readonly AtomicMouseDeltaBuffer _deltaBuffer;
    private readonly Func<bool> _routePointerButtons;
    private readonly Action<MouseButton, bool> _pointerButtonChanged;
    private readonly Func<bool> _selectionDragActive;
    private readonly Action<double, double> _selectionDragDelta;
    private readonly Dictionary<IntPtr, (int X, int Y)> _lastAbsolutePositions = new();
    private HwndSource? _source;
    private IntPtr _buffer;
    private bool _registered;
    private bool _disposed;
    private bool _initializationAttempted;
    private long _packetCount;
    private long _motionPacketCount;
    private long _buttonPacketCount;
    private long _lastPacketTimestamp;
    private long _lastButtonPacketTimestamp;
    private long _lastPacketDevice;

    public RawMouseInputService(Window owner, Func<bool> shouldProcessInput, Action dpiChanged,
        Action inputReceived, Action recenterCursor, AtomicMouseDeltaBuffer deltaBuffer,
        Func<bool> routePointerButtons, Action<MouseButton, bool> pointerButtonChanged,
        Func<bool> selectionDragActive, Action<double, double> selectionDragDelta)
    {
        _owner = owner;
        _shouldProcessInput = shouldProcessInput;
        _dpiChanged = dpiChanged;
        _inputReceived = inputReceived;
        _recenterCursor = recenterCursor;
        _deltaBuffer = deltaBuffer;
        _routePointerButtons = routePointerButtons;
        _pointerButtonChanged = pointerButtonChanged;
        _selectionDragActive = selectionDragActive;
        _selectionDragDelta = selectionDragDelta;
    }

    public bool IsRegistered => _registered;
    public bool InitializationAttempted => _initializationAttempted;
    public int LastErrorCode { get; private set; }
    public long PacketCount => Interlocked.Read(ref _packetCount);
    public long MotionPacketCount => Interlocked.Read(ref _motionPacketCount);
    public long ButtonPacketCount => Interlocked.Read(ref _buttonPacketCount);
    public long LastPacketDevice => Interlocked.Read(ref _lastPacketDevice);
    public long LastPacketAgeMilliseconds => GetPacketAgeMilliseconds(
        Interlocked.Read(ref _lastPacketTimestamp));
    public long LastButtonPacketAgeMilliseconds => GetPacketAgeMilliseconds(
        Interlocked.Read(ref _lastButtonPacketTimestamp));

    private static long GetPacketAgeMilliseconds(long timestamp)
    {
        if (timestamp <= 0) return -1;
        return Math.Max(0, (long)((System.Diagnostics.Stopwatch.GetTimestamp() - timestamp) *
            1000.0 / System.Diagnostics.Stopwatch.Frequency));
    }

    public bool Initialize()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(RawMouseInputService));
        _initializationAttempted = true;
        if (_registered) return true;
        try
        {
            // A WPF visual can briefly outlive its native source during teardown or
            // a failed window initialization. Raw input is optional; never let a
            // stale/disposed HwndSource prevent the editor from starting.
            _source = PresentationSource.FromVisual(_owner) as HwndSource;
            if (_source is null || _source.IsDisposed) return false;

            IntPtr target = _source.Handle;
            if (target == IntPtr.Zero) return false;
            _source.AddHook(WindowMessageHook);
            var device = new RawInputDevice
            {
                UsagePage = 0x01,
                Usage = 0x02,
                Flags = RidevInputSink,
                Target = target
            };
            _registered = RegisterRawInputDevices(new[] { device }, 1, (uint)Marshal.SizeOf<RawInputDevice>());
            if (!_registered)
            {
                LastErrorCode = Marshal.GetLastWin32Error();
                _source.RemoveHook(WindowMessageHook);
                _source = null;
                return false;
            }

            _buffer = Marshal.AllocHGlobal(BufferCapacity);
            return true;
        }
        catch (ObjectDisposedException)
        {
            // Fall back to standard WPF/native input if the HWND was torn down.
            _source = null;
            _registered = false;
            return false;
        }
        catch (InvalidOperationException)
        {
            _source = null;
            _registered = false;
            return false;
        }
    }

    public void ResetAbsolutePositions() => _lastAbsolutePositions.Clear();

    private IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmDpiChanged)
        {
            _dpiChanged();
            return IntPtr.Zero;
        }
        if (message != WmInput || !_registered || _buffer == IntPtr.Zero || !_shouldProcessInput())
            return IntPtr.Zero;

        uint headerSize = (uint)Marshal.SizeOf<RawInputHeader>();
        uint dataSize = BufferCapacity;
        uint read = GetRawInputData(lParam, RidInput, _buffer, ref dataSize, headerSize);
        if (read == uint.MaxValue || read < headerSize + (uint)Marshal.SizeOf<RawMouse>())
            return IntPtr.Zero;

        try
        {
            RawInputHeader header = Marshal.PtrToStructure<RawInputHeader>(_buffer);
            if (header.Type != 0) return IntPtr.Zero;
            RawMouse mouse = Marshal.PtrToStructure<RawMouse>(IntPtr.Add(_buffer, (int)headerSize));
            long packetTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            Interlocked.Increment(ref _packetCount);
            Interlocked.Exchange(ref _lastPacketTimestamp, packetTimestamp);
            Interlocked.Exchange(ref _lastPacketDevice, header.Device.ToInt64());
            if (mouse.ButtonFlags != 0)
            {
                Interlocked.Increment(ref _buttonPacketCount);
                Interlocked.Exchange(ref _lastButtonPacketTimestamp, packetTimestamp);
            }
            double deltaX = mouse.LastX;
            double deltaY = mouse.LastY;
            if ((mouse.Flags & MouseMoveAbsolute) != 0)
            {
                var current = (mouse.LastX, mouse.LastY);
                if (_lastAbsolutePositions.TryGetValue(header.Device, out var previous))
                {
                    bool virtualDesktop = (mouse.Flags & MouseVirtualDesktop) != 0;
                    int width = Math.Max(1, GetSystemMetrics(virtualDesktop ? SmCxVirtualScreen : SmCxScreen));
                    int height = Math.Max(1, GetSystemMetrics(virtualDesktop ? SmCyVirtualScreen : SmCyScreen));
                    deltaX = (current.Item1 - previous.X) * (width / 65535.0);
                    deltaY = (current.Item2 - previous.Y) * (height / 65535.0);
                    var dpi = VisualTreeHelper.GetDpi(_owner);
                    deltaX /= Math.Max(0.01, dpi.DpiScaleX);
                    deltaY /= Math.Max(0.01, dpi.DpiScaleY);
                }
                else
                {
                    deltaX = 0;
                    deltaY = 0;
                }
                _lastAbsolutePositions[header.Device] = current;
            }

            bool hasMotion = Math.Abs(deltaX) + Math.Abs(deltaY) > 0.01;
            if (hasMotion)
                Interlocked.Increment(ref _motionPacketCount);

            OrderedPointerPacketRouter.Dispatch(
                hasMotion,
                deltaX,
                deltaY,
                hasMotion
                    ? (x, y) =>
                    {
                        if (_selectionDragActive())
                            _selectionDragDelta(x, y);
                        else
                            _deltaBuffer.Add(x, y);
                        _inputReceived();
                    }
                    : null,
                () =>
                {
                    if (!_routePointerButtons()) return;
                    ushort flags = mouse.ButtonFlags;
                    if ((flags & 0x0001) != 0) _pointerButtonChanged(MouseButton.Left, true);
                    if ((flags & 0x0002) != 0) _pointerButtonChanged(MouseButton.Left, false);
                    if ((flags & 0x0004) != 0) _pointerButtonChanged(MouseButton.Right, true);
                    if ((flags & 0x0008) != 0) _pointerButtonChanged(MouseButton.Right, false);
                    if ((flags & 0x0010) != 0) _pointerButtonChanged(MouseButton.Middle, true);
                    if ((flags & 0x0020) != 0) _pointerButtonChanged(MouseButton.Middle, false);
                });

            // Recenter only after same-packet button actions have used its delta.
            if (hasMotion)
                _recenterCursor();
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException)
        {
            // Malformed driver packets are ignored without interrupting the input loop.
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_source is not null)
        {
            try
            {
                if (!_source.IsDisposed)
                    _source.RemoveHook(WindowMessageHook);
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            _source = null;
        }
        if (_registered)
        {
            var removeDevice = new RawInputDevice
            {
                UsagePage = 0x01,
                Usage = 0x02,
                Flags = 0x00000001,
                Target = IntPtr.Zero
            };
            RegisterRawInputDevices(new[] { removeDevice }, 1, (uint)Marshal.SizeOf<RawInputDevice>());
            _registered = false;
        }
        if (_buffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_buffer);
            _buffer = IntPtr.Zero;
        }
        _lastAbsolutePositions.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader
    {
        public uint Type;
        public uint Size;
        public IntPtr Device;
        public IntPtr WParam;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct RawMouse
    {
        [FieldOffset(0)] public ushort Flags;
        [FieldOffset(4)] public uint Buttons;
        [FieldOffset(4)] public ushort ButtonFlags;
        [FieldOffset(6)] public ushort ButtonData;
        [FieldOffset(8)] public uint RawButtons;
        [FieldOffset(12)] public int LastX;
        [FieldOffset(16)] public int LastY;
        [FieldOffset(20)] public uint ExtraInformation;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices([In] RawInputDevice[] devices, uint deviceCount, uint size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(IntPtr rawInput, uint command, IntPtr data, ref uint size, uint headerSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}

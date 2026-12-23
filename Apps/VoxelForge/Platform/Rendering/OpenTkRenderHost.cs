using System;
using System.Runtime.InteropServices;
using System.Threading;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;

namespace VoxelForge.Native;

internal enum RenderPointerButton
{
    Left,
    Right,
    Middle
}

/// <summary>
/// Owns the standalone OpenTK window and its OpenGL context on one dedicated thread.
/// The WPF editor publishes immutable frame snapshots; all GL work stays on this thread.
/// </summary>
internal sealed class OpenTkRenderHost : IDisposable
{
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const int GwlHwndParent = -8;
    private const int WsPopup = unchecked((int)0x80000000);
    private const int WsClipSiblings = 0x04000000;
    private const int WsClipChildren = 0x02000000;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;
    private const int SwShowNoActivate = 4;
    private const int SwHide = 0;

    private readonly RenderBackendCoordinator _coordinator;
    private readonly object _sync = new();
    private Thread? _thread;
    private IntPtr _ownerHandle;
    private IntPtr _nativeHandle;
    private int _started;
    private int _closeRequested;
    private int _visibleRequested = 1;
    private int _framebufferWidth = 1280;
    private int _framebufferHeight = 720;
    private int _left = 200;
    private int _top = 120;
    private int _width = 1280;
    private int _height = 720;
    private int _disposed;
    private int _pointerButtons;
    private int _releasePointerCaptureRequested;

    public event Action? ContextReady;
    public event Action<RenderPointerButton, bool, double, double>? PointerButtonChanged;
    public event Action<double, double, bool, bool, bool>? PointerMoved;
    public event Action<double>? PointerWheel;
    public event Action<int, int>? FramebufferResized;
    public event Action<RenderFrameMetrics>? FrameRendered;
    public event Action<Exception>? Failed;
    public event Action? Closed;

    public OpenTkRenderHost(RenderBackendCoordinator coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
    }

    public int FramebufferWidth => Math.Max(1, Volatile.Read(ref _framebufferWidth));
    public int FramebufferHeight => Math.Max(1, Volatile.Read(ref _framebufferHeight));
    public bool IsStarted => Volatile.Read(ref _started) != 0;

    public bool TryGetPointerPosition(out double x, out double y) =>
        TryGetCursorScreenPosition(out x, out y);

    public void Start(IntPtr ownerHandle)
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0) return;
        _ownerHandle = ownerHandle;
        _thread = new Thread(RenderThreadMain)
        {
            IsBackground = true,
            Name = "VoxelForge OpenGL Render Thread"
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public void SetBounds(int left, int top, int width, int height)
    {
        lock (_sync)
        {
            _left = left;
            _top = top;
            _width = Math.Max(1, width);
            _height = Math.Max(1, height);
            ApplyBoundsLocked();
        }
    }

    public void SetVisible(bool visible)
    {
        Volatile.Write(ref _visibleRequested, visible ? 1 : 0);
        lock (_sync)
        {
            if (_nativeHandle == IntPtr.Zero) return;
            ShowWindow(_nativeHandle, visible ? SwShowNoActivate : SwHide);
            if (visible) ApplyBoundsLocked();
        }
    }

    public void RequestRender()
    {
        // GameWindow runs continuously at display refresh. This remains as an
        // explicit host notification point for later event-driven frame pacing.
    }

    public void RequestClose() => Interlocked.Exchange(ref _closeRequested, 1);

    public void ReleasePointerCapture() =>
        Interlocked.Exchange(ref _releasePointerCaptureRequested, 1);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        RequestClose();
        Thread? thread = _thread;
        if (thread is not null && thread != Thread.CurrentThread)
            thread.Join(1200);
    }

    private void RenderThreadMain()
    {
        try
        {
            var gameSettings = GameWindowSettings.Default;
            var nativeSettings = new NativeWindowSettings
            {
                API = ContextAPI.OpenGL,
                APIVersion = new Version(3, 3),
                Profile = ContextProfile.Core,
                ClientSize = new Vector2i(1280, 720),
                NumberOfSamples = 0,
                StartVisible = false,
                StartFocused = false,
                WindowBorder = WindowBorder.Hidden,
                Title = "VoxelForge Renderer"
            };

            using var window = new NativeRenderWindow(gameSettings, nativeSettings, this, _coordinator);
            window.Run();
        }
        catch (Exception exception)
        {
            Failed?.Invoke(exception);
        }
        finally
        {
            lock (_sync) _nativeHandle = IntPtr.Zero;
            Interlocked.Exchange(ref _started, 0);
            Closed?.Invoke();
        }
    }

    private unsafe void AttachWindow(NativeRenderWindow window)
    {
        IntPtr handle = GLFW.GetWin32Window(window.WindowPtr);
        if (handle == IntPtr.Zero)
            throw new InvalidOperationException("OpenTK did not provide a valid Win32 renderer window handle.");

        lock (_sync)
        {
            _nativeHandle = handle;
            SetWindowLongPtr(handle, GwlStyle, new IntPtr(WsPopup | WsClipSiblings | WsClipChildren));
            SetWindowLongPtr(handle, GwlExStyle, new IntPtr(WsExToolWindow | WsExNoActivate));
            if (_ownerHandle != IntPtr.Zero)
                SetWindowLongPtr(handle, GwlHwndParent, _ownerHandle);
            ApplyBoundsLocked();
            if (_visibleRequested != 0)
                ShowWindow(handle, SwShowNoActivate);
        }

        UpdateFramebufferSize(window.FramebufferSize);
        ContextReady?.Invoke();
    }

    private void UpdateFramebufferSize(Vector2i size)
    {
        int width = Math.Max(1, size.X);
        int height = Math.Max(1, size.Y);
        int oldWidth = Interlocked.Exchange(ref _framebufferWidth, width);
        int oldHeight = Interlocked.Exchange(ref _framebufferHeight, height);
        if (oldWidth != width || oldHeight != height)
            FramebufferResized?.Invoke(width, height);
    }

    private void ApplyBoundsLocked()
    {
        if (_nativeHandle == IntPtr.Zero) return;
        SetWindowPos(_nativeHandle, IntPtr.Zero, _left, _top, _width, _height,
            SwpNoActivate | SwpNoOwnerZOrder | SwpFrameChanged |
            (_visibleRequested != 0 ? SwpShowWindow : 0));
    }

    private void NotifyFrameRendered(in RenderFrameMetrics metrics) => FrameRendered?.Invoke(metrics);

    private void NotifyFailure(Exception exception) => Failed?.Invoke(exception);

    private void NotifyPointerButton(RenderPointerButton button, bool pressed)
    {
        int mask = button switch
        {
            RenderPointerButton.Left => 1,
            RenderPointerButton.Right => 2,
            _ => 4
        };
        _pointerButtons = pressed ? _pointerButtons | mask : _pointerButtons & ~mask;
        if (!TryGetCursorScreenPosition(out double x, out double y)) return;
        PointerButtonChanged?.Invoke(button, pressed, x, y);
    }

    private void NotifyPointerMoved()
    {
        if (!TryGetCursorScreenPosition(out double x, out double y)) return;
        int buttons = Volatile.Read(ref _pointerButtons);
        PointerMoved?.Invoke(x, y, (buttons & 1) != 0, (buttons & 2) != 0, (buttons & 4) != 0);
    }

    private void NotifyPointerWheel(float delta)
    {
        if (Math.Abs(delta) < 0.001f) return;
        PointerWheel?.Invoke(Math.Sign(delta) * 120.0);
    }

    private static bool TryGetCursorScreenPosition(out double x, out double y)
    {
        if (GetCursorPos(out Win32Point point))
        {
            x = point.X;
            y = point.Y;
            return true;
        }
        x = y = 0;
        return false;
    }

    private void ApplyPointerCaptureRequests()
    {
        if (Interlocked.Exchange(ref _releasePointerCaptureRequested, 0) == 0) return;
        ReleaseCapture();
        _pointerButtons = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point
    {
        public int X;
        public int Y;
    }

    private static void SetWindowLongPtr(IntPtr handle, int index, IntPtr value) =>
        SetWindowLongPtr64(handle, index, value);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr handle, int index, IntPtr value);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr handle, IntPtr insertAfter,
        int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr handle, int command);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out Win32Point point);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ReleaseCapture();

    private sealed class NativeRenderWindow : GameWindow
    {
        private readonly OpenTkRenderHost _host;
        private readonly RenderBackendCoordinator _coordinator;

        public NativeRenderWindow(GameWindowSettings gameSettings, NativeWindowSettings nativeSettings,
            OpenTkRenderHost host, RenderBackendCoordinator coordinator)
            : base(gameSettings, nativeSettings)
        {
            _host = host;
            _coordinator = coordinator;
        }

        protected override void OnLoad()
        {
            base.OnLoad();
            VSync = VSyncMode.On;
            _host.AttachWindow(this);
        }

        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            base.OnMouseDown(e);
            RenderPointerButton? button = e.Button switch
            {
                OpenTK.Windowing.GraphicsLibraryFramework.MouseButton.Button1 => RenderPointerButton.Left,
                OpenTK.Windowing.GraphicsLibraryFramework.MouseButton.Button2 => RenderPointerButton.Right,
                OpenTK.Windowing.GraphicsLibraryFramework.MouseButton.Button3 => RenderPointerButton.Middle,
                _ => null
            };
            if (button is RenderPointerButton value) _host.NotifyPointerButton(value, true);
        }

        protected override void OnMouseUp(MouseButtonEventArgs e)
        {
            base.OnMouseUp(e);
            RenderPointerButton? button = e.Button switch
            {
                OpenTK.Windowing.GraphicsLibraryFramework.MouseButton.Button1 => RenderPointerButton.Left,
                OpenTK.Windowing.GraphicsLibraryFramework.MouseButton.Button2 => RenderPointerButton.Right,
                OpenTK.Windowing.GraphicsLibraryFramework.MouseButton.Button3 => RenderPointerButton.Middle,
                _ => null
            };
            if (button is RenderPointerButton value) _host.NotifyPointerButton(value, false);
        }

        protected override void OnMouseMove(MouseMoveEventArgs e)
        {
            base.OnMouseMove(e);
            _host.NotifyPointerMoved();
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            _host.NotifyPointerWheel(e.Offset.Y);
        }

        protected override void OnRenderFrame(FrameEventArgs args)
        {
            base.OnRenderFrame(args);
            _host.ApplyPointerCaptureRequests();
            if (Volatile.Read(ref _host._closeRequested) != 0)
            {
                Close();
                return;
            }

            if (_coordinator.GraphicsShutdownRequested)
            {
                if (_coordinator.TryReleaseGraphicsResourcesOnContextThread())
                    Close();
                return;
            }

            try
            {
                Vector2i framebufferSize = FramebufferSize;
                _host.UpdateFramebufferSize(framebufferSize);
                GL.Viewport(0, 0, Math.Max(1, framebufferSize.X), Math.Max(1, framebufferSize.Y));
                bool rendered = _coordinator.RenderLatestOnContextThread(
                    reuseLastSnapshot: true,
                    frameDelta: TimeSpan.FromSeconds(Math.Clamp(args.Time, 0.0, 0.25)));
                if (rendered)
                    _host.NotifyFrameRendered(_coordinator.LastFrameMetrics);
                SwapBuffers();
            }
            catch (Exception exception)
            {
                _host.NotifyFailure(exception);
                Close();
            }
        }

        protected override void OnUnload()
        {
            try
            {
                if (_coordinator.GraphicsShutdownRequested && !_coordinator.GraphicsResourcesReleased)
                    _coordinator.TryReleaseGraphicsResourcesOnContextThread();
            }
            finally
            {
                base.OnUnload();
            }
        }
    }
}

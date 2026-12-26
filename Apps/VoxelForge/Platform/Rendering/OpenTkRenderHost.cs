using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;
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
/// Creates and pumps the GLFW window on the WPF process main thread.
/// The OpenGL context is detached there and owned by the dedicated render thread.
/// </summary>
internal enum TouchPhase { Down, Move, Up, Cancel }

internal sealed class OpenTkRenderHost : IDisposable
{
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const int GwlHwndParent = -8;
    private const int GwlWndProc = -4;
    private const uint WmSetCursor = 0x0020;
    private const uint WmPaint = 0x000F;
    private const ushort HitTestClient = 1;
    private const int IdcArrow = 32512;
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
    private NativeRenderWindow? _window;
    private DispatcherTimer? _eventPumpTimer;
    private NativeWindowProcedure? _cursorWindowProcedure;
    private IntPtr _previousWindowProcedure;
    private Thread? _thread;
    private int _mainThreadId;
    private IntPtr _ownerHandle;
    private IntPtr _nativeHandle;
    private int _started;
    private int _closeRequested;
    private int _renderThreadExited;
    private int _finalized;
    private int _visibleRequested = 1;
    private int _framebufferWidth = 1280;
    private int _framebufferHeight = 720;
    private int _left = 200;
    private int _top = 120;
    private int _width = 1280;
    private int _height = 720;
    private int _clipLeftPixels;
    private int _clipRightPixels;
    private int _disposed;
    private int _pointerButtons;
    private int _pointerCaptureEnabled;
    private int _cursorHiddenRequested;
    private int _cursorModeApplied = -1;
    private int _frameRateLimit = 60;
    private int _frameRateLimitRevision;
    private readonly AutoResetEvent _wake = new(false);

    public event Action? ContextReady;
    public event Action<RenderPointerButton, bool, double, double>? PointerButtonChanged;
    public event Action<double, double, bool, bool, bool>? PointerMoved;
    public event Action<double>? PointerWheel;
    /// <summary>Finger contacts in screen pixels; these are not also reported as a mouse.</summary>
    public event Action<int, TouchPhase, double, double>? TouchPointer;
    public event Action? MenuToggleRequested;
    public event Action<Keys, bool>? KeyPressed;
    public event Action<int, int>? FramebufferResized;
    public event Action<RenderFrameMetrics>? FrameRendered;
    public event Action<Exception>? Failed;
    public event Action? Closed;

    public OpenTkRenderHost(RenderBackendCoordinator coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _coordinator.Woken += () => _wake.Set();
    }

    public int FramebufferWidth => Math.Max(1, Volatile.Read(ref _framebufferWidth));
    public int FramebufferHeight => Math.Max(1, Volatile.Read(ref _framebufferHeight));
    public bool IsStarted => Volatile.Read(ref _started) != 0;
    public bool IsVisibleRequested => Volatile.Read(ref _visibleRequested) != 0;
    public int PointerButtonMask => Volatile.Read(ref _pointerButtons) & 0b111;
    public bool PointerCaptureEnabled => Volatile.Read(ref _pointerCaptureEnabled) != 0;
    public bool IsNativePointerCaptured
    {
        get
        {
            if (Environment.CurrentManagedThreadId != _mainThreadId) return false;
            IntPtr handle = NativeHandle;
            return handle != IntPtr.Zero && GetCapture() == handle;
        }
    }
    public bool IsRenderThreadStopped
    {
        get
        {
            Thread? thread = _thread;
            return thread is null || !thread.IsAlive;
        }
    }
    public IntPtr NativeHandle { get { lock (_sync) return _nativeHandle; } }

    public bool TryGetPointerPosition(out double x, out double y) =>
        TryGetCursorScreenPosition(out x, out y);

    public bool TryGetRequestedScreenBounds(
        out int left, out int top, out int right, out int bottom)
    {
        lock (_sync)
        {
            left = _left;
            top = _top;
            right = _left + _width;
            bottom = _top + _height;
        }
        return right > left && bottom > top;
    }

    public void Start(IntPtr ownerHandle)
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0) return;
        _mainThreadId = Environment.CurrentManagedThreadId;
        _ownerHandle = ownerHandle;

        try
        {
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

            // GLFW initialization and native window/context creation must stay on
            // the process main thread. Do not move this constructor to the GL worker.
            var window = new NativeRenderWindow(nativeSettings, this);
            _window = window;
            window.Context.MakeCurrent();
            window.Context.MakeNoneCurrent();

            AttachWindow(window);

            _eventPumpTimer = new DispatcherTimer(DispatcherPriority.Input)
            {
                Interval = TimeSpan.FromMilliseconds(8)
            };
            _eventPumpTimer.Tick += PumpWindowEvents;

            _thread = new Thread(() => RenderThreadMain(window))
            {
                IsBackground = true,
                Name = "VoxelForge OpenGL Render Thread"
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            _eventPumpTimer.Start();
        }
        catch (Exception exception)
        {
            try
            {
                RestoreCursorWindowProcedure();
                if (_window?.Context.IsCurrent == true)
                    _window.Context.MakeNoneCurrent();
                _window?.Dispose();
            }
            catch { }
            _window = null;
            lock (_sync) _nativeHandle = IntPtr.Zero;
            Interlocked.Exchange(ref _started, 0);
            Failed?.Invoke(exception);
            Closed?.Invoke();
        }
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
        _coordinator.Invalidate();
    }

    public void SetClip(int clipLeftPixels, int clipRightPixels)
    {
        lock (_sync)
        {
            _clipLeftPixels = Math.Clamp(clipLeftPixels, 0, Math.Max(0, _width - 1));
            _clipRightPixels = Math.Clamp(clipRightPixels, 0, Math.Max(0, _width - 1 - _clipLeftPixels));
            ApplyClipRegionLocked();
        }
        _coordinator.Invalidate();
    }

    public void SetVisible(bool visible)
    {
        int previous = Interlocked.Exchange(ref _visibleRequested, visible ? 1 : 0);
        if (visible && previous == 0) _coordinator.Invalidate();
        lock (_sync)
        {
            if (_nativeHandle == IntPtr.Zero) return;
            ShowWindow(_nativeHandle, visible ? SwShowNoActivate : SwHide);
            if (visible) ApplyBoundsLocked();
        }
    }

    public void SetFrameRateLimit(int framesPerSecond)
    {
        int limit = framesPerSecond <= 0 ? 0 : Math.Clamp(framesPerSecond, 1, 1000);
        int previous = Interlocked.Exchange(ref _frameRateLimit, limit);
        if (previous != limit)
            Interlocked.Increment(ref _frameRateLimitRevision);
        _wake.Set();
    }

    public void RequestRender() => _wake.Set();

    public void RequestClose()
    {
        Interlocked.Exchange(ref _closeRequested, 1);
        _wake.Set();
    }

    public void SetCursorHidden(bool hidden)
    {
        Volatile.Write(ref _cursorHiddenRequested, hidden ? 1 : 0);
        SetPointerCaptureEnabled(hidden);
        ApplyCursorModeOnMainThread();
    }

    private void SetPointerCaptureEnabled(bool enabled)
    {
        Volatile.Write(ref _pointerCaptureEnabled, enabled ? 1 : 0);
        if (!enabled)
            Volatile.Write(ref _pointerButtons, 0);
        UpdateNativePointerCapture();
    }

    private void UpdateNativePointerCapture()
    {
        if (Environment.CurrentManagedThreadId != _mainThreadId) return;
        IntPtr handle = NativeHandle;
        if (handle == IntPtr.Zero) return;

        bool shouldCapture = FirstPersonPointerInputRules.ShouldCaptureNativePointer(
            Volatile.Read(ref _pointerCaptureEnabled) != 0);
        IntPtr currentCapture = GetCapture();
        if (shouldCapture)
        {
            if (currentCapture != handle)
                SetCapture(handle);
            return;
        }

        if (currentCapture == handle)
            ReleaseCapture();
    }

    public void ReconcilePointerButtonReleased(RenderPointerButton button)
    {
        if (Environment.CurrentManagedThreadId != _mainThreadId) return;
        int mask = button switch
        {
            RenderPointerButton.Left => 1,
            RenderPointerButton.Right => 2,
            _ => 4
        };
        Volatile.Write(ref _pointerButtons, Volatile.Read(ref _pointerButtons) & ~mask);
        UpdateNativePointerCapture();
    }

    public bool TryGetClientScreenBounds(
        out int left, out int top, out int right, out int bottom) =>
        TryGetClientScreenBounds(out left, out top, out right, out bottom, out _);

    public bool TryGetClientScreenBounds(
        out int left, out int top, out int right, out int bottom, out int win32ErrorCode)
    {
        left = top = right = bottom = 0;
        win32ErrorCode = 0;
        IntPtr handle;
        lock (_sync) handle = _nativeHandle;
        if (handle == IntPtr.Zero)
        {
            win32ErrorCode = 1400;
            return false;
        }

        Marshal.SetLastPInvokeError(0);
        if (!GetClientRect(handle, out Win32Rect client))
        {
            win32ErrorCode = Marshal.GetLastPInvokeError();
            return false;
        }

        var topLeft = new Win32Point { X = client.Left, Y = client.Top };
        var bottomRight = new Win32Point { X = client.Right, Y = client.Bottom };
        Marshal.SetLastPInvokeError(0);
        if (!ClientToScreen(handle, ref topLeft))
        {
            win32ErrorCode = Marshal.GetLastPInvokeError();
            return false;
        }
        Marshal.SetLastPInvokeError(0);
        if (!ClientToScreen(handle, ref bottomRight))
        {
            win32ErrorCode = Marshal.GetLastPInvokeError();
            return false;
        }

        left = topLeft.X;
        top = topLeft.Y;
        right = bottomRight.X;
        bottom = bottomRight.Y;
        if (right > left && bottom > top) return true;

        win32ErrorCode = 87;
        return false;
    }

    public void CenterCursorInClientArea()
    {
        if (!TryGetClientScreenBounds(out int left, out int top, out int right, out int bottom))
            return;
        SetCursorPos(left + (right - left) / 2, top + (bottom - top) / 2);
    }

    private unsafe void ApplyCursorModeOnMainThread()
    {
        if (Environment.CurrentManagedThreadId != _mainThreadId) return;
        NativeRenderWindow? window = _window;
        if (window is null) return;

        int requested = Volatile.Read(ref _cursorHiddenRequested);
        if (requested != Volatile.Read(ref _cursorModeApplied))
        {
            try
            {
                GLFW.SetInputMode(window.WindowPtr, CursorStateAttribute.Cursor,
                    requested != 0 ? CursorModeValue.CursorHidden : CursorModeValue.CursorNormal);
                Volatile.Write(ref _cursorModeApplied, requested);
            }
            catch (Exception exception)
            {
                NotifyFailure(exception);
            }
        }

        ApplyNativeCursorVisibility();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        RequestClose();

        Thread? thread = _thread;
        if (Environment.CurrentManagedThreadId == _mainThreadId &&
            (thread is null || !thread.IsAlive))
            FinalizeWindowOnMainThread();
    }

    private void PumpWindowEvents(object? sender, EventArgs e)
    {
        NativeRenderWindow? window = _window;
        if (window is null)
        {
            FinalizeWindowOnMainThread();
            return;
        }

        try
        {
            // GLFW event processing runs only on the same main thread that created
            // the native window. Input callbacks therefore also arrive on this thread.
            window.ProcessEvents(0.0);
            ApplyCursorModeOnMainThread();
            UpdateFramebufferSize(window.FramebufferSize);
        }
        catch (Exception exception)
        {
            NotifyFailure(exception);
            RequestClose();
        }

        if (Volatile.Read(ref _renderThreadExited) != 0)
            FinalizeWindowOnMainThread();
    }

    private void RenderThreadMain(NativeRenderWindow window)
    {
        IntPtr framePacingTimer = IntPtr.Zero;
        try
        {
            // The UI thread released this context before starting the worker.
            // GLFW explicitly permits making an existing context current on another thread.
            window.Context.MakeCurrent();
            // Frame pacing is controlled by the configured FPS limit below.
            // VSync here would hard-lock every setting to the monitor refresh rate.
            window.Context.SwapInterval = 0;
            framePacingTimer = CreateHighResolutionWaitableTimer();
            GL.LoadBindings(new GLFWBindingsContext());

            long previousTimestamp = Stopwatch.GetTimestamp();
            long nextFrameDeadline = previousTimestamp;
            // Set by the GPU limit: the last frame's cost keeps the next one waiting.
            long budgetDeadline = 0;
            int observedPacingRevision = Volatile.Read(ref _frameRateLimitRevision);
            var planner = new FramePlanner();
            var busyResolution = new ResolutionController();
            var skyResolution = new ResolutionController();
            var drawDistance = new DrawDistanceController();
            using var meter = new GpuFrameMeter();
            var clock = Stopwatch.StartNew();
            bool idled = false;
            Func<bool> stopping = () => Volatile.Read(ref _closeRequested) != 0 ||
                _coordinator.GraphicsShutdownRequested;
            Action pause = () => WaitUntil(Stopwatch.GetTimestamp() + Stopwatch.Frequency / 1000, framePacingTimer);
            while (true)
            {
                if (_coordinator.GraphicsShutdownRequested)
                {
                    _coordinator.TryReleaseGraphicsResourcesOnContextThread();
                    break;
                }

                if (Volatile.Read(ref _closeRequested) != 0)
                    break;

                if (Volatile.Read(ref _visibleRequested) == 0)
                {
                    // Hidden: no work at all until something wakes the thread.
                    _wake.WaitOne(250);
                    idled = true;
                    continue;
                }

                int pacingRevision = Volatile.Read(ref _frameRateLimitRevision);
                if (pacingRevision != observedPacingRevision)
                {
                    observedPacingRevision = pacingRevision;
                    nextFrameDeadline = Stopwatch.GetTimestamp();
                }

                int targetFramesPerSecond = Volatile.Read(ref _frameRateLimit);
                long intervalTicks = FrameRatePacing.GetFrameIntervalTicks(
                    targetFramesPerSecond, Stopwatch.Frequency);
                long earliest = Math.Max(intervalTicks > 0 ? nextFrameDeadline : 0, budgetDeadline);
                while (earliest > Stopwatch.GetTimestamp() && !stopping())
                    WaitUntil(Math.Min(earliest, Stopwatch.GetTimestamp() + Stopwatch.Frequency / 50), framePacingTimer);
                if (stopping()) continue;
                while (meter.TryTake(out FrameSample finished)) Observe(finished);

                if (!_coordinator.TryGetSnapshot(out RenderFrameSnapshot snapshot,
                    out bool changed, out bool cameraChanged))
                {
                    _wake.WaitOne(100);
                    continue;
                }

                bool gpuWork = _coordinator.HasPendingUploads;
                int pendingBefore = gpuWork ? _coordinator.PendingChunkUploadCount : 0;
                double skySpeed = FramePlanner.VisibleSkySpeed(snapshot.Quality.DrawSkyPass,
                    snapshot.Quality.DrawChunkPass, _coordinator.SkySpeed);
                FramePlan plan = planner.Plan(new FrameDemand(
                    Continuous: snapshot.CollectDiagnostics,
                    SnapshotChanged: changed,
                    CameraChanged: cameraChanged,
                    Invalidated: _coordinator.ConsumeInvalidation(),
                    Initializing: _coordinator.IsInitializationPending,
                    GpuWork: gpuWork,
                    Particles: _coordinator.HasLiveParticles && snapshot.Quality.DrawParticlePass,
                    SkySpeed: skySpeed),
                    clock.ElapsedMilliseconds);
                if (!plan.Draw)
                {
                    _wake.WaitOne(plan.WaitMilliseconds);
                    idled = true;
                    continue;
                }

                // Benchmarks measure the configured picture: no limit, no adapting while still.
                bool measuring = snapshot.CollectDiagnostics;
                FrameKind kind = measuring ? (plan.InMotion ? FrameKind.Busy : FrameKind.Quiet) : plan.Kind;
                int limit = measuring ? 0 : snapshot.GpuLimitPercent;
                float staticScale = snapshot.RenderScale;
                float floor = snapshot.MotionScaleFloor;
                float scale = (kind == FrameKind.Sky ? skyResolution : busyResolution)
                    .Scale(snapshot.MotionScalePercent, staticScale, floor, kind, plan.InMotion);

                double distanceCap = 0;
                double minimumDistance = 0;
                RenderCameraState camera = snapshot.Camera;
                if (kind == FrameKind.Busy && !measuring && !camera.Orthographic)
                {
                    // Measured from the eye, so an orbiting camera still reaches its focus.
                    Vector3 toFocus = snapshot.StreamCenter - camera.Position;
                    minimumDistance = MathF.Sqrt(toFocus.X * toFocus.X + toFocus.Z * toFocus.Z) +
                        DrawDistanceController.MinimumBlocks;
                    double capped = drawDistance.Cap(snapshot.RenderDistance, minimumDistance);
                    if (capped < snapshot.RenderDistance) distanceCap = capped;
                }

                long frameStart = Stopwatch.GetTimestamp();
                TimeSpan delta = Stopwatch.GetElapsedTime(previousTimestamp, frameStart);
                previousTimestamp = frameStart;
                if (delta > TimeSpan.FromMilliseconds(250))
                    delta = TimeSpan.FromMilliseconds(250);

                snapshot = snapshot with
                {
                    Delta = delta,
                    RenderScale = scale,
                    InMotion = plan.InMotion,
                    AfterIdle = idled,
                    DistanceCap = (float)distanceCap
                };
                // Streaming waits with what this cut hides; the radius is from the streaming position.
                DrawnDistance.Blocks = distanceCap > 0
                    ? distanceCap + new Vector2(snapshot.StreamCenter.X - camera.Position.X,
                        snapshot.StreamCenter.Z - camera.Position.Z).Length
                    : 0;
                idled = false;

                GL.Viewport(0, 0, FramebufferWidth, FramebufferHeight);
                meter.Begin();
                bool rendered = _coordinator.RenderOnContextThread(in snapshot);
                RenderFrameMetrics metrics = _coordinator.LastFrameMetrics;

                // The render thread owns the current OpenGL context, so swap is
                // safe here. Swap interval is zero; our deadline enforces the cap.
                window.Context.SwapBuffers();
                int rate = targetFramesPerSecond;
                if (kind == FrameKind.Sky)
                {
                    int sky = FramePlanner.SkyFramesPerSecond(skySpeed);
                    rate = rate <= 0 ? sky : Math.Min(rate, sky);
                }
                meter.End(new FrameTag(rendered ? kind : FrameKind.Quiet, scale, staticScale, floor,
                    snapshot.MotionScalePercent != 0 || scale <= Math.Min(staticScale, floor) + 0.001f,
                    drawDistance.Step,
                    !camera.Orthographic &&
                        (distanceCap > 0 ? distanceCap : snapshot.RenderDistance) > minimumDistance + 0.5,
                    limit, rate, metrics.CpuMilliseconds));

                budgetDeadline = 0;
                double gpuMilliseconds = -1;
                if (limit > 0)
                {
                    // Nothing is queued ahead: the frame's cost is known before the next one.
                    double wall = meter.WaitForFrame(stopping, pause);
                    double cost = wall;
                    while (meter.TryTake(out FrameSample finished))
                    {
                        cost = finished.GpuMilliseconds;
                        gpuMilliseconds = cost;
                        Observe(finished);
                    }
                    budgetDeadline = frameStart + GpuBudget.MinimumFrameTicks(cost, limit, Stopwatch.Frequency);
                }
                else
                {
                    while (meter.TryTake(out FrameSample finished))
                    {
                        gpuMilliseconds = finished.GpuMilliseconds;
                        Observe(finished);
                    }
                }

                if (rendered)
                {
                    if (!measuring && gpuMilliseconds >= 0 && metrics.GpuSamplesCompleted == 0)
                        metrics = metrics with
                        {
                            GpuMilliseconds = gpuMilliseconds,
                            GpuSamplesCompleted = 1,
                            GpuTimingSupported = true
                        };
                    NotifyFrameRendered(metrics);
                }

                planner.Drawn(clock.ElapsedMilliseconds, scale < staticScale - 0.001f || distanceCap > 0,
                    rendered && pendingBefore > 0 && metrics.UploadedBytes == 0 &&
                    _coordinator.PendingChunkUploadCount >= pendingBefore);
                nextFrameDeadline = FrameRatePacing.AdvanceDeadline(
                    nextFrameDeadline, intervalTicks, Stopwatch.GetTimestamp());
            }

            void Observe(in FrameSample sample)
            {
                FrameTag tag = sample.Tag;
                if (tag.Kind == FrameKind.Quiet) return;
                ResolutionController resolution = tag.Kind == FrameKind.Sky ? skyResolution : busyResolution;
                double target = ResolutionController.TargetGpuMilliseconds(tag.FrameRateLimit, tag.LimitPercent);
                // A cut distance comes back before resolution does.
                if (tag.Kind == FrameKind.Sky || !drawDistance.ComesBackFirst(tag.CpuMilliseconds) ||
                    sample.GpuMilliseconds > target)
                    resolution.Observe(sample.GpuMilliseconds, tag.Scale, target, tag.StaticScale, tag.Floor);
                if (tag.Kind == FrameKind.Busy)
                    drawDistance.Observe(DrawDistanceController.Load(tag.CpuMilliseconds, sample.GpuMilliseconds,
                        tag.LimitPercent, tag.AtFloor), tag.DistanceStep, tag.CanShrink, clock.ElapsedMilliseconds);
            }
        }
        catch (Exception exception)
        {
            NotifyFailure(exception);
        }
        finally
        {
            if (framePacingTimer != IntPtr.Zero)
            {
                CloseHandle(framePacingTimer);
                framePacingTimer = IntPtr.Zero;
            }
            try
            {
                if (window.Context.IsCurrent)
                    window.Context.MakeNoneCurrent();
            }
            catch (Exception exception)
            {
                NotifyFailure(exception);
            }

            Volatile.Write(ref _renderThreadExited, 1);
        }
    }

    private static IntPtr CreateHighResolutionWaitableTimer()
    {
        try
        {
            return CreateWaitableTimerEx(IntPtr.Zero, null,
                CreateWaitableTimerHighResolution, TimerAllAccess);
        }
        catch (EntryPointNotFoundException)
        {
            return IntPtr.Zero;
        }
    }

    private static void WaitUntil(long deadline, IntPtr timer)
    {
        long spinThresholdTicks = Math.Max(1, Stopwatch.Frequency / 2000);
        while (true)
        {
            long remainingTicks = deadline - Stopwatch.GetTimestamp();
            if (remainingTicks <= 0) return;

            if (timer != IntPtr.Zero && remainingTicks > spinThresholdTicks)
            {
                long dueTime = FrameRatePacing.GetWaitableTimerDueTime100Nanoseconds(
                    remainingTicks, Stopwatch.Frequency, spinThresholdTicks);
                if (dueTime < 0 && SetWaitableTimer(timer, ref dueTime, 0,
                    IntPtr.Zero, IntPtr.Zero, false) &&
                    WaitForSingleObject(timer, InfiniteWait) == 0)
                    continue;
            }

            double remainingMilliseconds = remainingTicks * 1000.0 / Stopwatch.Frequency;
            if (remainingMilliseconds >= 2.0)
                Thread.Sleep(Math.Max(1, (int)Math.Floor(remainingMilliseconds - 1.0)));
            else if (remainingMilliseconds > 0.5)
                Thread.Yield();
            else
                Thread.SpinWait(32);
        }
    }

    private void FinalizeWindowOnMainThread()
    {
        if (Environment.CurrentManagedThreadId != _mainThreadId) return;
        if (Interlocked.Exchange(ref _finalized, 1) != 0) return;

        _eventPumpTimer?.Stop();
        if (_eventPumpTimer is not null)
            _eventPumpTimer.Tick -= PumpWindowEvents;
        _eventPumpTimer = null;

        NativeRenderWindow? window = _window;
        SetPointerCaptureEnabled(false);
        RestoreCursorWindowProcedure();
        _window = null;
        try
        {
            // GLFW window/context destruction is also restricted to the main thread.
            window?.Dispose();
        }
        catch (Exception exception)
        {
            NotifyFailure(exception);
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
            NativeWindowProcedure cursorWindowProcedure = CursorWindowProcedure;
            _cursorWindowProcedure = cursorWindowProcedure;
            Marshal.SetLastPInvokeError(0);
            _previousWindowProcedure = SetWindowLongPtr(
                handle, GwlWndProc, Marshal.GetFunctionPointerForDelegate(cursorWindowProcedure));
            if (_previousWindowProcedure == IntPtr.Zero)
            {
                int error = Marshal.GetLastPInvokeError();
                _cursorWindowProcedure = null;
                throw new InvalidOperationException(
                    $"Could not install native cursor handling (Win32 error {error}).");
            }
            SetWindowLongPtr(handle, GwlStyle, new IntPtr(WsPopup | WsClipSiblings | WsClipChildren));
            SetWindowLongPtr(handle, GwlExStyle, new IntPtr(WsExToolWindow | WsExNoActivate));
            if (_ownerHandle != IntPtr.Zero)
                SetWindowLongPtr(handle, GwlHwndParent, _ownerHandle);
            ApplyBoundsLocked();
            if (_visibleRequested != 0)
                ShowWindow(handle, SwShowNoActivate);
        }

        UpdateFramebufferSize(window.FramebufferSize);
        // Pointer lock may be requested before the native HWND exists.
        // Reconcile capture now that the target window is available.
        UpdateNativePointerCapture();
        ContextReady?.Invoke();
    }

    private IntPtr CursorWindowProcedure(
        IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == WmSetCursor && unchecked((ushort)lParam.ToInt64()) == HitTestClient)
        {
            ApplyNativeCursorVisibility();
            return new IntPtr(1);
        }

        // Fingers are handled here; swallowing the message keeps Windows from faking a mouse.
        if (message is WmPointerDown or WmPointerUpdate or WmPointerUp or WmPointerCaptureChanged &&
            TryNotifyTouch(message, wParam, lParam))
            return IntPtr.Zero;
        // A finger on the view must not take activation from the app: that would
        // hide the overlays and stop first-person movement. (MA_/PA_NOACTIVATE)
        if (message is WmMouseActivate or WmPointerActivate) return new IntPtr(3);
        // No press-and-hold ring: holding a finger is our own gesture.
        if (message == WmTabletQuerySystemGestureStatus) return new IntPtr(1);

        // An uncovered or restored window needs its contents again.
        if (message == WmPaint) _coordinator.Invalidate();

        IntPtr previousProcedure = _previousWindowProcedure;
        return previousProcedure == IntPtr.Zero
            ? DefWindowProc(hwnd, message, wParam, lParam)
            : CallWindowProc(previousProcedure, hwnd, message, wParam, lParam);
    }

    private bool TryNotifyTouch(uint message, IntPtr wParam, IntPtr lParam)
    {
        uint id = (uint)(wParam.ToInt64() & 0xFFFF);
        if (!GetPointerType(id, out uint type) || type != PointerTypeTouch) return false;
        long packed = lParam.ToInt64();
        TouchPhase phase = message switch
        {
            WmPointerDown => TouchPhase.Down,
            WmPointerUpdate => TouchPhase.Move,
            WmPointerUp => TouchPhase.Up,
            _ => TouchPhase.Cancel
        };
        // A cancel carries a window handle in lParam, not a position.
        TouchPointer?.Invoke((int)id, phase, unchecked((short)packed), unchecked((short)(packed >> 16)));
        return true;
    }

    private const uint WmPointerUpdate = 0x0245, WmPointerDown = 0x0246, WmPointerUp = 0x0247,
        WmPointerCaptureChanged = 0x024C, WmTabletQuerySystemGestureStatus = 0x02CC, PointerTypeTouch = 2,
        WmMouseActivate = 0x0021, WmPointerActivate = 0x024B;

    [DllImport("user32.dll")]
    private static extern bool GetPointerType(uint pointerId, out uint pointerType);

    private void ApplyNativeCursorVisibility()
    {
        bool hidden = Volatile.Read(ref _cursorHiddenRequested) != 0;
        IntPtr cursor = hidden
            ? IntPtr.Zero
            : LoadCursor(IntPtr.Zero, new IntPtr(IdcArrow));
        SetCursor(cursor);
    }

    private void RestoreCursorWindowProcedure()
    {
        IntPtr handle;
        lock (_sync) handle = _nativeHandle;
        if (handle != IntPtr.Zero && _previousWindowProcedure != IntPtr.Zero)
            SetWindowLongPtr(handle, GwlWndProc, _previousWindowProcedure);
        _previousWindowProcedure = IntPtr.Zero;
        _cursorWindowProcedure = null;
    }

    private void UpdateFramebufferSize(Vector2i size)
    {
        int width = Math.Max(1, size.X);
        int height = Math.Max(1, size.Y);
        int oldWidth = Interlocked.Exchange(ref _framebufferWidth, width);
        int oldHeight = Interlocked.Exchange(ref _framebufferHeight, height);
        if (oldWidth != width || oldHeight != height)
        {
            FramebufferResized?.Invoke(width, height);
            _coordinator.Invalidate();
        }
    }

    private void ApplyBoundsLocked()
    {
        if (_nativeHandle == IntPtr.Zero) return;
        SetWindowPos(_nativeHandle, IntPtr.Zero, _left, _top, _width, _height,
            SwpNoActivate | SwpNoOwnerZOrder | SwpFrameChanged |
            (_visibleRequested != 0 ? SwpShowWindow : 0));
        ApplyClipRegionLocked();
    }

    private void ApplyClipRegionLocked()
    {
        if (_nativeHandle == IntPtr.Zero) return;
        if (_clipLeftPixels <= 0 && _clipRightPixels <= 0)
        {
            SetWindowRgn(_nativeHandle, IntPtr.Zero, true);
            return;
        }

        IntPtr region = CreateRectRgn(_clipLeftPixels, 0, _width - _clipRightPixels, _height);
        if (region == IntPtr.Zero) return;
        if (SetWindowRgn(_nativeHandle, region, true) == 0)
            DeleteObject(region);
    }

    private void NotifyFrameRendered(in RenderFrameMetrics metrics) => FrameRendered?.Invoke(metrics);

    private void NotifyFailure(Exception exception) => Failed?.Invoke(exception);

    private void NotifyMenuToggleRequested() => MenuToggleRequested?.Invoke();

    private void NotifyKeyPressed(Keys key, bool isRepeat) => KeyPressed?.Invoke(key, isRepeat);

    private void NotifyPointerButton(RenderPointerButton button, bool pressed)
    {
        int mask = button switch
        {
            RenderPointerButton.Left => 1,
            RenderPointerButton.Right => 2,
            _ => 4
        };
        int updatedButtons = pressed
            ? Volatile.Read(ref _pointerButtons) | mask
            : Volatile.Read(ref _pointerButtons) & ~mask;
        Volatile.Write(ref _pointerButtons, updatedButtons);
        UpdateNativePointerCapture();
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

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private static IntPtr SetWindowLongPtr(IntPtr handle, int index, IntPtr value) =>
        SetWindowLongPtr64(handle, index, value);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr NativeWindowProcedure(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr handle, int index, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW", SetLastError = true)]
    private static extern IntPtr CallWindowProc(
        IntPtr previousProcedure, IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW", SetLastError = true)]
    private static extern IntPtr DefWindowProc(
        IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "LoadCursorW", SetLastError = true)]
    private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursorName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetCursor(IntPtr cursor);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr handle, IntPtr insertAfter,
        int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowRgn(IntPtr handle, IntPtr region, bool redraw);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr handle, int command);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetCapture();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetCapture(IntPtr handle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out Win32Point point);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetClientRect(IntPtr handle, out Win32Rect rect);

    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x001F0003;
    private const uint InfiniteWait = 0xFFFFFFFF;

    [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW",
        CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerEx(
        IntPtr timerAttributes, string? timerName, uint flags, uint desiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(
        IntPtr timer, ref long dueTime, int period, IntPtr completionRoutine,
        IntPtr completionArgument, bool resume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClientToScreen(IntPtr handle, ref Win32Point point);

    private sealed class NativeRenderWindow : GameWindow
    {
        private readonly OpenTkRenderHost _host;

        public NativeRenderWindow(NativeWindowSettings nativeSettings, OpenTkRenderHost host)
            : base(GameWindowSettings.Default, nativeSettings)
        {
            _host = host;
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            base.OnClosing(e);
            if (!e.Cancel)
            {
                e.Cancel = true;
                _host.RequestClose();
            }
        }

        protected override void OnKeyDown(KeyboardKeyEventArgs e)
        {
            base.OnKeyDown(e);
            _host.NotifyKeyPressed(e.Key, e.IsRepeat);
            if (e.Key == Keys.E && !e.IsRepeat)
                _host.NotifyMenuToggleRequested();
        }

        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            base.OnMouseDown(e);
            RenderPointerButton? button = e.Button switch
            {
                MouseButton.Button1 => RenderPointerButton.Left,
                MouseButton.Button2 => RenderPointerButton.Right,
                MouseButton.Button3 => RenderPointerButton.Middle,
                _ => null
            };
            if (button is RenderPointerButton value) _host.NotifyPointerButton(value, true);
        }

        protected override void OnMouseUp(MouseButtonEventArgs e)
        {
            base.OnMouseUp(e);
            RenderPointerButton? button = e.Button switch
            {
                MouseButton.Button1 => RenderPointerButton.Left,
                MouseButton.Button2 => RenderPointerButton.Right,
                MouseButton.Button3 => RenderPointerButton.Middle,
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
    }
}

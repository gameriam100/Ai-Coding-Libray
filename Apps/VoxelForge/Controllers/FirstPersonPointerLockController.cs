using System.Runtime.InteropServices;
using System.Threading;

namespace VoxelForge.Native;

internal readonly record struct PointerClipBounds(int Left, int Top, int Right, int Bottom)
{
    public bool IsValid => Right > Left && Bottom > Top;
}

internal enum PointerLockFailureOperation
{
    None,
    ViewportBounds,
    ReadClipRectangle,
    SetClipRectangle,
    ReleaseClipRectangle,
    CursorVisibility
}

internal readonly record struct PointerLockFailure(
    PointerLockFailureOperation Operation, int Win32ErrorCode, int Revision);

internal delegate bool PointerClipBoundsProvider(
    out PointerClipBounds bounds, out int win32ErrorCode);

internal interface IPointerClipApi
{
    bool TryGetCurrentClip(out PointerClipBounds bounds, out int win32ErrorCode);
    bool TrySetClip(PointerClipBounds bounds, out int win32ErrorCode);
    bool TryReleaseClip(out int win32ErrorCode);
}

internal sealed class Win32PointerClipApi : IPointerClipApi
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    public bool TryGetCurrentClip(out PointerClipBounds bounds, out int win32ErrorCode)
    {
        Marshal.SetLastPInvokeError(0);
        if (GetClipCursor(out NativeRect rect))
        {
            bounds = new PointerClipBounds(rect.Left, rect.Top, rect.Right, rect.Bottom);
            win32ErrorCode = 0;
            return true;
        }

        bounds = default;
        win32ErrorCode = Marshal.GetLastPInvokeError();
        return false;
    }

    public bool TrySetClip(PointerClipBounds bounds, out int win32ErrorCode)
    {
        var rect = new NativeRect
        {
            Left = bounds.Left,
            Top = bounds.Top,
            Right = bounds.Right,
            Bottom = bounds.Bottom
        };
        Marshal.SetLastPInvokeError(0);
        bool succeeded = ClipCursor(ref rect);
        win32ErrorCode = succeeded ? 0 : Marshal.GetLastPInvokeError();
        return succeeded;
    }

    public bool TryReleaseClip(out int win32ErrorCode)
    {
        Marshal.SetLastPInvokeError(0);
        bool succeeded = ReleaseClipCursor(IntPtr.Zero);
        win32ErrorCode = succeeded ? 0 : Marshal.GetLastPInvokeError();
        return succeeded;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetClipCursor(out NativeRect rect);

    [DllImport("user32.dll", EntryPoint = "ClipCursor", SetLastError = true)]
    private static extern bool ClipCursor(ref NativeRect rect);

    [DllImport("user32.dll", EntryPoint = "ClipCursor", SetLastError = true)]
    private static extern bool ReleaseClipCursor(IntPtr rect);
}

/// <summary>
/// Owns first-person cursor visibility and the operating-system clip rectangle.
/// Its watchdog repairs the Win32 clip on a worker timer, independently of WPF's
/// dispatcher; all cursor/window callbacks are invoked only by the owner thread.
/// </summary>
internal sealed class FirstPersonPointerLockController : IDisposable
{
    private readonly object _sync = new();
    private readonly PointerClipBoundsProvider _getViewportBounds;
    private readonly IPointerClipApi _clipApi;
    private readonly Action<bool> _setCursorHidden;
    private readonly System.Threading.Timer _watchdog;
    private readonly TimeSpan _watchdogInterval;
    private readonly int _ownerThreadId = Environment.CurrentManagedThreadId;
    private int _locked;
    private int _disposed;
    private int _clipApplied;
    private int _releasePending;
    private int _lastNotifiedFailureOperation;
    private int _lastNotifiedFailureErrorCode;
    private int _lastFailureOperation;
    private int _lastWin32ErrorCode;
    private int _failureRevision;

    public event Action<PointerLockFailure>? FailureRecorded;

    public bool IsLocked => Volatile.Read(ref _locked) != 0;
    public bool IsClipApplied => Volatile.Read(ref _clipApplied) != 0;
    public int LastWin32ErrorCode => Volatile.Read(ref _lastWin32ErrorCode);
    public PointerLockFailure LastFailure => new(
        (PointerLockFailureOperation)Volatile.Read(ref _lastFailureOperation),
        LastWin32ErrorCode,
        Volatile.Read(ref _failureRevision));

    public FirstPersonPointerLockController(
        PointerClipBoundsProvider getViewportBounds,
        IPointerClipApi clipApi,
        Action<bool> setCursorHidden,
        TimeSpan? watchdogInterval = null)
    {
        _getViewportBounds = getViewportBounds ?? throw new ArgumentNullException(nameof(getViewportBounds));
        _clipApi = clipApi ?? throw new ArgumentNullException(nameof(clipApi));
        _setCursorHidden = setCursorHidden ?? throw new ArgumentNullException(nameof(setCursorHidden));
        _watchdogInterval = watchdogInterval ?? TimeSpan.FromMilliseconds(16);
        if (_watchdogInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(watchdogInterval));

        _watchdog = new System.Threading.Timer(
            WatchdogTick, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Changes the desired lock state and immediately reconciles the OS clip.</summary>
    public bool SetLocked(bool locked)
    {
        EnsureOwnerThread();
        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;

            Volatile.Write(ref _locked, locked ? 1 : 0);
            if (locked)
            {
                SetCursorVisibilityLocked(hidden: true);
                _watchdog.Change(_watchdogInterval, _watchdogInterval);
                return EnsureClipLocked();
            }

            bool released = ReleaseClipLocked();
            _watchdog.Change(
                released ? Timeout.InfiniteTimeSpan : _watchdogInterval,
                released ? Timeout.InfiniteTimeSpan : _watchdogInterval);
            SetCursorVisibilityLocked(hidden: false);
            return released;
        }
    }

    /// <summary>Rechecks the clip after viewport movement, resize, or monitor changes.</summary>
    public bool RefreshClip()
    {
        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            if (Volatile.Read(ref _locked) != 0)
                return EnsureClipLocked();
            if (Volatile.Read(ref _releasePending) == 0)
                return false;

            bool released = ReleaseClipLocked();
            if (released)
                _watchdog.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return released;
        }
    }

    private void WatchdogTick(object? state)
    {
        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (Volatile.Read(ref _locked) != 0)
            {
                EnsureClipLocked();
                return;
            }

            if (Volatile.Read(ref _releasePending) != 0 && ReleaseClipLocked())
                _watchdog.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private bool EnsureClipLocked()
    {
        if (!_getViewportBounds(out PointerClipBounds desired, out int boundsError))
        {
            RecordFailure(PointerLockFailureOperation.ViewportBounds,
                boundsError != 0 ? boundsError : 1400, notify: true);
            return false;
        }

        if (!desired.IsValid)
        {
            RecordFailure(PointerLockFailureOperation.ViewportBounds, 87, notify: true);
            return false;
        }

        if (_clipApi.TryGetCurrentClip(out PointerClipBounds current, out int readError))
        {
            if (current == desired)
            {
                Volatile.Write(ref _clipApplied, 1);
                Volatile.Write(ref _releasePending, 0);
                ClearFailureNotification();
                return true;
            }
        }
        else
        {
            // A failed read is retained for diagnostics, but still attempt to set
            // the intended clip rather than treating an unreadable state as success.
            RecordFailure(PointerLockFailureOperation.ReadClipRectangle, readError, notify: false);
        }

        if (_clipApi.TrySetClip(desired, out int setError))
        {
            Volatile.Write(ref _clipApplied, 1);
            Volatile.Write(ref _releasePending, 0);
            ClearFailureNotification();
            return true;
        }

        RecordFailure(PointerLockFailureOperation.SetClipRectangle, setError, notify: true);
        Volatile.Write(ref _clipApplied, 0);
        return false;
    }

    private bool ReleaseClipLocked()
    {
        if (_clipApi.TryReleaseClip(out int releaseError))
        {
            Volatile.Write(ref _clipApplied, 0);
            Volatile.Write(ref _releasePending, 0);
            ClearFailureNotification();
            return true;
        }

        Volatile.Write(ref _releasePending, 1);
        RecordFailure(PointerLockFailureOperation.ReleaseClipRectangle, releaseError, notify: true);
        return false;
    }

    private void SetCursorVisibilityLocked(bool hidden)
    {
        try
        {
            _setCursorHidden(hidden);
        }
        catch
        {
            RecordFailure(PointerLockFailureOperation.CursorVisibility, -1, notify: true);
        }
    }

    private void RecordFailure(PointerLockFailureOperation operation, int errorCode, bool notify)
    {
        int oldOperation = Volatile.Read(ref _lastFailureOperation);
        int oldError = Volatile.Read(ref _lastWin32ErrorCode);
        if (oldOperation != (int)operation || oldError != errorCode)
        {
            Volatile.Write(ref _lastFailureOperation, (int)operation);
            Volatile.Write(ref _lastWin32ErrorCode, errorCode);
            Interlocked.Increment(ref _failureRevision);
            FeatureIssueTracker.Record(
                "Input", operation.ToString(),
                "The first-person cursor lock could not be updated.",
                "Window", $"Win32 error {errorCode}");
        }

        if (notify)
        {
            int notifiedOperation = Volatile.Read(ref _lastNotifiedFailureOperation);
            int notifiedError = Volatile.Read(ref _lastNotifiedFailureErrorCode);
            if (notifiedOperation != (int)operation || notifiedError != errorCode)
            {
                Volatile.Write(ref _lastNotifiedFailureOperation, (int)operation);
                Volatile.Write(ref _lastNotifiedFailureErrorCode, errorCode);
                FailureRecorded?.Invoke(new PointerLockFailure(
                    operation, errorCode, Volatile.Read(ref _failureRevision)));
            }
        }
    }

    private void ClearFailureNotification()
    {
        Volatile.Write(ref _lastNotifiedFailureOperation, (int)PointerLockFailureOperation.None);
        Volatile.Write(ref _lastNotifiedFailureErrorCode, 0);
    }

    private void EnsureOwnerThread()
    {
        if (Environment.CurrentManagedThreadId != _ownerThreadId)
            throw new InvalidOperationException("Cursor visibility transitions must run on the controller's owner thread.");
    }

    public void Dispose()
    {
        EnsureOwnerThread();
        lock (_sync)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Volatile.Write(ref _locked, 0);
            _watchdog.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _watchdog.Dispose();
            ReleaseClipLocked();
            SetCursorVisibilityLocked(hidden: false);
        }
    }
}

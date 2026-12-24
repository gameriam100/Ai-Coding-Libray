namespace VoxelForge.Native;

internal static class PlayerInputBufferDiagnostics
{
    public static void RunAll()
    {
        VerifyAccumulationAndSingleConsumption();
        VerifyOrderedMouseInputSnapshots();
        VerifyClearDiscardsPendingInput();
        VerifyConcurrentHighRateAccumulation();
        VerifyRevisionedSnapshotPublication();
        VerifyDuplicatePointerButtonTransitionsAreSuppressed();
        VerifyConcurrentDuplicateButtonPressIsAcceptedOnce();
        VerifyPointerClipKeepAliveConditions();
        VerifyFirstPersonPointerLockLifecycle();
        VerifyPointerLockWatchdogRunsOffDispatcher();
        VerifyFirstPersonPointerSourcePriority();
        VerifyButtonTransitionsAreDeduplicatedAcrossSources();
        VerifyNativeFallbackWhenRawInputIsSilent();
        VerifyMissingPointerReleasesAreDetected();
        VerifyMirrorExpiryAndPendingCounts();
        VerifyFocusResetClearsMirrorsAndHeldState();
        VerifySamePacketMotionPrecedesButtonAction();
        VerifyNativePointerCaptureRules();
    }

    private static void VerifyAccumulationAndSingleConsumption()
    {
        var buffer = new AtomicMouseDeltaBuffer();
        buffer.Add(2.5, -1.25);
        buffer.Add(3.5, 4.25);
        buffer.Add(-1.0, -2.0);

        AssertNear(buffer.Magnitude, 6.0, "Accumulated mouse-delta magnitude");
        (double x, double y) = buffer.Consume();
        AssertNear(x, 5.0, "Accumulated horizontal mouse delta");
        AssertNear(y, 1.0, "Accumulated vertical mouse delta");

        (x, y) = buffer.Consume();
        AssertNear(x, 0.0, "Horizontal delta after consumption");
        AssertNear(y, 0.0, "Vertical delta after consumption");
        AssertNear(buffer.Magnitude, 0.0, "Magnitude after consumption");
    }

    private static void VerifyOrderedMouseInputSnapshots()
    {
        var buffer = new AtomicMouseDeltaBuffer();
        buffer.Add(4.0, -3.0);

        OrderedMouseDeltaSnapshot beforePress = buffer.ConsumeOrdered();
        if (beforePress.Sequence != 1)
            throw new InvalidOperationException("A consumed mouse packet must advance the input sequence exactly once.");
        AssertNear(beforePress.X, 4.0, "Mouse delta ordered before button press");
        AssertNear(beforePress.Y, -3.0, "Mouse delta ordered before button press (vertical)");

        buffer.Add(-2.0, 5.0);
        OrderedMouseDeltaSnapshot beforeRelease = buffer.ConsumeOrdered();
        if (beforeRelease.Sequence != 2)
            throw new InvalidOperationException("A later mouse packet must have a strictly newer input sequence.");
        AssertNear(beforeRelease.X, -2.0, "Mouse delta ordered before button release");
        AssertNear(beforeRelease.Y, 5.0, "Mouse delta ordered before button release (vertical)");

        OrderedMouseDeltaSnapshot empty = buffer.ConsumeOrdered();
        if (empty.Sequence != beforeRelease.Sequence)
            throw new InvalidOperationException("Consuming an empty buffer must not fabricate a new input sequence.");
        AssertNear(empty.X, 0.0, "Mouse delta after ordered consumption");
        AssertNear(empty.Y, 0.0, "Mouse delta after ordered consumption (vertical)");

        buffer.Clear();
        if (buffer.Sequence != beforeRelease.Sequence)
            throw new InvalidOperationException("Clearing pending deltas must not rewind the monotonic input sequence.");
    }

    private static void VerifyClearDiscardsPendingInput()
    {
        var buffer = new AtomicMouseDeltaBuffer();
        buffer.Add(14.0, -9.0);
        buffer.Clear();

        AssertNear(buffer.Magnitude, 0.0, "Magnitude after clearing pending input");
        (double x, double y) = buffer.Consume();
        AssertNear(x, 0.0, "Horizontal delta after clearing");
        AssertNear(y, 0.0, "Vertical delta after clearing");
    }

    private static void VerifyConcurrentHighRateAccumulation()
    {
        const int writerCount = 8;
        const int updatesPerWriter = 10_000;
        var buffer = new AtomicMouseDeltaBuffer();

        Parallel.For(0, writerCount, _ =>
        {
            for (int i = 0; i < updatesPerWriter; i++)
                buffer.Add(0.25, -0.5);
        });

        double updateCount = writerCount * (double)updatesPerWriter;
        (double x, double y) = buffer.Consume();
        AssertNear(x, updateCount * 0.25, "Concurrent horizontal mouse delta");
        AssertNear(y, updateCount * -0.5, "Concurrent vertical mouse delta");
    }


    private static void VerifyRevisionedSnapshotPublication()
    {
        var mailbox = new RevisionedLatestMailbox<string>();
        mailbox.SetRevision(10, clearPending: true);

        if (!mailbox.Publish(10, "first"))
            throw new InvalidOperationException("The active simulation revision should publish a snapshot.");
        if (!mailbox.Publish(10, "latest"))
            throw new InvalidOperationException("A newer snapshot from the active revision should replace the prior one.");
        if (mailbox.Publish(9, "stale"))
            throw new InvalidOperationException("A stale simulation revision must not publish.");

        // Stopping simulation advances the revision but intentionally retains
        // the last completed snapshot so focus/menu transitions can restore it.
        mailbox.SetRevision(11, clearPending: false);
        var retained = mailbox.TakeLatest();
        if (retained is not { Revision: 10, Value: "latest" })
            throw new InvalidOperationException("Stopping simulation must retain its final snapshot.");

        if (mailbox.Publish(10, "after-stop"))
            throw new InvalidOperationException("A stopped simulation revision must not publish after the revision changes.");

        mailbox.SetRevision(12, clearPending: true);
        if (mailbox.TakeLatest() is not null)
            throw new InvalidOperationException("Starting a fresh simulation must clear snapshots from the prior session.");
        if (!mailbox.Publish(12, "new-session"))
            throw new InvalidOperationException("The new active simulation revision should publish.");
    }


    private static void VerifyDuplicatePointerButtonTransitionsAreSuppressed()
    {
        var gate = new PointerButtonEventGate();

        if (!gate.TryAccept(PointerButtonKind.Left, pressed: true))
            throw new InvalidOperationException("The first left-button press should be accepted.");
        if (gate.TryAccept(PointerButtonKind.Left, pressed: true))
            throw new InvalidOperationException("A duplicate left-button press must be ignored.");
        if (!gate.TryAccept(PointerButtonKind.Right, pressed: true))
            throw new InvalidOperationException("A separate right-button press should be accepted while left is held.");
        if (!gate.TryAccept(PointerButtonKind.Left, pressed: false))
            throw new InvalidOperationException("The left-button release should be accepted.");
        if (gate.TryAccept(PointerButtonKind.Left, pressed: false))
            throw new InvalidOperationException("A duplicate left-button release must be ignored.");
        if (!gate.TryAccept(PointerButtonKind.Left, pressed: true))
            throw new InvalidOperationException("A rapid new click after release should be accepted.");

        // A focus/capture loss finalizes all active interactions and resets the gate.
        gate.Reset();
        if (gate.TryAccept(PointerButtonKind.Left, pressed: false))
            throw new InvalidOperationException("A late release after interaction finalization must be ignored.");
        if (gate.TryAccept(PointerButtonKind.Right, pressed: false))
            throw new InvalidOperationException("A held button cleared during focus loss must not release twice.");
        if (!gate.TryAccept(PointerButtonKind.Middle, pressed: true))
            throw new InvalidOperationException("Pointer-button state should accept input after focus is restored.");
    }


    private static void VerifyPointerClipKeepAliveConditions()
    {
        if (!PointerLockRules.ShouldKeepPointerClipped(true, false, true, true, 640, 480))
            throw new InvalidOperationException("Active first-person gameplay must keep the viewport cursor clipped.");
        if (PointerLockRules.ShouldKeepPointerClipped(false, false, true, true, 640, 480))
            throw new InvalidOperationException("Editor mode must not keep first-person cursor clipping active.");
        if (PointerLockRules.ShouldKeepPointerClipped(true, true, true, true, 640, 480))
            throw new InvalidOperationException("The open gameplay menu must release first-person cursor clipping.");
        if (PointerLockRules.ShouldKeepPointerClipped(true, false, false, true, 640, 480))
            throw new InvalidOperationException("An inactive window must release first-person cursor clipping.");
        if (PointerLockRules.ShouldKeepPointerClipped(true, false, true, false, 640, 480))
            throw new InvalidOperationException("A hidden viewport must release first-person cursor clipping.");
        if (PointerLockRules.ShouldKeepPointerClipped(true, false, true, true, 1, 480))
            throw new InvalidOperationException("A minimized or zero-width viewport must release cursor clipping.");
    }

    private static void VerifyConcurrentDuplicateButtonPressIsAcceptedOnce()
    {
        var gate = new PointerButtonEventGate();
        int acceptedPresses = 0;

        Parallel.For(0, 64, _ =>
        {
            if (gate.TryAccept(PointerButtonKind.Right, pressed: true))
                Interlocked.Increment(ref acceptedPresses);
        });

        if (acceptedPresses != 1)
            throw new InvalidOperationException($"Concurrent duplicate press notifications accepted {acceptedPresses} transitions instead of one.");
        if (!gate.TryAccept(PointerButtonKind.Right, pressed: false))
            throw new InvalidOperationException("The accepted held-button transition should release exactly once.");
    }

    private static void VerifyFirstPersonPointerSourcePriority()
    {
        if (FirstPersonPointerInputRules.Resolve(false, false, true, true) != PointerButtonInputSource.None)
            throw new InvalidOperationException("Editor mode must not select a first-person button source.");
        if (FirstPersonPointerInputRules.Resolve(true, true, true, true) != PointerButtonInputSource.None)
            throw new InvalidOperationException("The open gameplay menu must not select a gameplay button source.");
        if (!FirstPersonPointerInputRules.IsSourceActive(true, true, true, true, PointerButtonInputSource.Wpf))
            throw new InvalidOperationException("The WPF viewport must still receive unpinned grid clicks while the gameplay menu is open.");
        if (FirstPersonPointerInputRules.Resolve(true, false, true, true) != PointerButtonInputSource.RawInput)
            throw new InvalidOperationException("Registered Raw Input must be the authoritative first-person button source.");
        if (FirstPersonPointerInputRules.Resolve(true, false, false, true) != PointerButtonInputSource.NativeRenderer)
            throw new InvalidOperationException("The native renderer must be the fallback when Raw Input is unavailable.");
        if (FirstPersonPointerInputRules.Resolve(true, false, false, false) != PointerButtonInputSource.Wpf)
            throw new InvalidOperationException("WPF must be the final fallback when the native renderer is unavailable.");
        if (!FirstPersonPointerInputRules.IsSourceActive(true, false, true, true, PointerButtonInputSource.NativeRenderer))
            throw new InvalidOperationException("The native renderer must remain an active backup when Raw Input is registered.");
        if (!FirstPersonPointerInputRules.IsSourceActive(true, false, false, true, PointerButtonInputSource.NativeRenderer))
            throw new InvalidOperationException("The native renderer fallback should be active when Raw Input is unavailable.");
        if (FirstPersonPointerInputRules.IsSourceActive(true, false, true, true, PointerButtonInputSource.Wpf))
            throw new InvalidOperationException("WPF must not compete with the visible native renderer in first-person gameplay.");
        if (!FirstPersonPointerInputRules.IsSourceActive(true, false, true, false, PointerButtonInputSource.Wpf))
            throw new InvalidOperationException("WPF must back up Raw Input when the native renderer is unavailable.");
        if (!FirstPersonPointerInputRules.IsSourceActive(false, false, true, true, PointerButtonInputSource.Wpf))
            throw new InvalidOperationException("Editor WPF input must remain available outside first-person gameplay.");
    }

    private static void VerifyButtonTransitionsAreDeduplicatedAcrossSources()
    {
        var gate = new PointerButtonEventGate(mirrorLifetime: TimeSpan.FromSeconds(5));
        if (!gate.TryAccept(PointerButtonKind.Right, true, PointerButtonInputSource.RawInput))
            throw new InvalidOperationException("The authoritative Raw Input press should be accepted.");
        if (gate.TryAccept(PointerButtonKind.Right, true, PointerButtonInputSource.NativeRenderer))
            throw new InvalidOperationException("A duplicate native-renderer press must not start a second placement.");
        if (gate.TryAccept(PointerButtonKind.Right, true, PointerButtonInputSource.Wpf))
            throw new InvalidOperationException("A duplicate WPF press must not start a second placement.");
        if (!gate.TryAccept(PointerButtonKind.Right, false, PointerButtonInputSource.RawInput))
            throw new InvalidOperationException("The authoritative Raw Input release should be accepted.");
        if (gate.TryAccept(PointerButtonKind.Right, false, PointerButtonInputSource.NativeRenderer))
            throw new InvalidOperationException("The native fallback must not replay the completed release after the Raw Input click ended.");
        if (gate.TryAccept(PointerButtonKind.Right, false, PointerButtonInputSource.Wpf))
            throw new InvalidOperationException("The WPF fallback must not replay the completed release after the Raw Input click ended.");

        if (gate.AcceptedTransitions != 2 || gate.DuplicateTransitions != 4)
            throw new InvalidOperationException("Cross-source diagnostics must count two accepted transitions and four mirrored duplicates.");
        if (gate.LastAcceptedSource != PointerButtonInputSource.RawInput || gate.PressedMask != 0)
            throw new InvalidOperationException("The accepted source and final button state must match the input sequence.");
        if (gate.MatchedMirrors != 4 || gate.ExpiredMirrors != 0 || gate.PendingMirrors != 0)
            throw new InvalidOperationException("Cross-source click-cycle diagnostics must count matched and fully consumed mirrors.");
    }

    private static void VerifyNativeFallbackWhenRawInputIsSilent()
    {
        var gate = new PointerButtonEventGate(mirrorLifetime: TimeSpan.FromSeconds(5));
        if (!gate.TryAccept(PointerButtonKind.Left, true, PointerButtonInputSource.NativeRenderer))
            throw new InvalidOperationException("The native renderer must accept a button press when Raw Input is silent.");
        if (gate.TryAccept(PointerButtonKind.Left, true, PointerButtonInputSource.RawInput))
            throw new InvalidOperationException("A later Raw Input copy must not replay a native fallback press.");
        if (!gate.TryAccept(PointerButtonKind.Left, false, PointerButtonInputSource.NativeRenderer))
            throw new InvalidOperationException("The native renderer must deliver the matching release when Raw Input is silent.");
        if (gate.TryAccept(PointerButtonKind.Left, false, PointerButtonInputSource.RawInput))
            throw new InvalidOperationException("A later Raw Input copy must not replay a native fallback release.");
        if (gate.PressedMask != 0 || gate.AcceptedTransitions != 2 || gate.DuplicateTransitions != 2)
            throw new InvalidOperationException("Silent Raw Input fallback must complete one press/release cycle exactly once.");
        if (gate.MatchedMirrors != 2 || gate.LastAcceptedSource != PointerButtonInputSource.NativeRenderer)
            throw new InvalidOperationException("Native fallback telemetry must report Raw Input mirror matches and the native accepted source.");
    }

    private static void VerifyMissingPointerReleasesAreDetected()
    {
        var gate = new PointerButtonEventGate();
        if (!gate.TryAccept(PointerButtonKind.Left, true, PointerButtonInputSource.NativeRenderer) ||
            !gate.TryAccept(PointerButtonKind.Right, true, PointerButtonInputSource.RawInput))
            throw new InvalidOperationException("Both independent buttons should enter the pressed mask.");

        int missing = gate.GetMissingReleaseMask(physicallyPressedMask: 0b010);
        if (missing != 0b001)
            throw new InvalidOperationException("Only the physically released left button should be selected for recovery.");

        if (!gate.TryAccept(PointerButtonKind.Left, false, PointerButtonInputSource.PhysicalRecovery))
            throw new InvalidOperationException("A recovered release should clear the stuck left-button state.");
        if (gate.GetMissingReleaseMask(physicallyPressedMask: 0b010) != 0 ||
            gate.PressedMask != 0b010)
            throw new InvalidOperationException("Release recovery must preserve another button that is still physically held.");

        gate.Reset();
        if (gate.GetMissingReleaseMask(0) != 0)
            throw new InvalidOperationException("Focus-loss reset must clear all pending button recovery state.");
        if (gate.RecoveredReleases != 1 ||
            gate.LastAcceptedSource != PointerButtonInputSource.PhysicalRecovery)
            throw new InvalidOperationException("Physical recovery must be counted and expose its accepted source.");
    }

    private static void VerifyMirrorExpiryAndPendingCounts()
    {
        long now = 0;
        var gate = new PointerButtonEventGate(
            timestampProvider: () => now,
            mirrorLifetime: TimeSpan.FromMilliseconds(50));

        if (!gate.TryAccept(PointerButtonKind.Left, true, PointerButtonInputSource.RawInput))
            throw new InvalidOperationException("The initial Raw Input press should be accepted.");
        if (gate.PendingMirrors != 2)
            throw new InvalidOperationException("An accepted transition should create one mirror for each alternate input source.");

        now = System.Diagnostics.Stopwatch.Frequency / 10;
        if (gate.PendingMirrors != 0 || gate.ExpiredMirrors != 2)
            throw new InvalidOperationException("Reading pending mirrors must expire stale entries for every alternate source.");
        if (gate.TryAccept(PointerButtonKind.Left, true, PointerButtonInputSource.NativeRenderer))
            throw new InvalidOperationException("An expired duplicate press must not re-press a held button.");
        if (gate.ExpiredMirrors != 2 || gate.MatchedMirrors != 0)
            throw new InvalidOperationException("Mirror expiry must be counted separately from a matched duplicate.");
    }

    private static void VerifyFocusResetClearsMirrorsAndHeldState()
    {
        var gate = new PointerButtonEventGate();
        if (!gate.TryAccept(PointerButtonKind.Right, true, PointerButtonInputSource.RawInput))
            throw new InvalidOperationException("The pre-focus-loss press should be accepted.");
        if (gate.PressedMask != 0b010 || gate.PendingMirrors == 0)
            throw new InvalidOperationException("The setup must leave a held button and outstanding mirrors.");

        gate.Reset();
        if (gate.PressedMask != 0 || gate.PendingMirrors != 0)
            throw new InvalidOperationException("Focus/menu reset must clear held buttons and outstanding source mirrors.");

        if (!gate.TryAccept(PointerButtonKind.Right, true, PointerButtonInputSource.NativeRenderer))
            throw new InvalidOperationException("A fresh press after focus returns must not be suppressed by an old source mirror.");
    }

    private static void VerifySamePacketMotionPrecedesButtonAction()
    {
        var buffer = new AtomicMouseDeltaBuffer();
        var gate = new PointerButtonEventGate();
        bool buttonAccepted = false;
        OrderedPointerPacketRouter.Dispatch(
            hasMotion: true,
            deltaX: 7,
            deltaY: -4,
            enqueueMotion: (x, y) => buffer.Add(x, y),
            dispatchButtons: () =>
            {
                OrderedMouseDeltaSnapshot poseInput = buffer.ConsumeOrdered();
                if (poseInput.Sequence != 1 || poseInput.X != 7 || poseInput.Y != -4)
                    throw new InvalidOperationException("A same-packet click must observe its look delta before dispatch.");
                buttonAccepted = gate.TryAccept(
                    PointerButtonKind.Right, true, PointerButtonInputSource.RawInput);
            });

        if (!buttonAccepted || gate.PressedMask != 0b010)
            throw new InvalidOperationException("The ordered same-packet right-button action should be accepted once.");
    }

    private static void VerifyNativePointerCaptureRules()
    {
        if (FirstPersonPointerInputRules.ShouldCaptureNativePointer(false))
            throw new InvalidOperationException("The native renderer must release capture when first-person pointer lock is disabled.");
        if (!FirstPersonPointerInputRules.ShouldCaptureNativePointer(true))
            throw new InvalidOperationException("The native renderer must retain capture throughout first-person gameplay, including with no button held.");

        // Right-button down/up changes the build stroke, not the pointer-lock
        // lifetime. Native capture remains enabled between placement clicks.
        bool capturedDuringPlace = FirstPersonPointerInputRules.ShouldCaptureNativePointer(true);
        bool capturedAfterRightRelease = FirstPersonPointerInputRules.ShouldCaptureNativePointer(true);
        if (!capturedDuringPlace || !capturedAfterRightRelease)
            throw new InvalidOperationException("Right-button release must not release native mouse capture while first-person gameplay remains locked.");
    }

    private static void VerifyFirstPersonPointerLockLifecycle()
    {
        PointerClipBounds viewport = new(100, 80, 900, 680);
        bool boundsAvailable = true;
        int boundsError = 0;
        bool cursorHidden = false;
        var cursorTransitions = new List<bool>();
        var clipApi = new FakePointerClipApi
        {
            CurrentClip = new PointerClipBounds(0, 0, 1920, 1080)
        };

        bool GetBounds(out PointerClipBounds bounds, out int errorCode)
        {
            bounds = viewport;
            errorCode = boundsError;
            return boundsAvailable;
        }

        using var controller = new FirstPersonPointerLockController(
            GetBounds,
            clipApi,
            hidden =>
            {
                cursorHidden = hidden;
                cursorTransitions.Add(hidden);
            },
            TimeSpan.FromHours(1));

        if (!controller.SetLocked(true) || !controller.IsLocked || !controller.IsClipApplied)
            throw new InvalidOperationException("Entering gameplay must hide the cursor and apply the viewport clip.");
        if (!cursorHidden || clipApi.CurrentClip != viewport)
            throw new InvalidOperationException("The lock controller must synchronize cursor visibility with the OS clip.");

        viewport = new PointerClipBounds(120, 90, 920, 690);
        if (!controller.RefreshClip() || clipApi.CurrentClip != viewport)
            throw new InvalidOperationException("Moving or resizing the viewport must update the clip rectangle.");

        boundsAvailable = false;
        boundsError = 1400;
        if (controller.RefreshClip() || clipApi.CurrentClip != viewport || !controller.IsClipApplied)
            throw new InvalidOperationException("A transient viewport-handle failure must preserve the last valid clip without reporting a fresh clip as applied.");
        if (controller.LastFailure.Operation != PointerLockFailureOperation.ViewportBounds ||
            controller.LastWin32ErrorCode != 1400)
            throw new InvalidOperationException("Viewport lookup failures must retain their Win32 error for diagnostics.");

        boundsAvailable = true;
        boundsError = 0;
        viewport = new PointerClipBounds(140, 100, 940, 700);
        clipApi.ReadErrorCode = 5;
        if (!controller.RefreshClip() || clipApi.CurrentClip != viewport)
            throw new InvalidOperationException("A failed clip read must not prevent the controller from applying the required clip.");
        if (controller.LastFailure.Operation != PointerLockFailureOperation.ReadClipRectangle ||
            controller.LastWin32ErrorCode != 5)
            throw new InvalidOperationException("Clip-read failures must be recorded even when a subsequent set succeeds.");

        viewport = new PointerClipBounds(160, 110, 960, 710);
        clipApi.ReadErrorCode = 0;
        clipApi.SetErrorCode = 5;
        if (controller.RefreshClip() || controller.IsClipApplied)
            throw new InvalidOperationException("A failed ClipCursor call must not be reported as an active clip.");
        if (controller.LastFailure.Operation != PointerLockFailureOperation.SetClipRectangle ||
            controller.LastWin32ErrorCode != 5)
            throw new InvalidOperationException("ClipCursor failures must preserve the actual Win32 error.");

        clipApi.SetErrorCode = 0;
        if (!controller.RefreshClip() || clipApi.CurrentClip != viewport)
            throw new InvalidOperationException("The watchdog must recover after a transient ClipCursor failure.");

        clipApi.ReleaseErrorCode = 5;
        if (controller.SetLocked(false) || controller.IsLocked || !controller.IsClipApplied || cursorHidden)
            throw new InvalidOperationException("Unlock must change the desired state and reveal the cursor even when release reports a failure.");
        if (controller.LastFailure.Operation != PointerLockFailureOperation.ReleaseClipRectangle ||
            controller.LastWin32ErrorCode != 5)
            throw new InvalidOperationException("Clip release failures must be retained for diagnostics.");

        clipApi.ReleaseErrorCode = 0;
        if (!controller.RefreshClip() || controller.IsClipApplied || clipApi.CurrentClip is not null)
            throw new InvalidOperationException("The worker watchdog retry must release the OS clip after a transient unlock failure.");
        if (cursorTransitions.Count < 2 || cursorTransitions[0] != true || cursorTransitions[^1] != false)
            throw new InvalidOperationException("Cursor visibility must transition to hidden on lock and visible on unlock.");
    }

    private static void VerifyPointerLockWatchdogRunsOffDispatcher()
    {
        PointerClipBounds viewport = new(20, 30, 620, 430);
        int ownerThreadId = Environment.CurrentManagedThreadId;
        var releaseSucceeded = new ManualResetEventSlim(false);
        var clipApi = new FakePointerClipApi
        {
            CurrentClip = viewport,
            ReleaseErrorCode = 5,
            ReleaseSucceeded = releaseSucceeded
        };

        bool GetBounds(out PointerClipBounds bounds, out int errorCode)
        {
            bounds = viewport;
            errorCode = 0;
            return true;
        }

        var controller = new FirstPersonPointerLockController(
            GetBounds,
            clipApi,
            _ => { },
            TimeSpan.FromMilliseconds(10));
        try
        {
            if (!controller.SetLocked(true))
                throw new InvalidOperationException("The watchdog test must first establish a valid lock.");
            if (controller.SetLocked(false))
                throw new InvalidOperationException("The first unlock attempt should fail while the fake Win32 API rejects release.");

            clipApi.ReleaseErrorCode = 0;
            if (!releaseSucceeded.Wait(TimeSpan.FromSeconds(2)))
                throw new InvalidOperationException("The worker watchdog did not retry a failed OS clip release.");
            if (clipApi.LastReleaseThreadId == ownerThreadId)
                throw new InvalidOperationException("OS clip watchdog retries must not run on the WPF/controller owner thread.");
            if (controller.IsLocked || controller.IsClipApplied || clipApi.CurrentClip is not null)
                throw new InvalidOperationException("The worker watchdog must complete the pending unlock and clear clip state.");
        }
        finally
        {
            controller.Dispose();
            clipApi.ReleaseSucceeded = null;
            releaseSucceeded.Dispose();
        }
    }

    private sealed class FakePointerClipApi : IPointerClipApi
    {
        public PointerClipBounds? CurrentClip { get; set; }
        public int ReadErrorCode { get; set; }
        public int SetErrorCode { get; set; }
        public int ReleaseErrorCode { get; set; }
        public ManualResetEventSlim? ReleaseSucceeded { get; set; }
        public int LastReleaseThreadId { get; private set; }

        public bool TryGetCurrentClip(out PointerClipBounds bounds, out int win32ErrorCode)
        {
            if (ReadErrorCode != 0)
            {
                bounds = default;
                win32ErrorCode = ReadErrorCode;
                return false;
            }

            bounds = CurrentClip ?? new PointerClipBounds(0, 0, 1920, 1080);
            win32ErrorCode = 0;
            return true;
        }

        public bool TrySetClip(PointerClipBounds bounds, out int win32ErrorCode)
        {
            win32ErrorCode = SetErrorCode;
            if (SetErrorCode != 0) return false;
            CurrentClip = bounds;
            return true;
        }

        public bool TryReleaseClip(out int win32ErrorCode)
        {
            win32ErrorCode = ReleaseErrorCode;
            if (ReleaseErrorCode != 0) return false;
            CurrentClip = null;
            LastReleaseThreadId = Environment.CurrentManagedThreadId;
            ReleaseSucceeded?.Set();
            return true;
        }
    }

    private static void AssertNear(double actual, double expected, string description)
    {
        if (Math.Abs(actual - expected) > 1e-9)
            throw new InvalidOperationException($"{description}: expected {expected}, got {actual}.");
    }
}

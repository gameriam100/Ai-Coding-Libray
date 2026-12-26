using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace VoxelForge.Native;

/// <summary>Finger input on the 3D view and the on-screen touch pad.</summary>
public partial class MainWindow
{
    private readonly TouchGestures _gestures = new();
    private DispatcherTimer? _longPressTimer;
    private DispatcherTimer? _padTimer;
    private bool _touchSeen;
    private bool _touchActive;  // the last input was a finger: first person must not grab the cursor
    private bool _touchActing;  // a tap is being turned into a click
    private MouseButton? _touchDrag;  // the button a one-finger tool drag holds down
    private Point _touchDragPoint;
    private long _lastTouchTimestamp;
    private string _touchHudMode = "Auto";
    private Popup? _padPopup;
    private Popup? _actionPopup;
    private Button? _hudModeButton;
    private int _padMask;
    private long _padTick;

    private void NoteTouch()
    {
        _lastTouchTimestamp = Environment.TickCount64;
        bool first = !_touchSeen;
        _touchSeen = true;
        if (!_touchActive)
        {
            _touchActive = true;
            ApplyInteractivePointerState(focusViewport: false, recenterPointer: false);
        }
        if (first) RefreshOverlays();
    }

    /// <summary>A real mouse button: first person may lock the cursor again.</summary>
    private void NoteMouse()
    {
        if (_gestures.Active || Environment.TickCount64 - _lastTouchTimestamp < 800) return;
        _touchActive = false;
    }

    private void RenderHost_Touch(int id, TouchPhase phase, double screenX, double screenY)
    {
        try
        {
            // Posted, not invoked: the window procedure must return before anything edits the world.
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (_renderShutdown.IsCancellationRequested || !_editorStateInitialized) return;
                if (!TryGetViewportPointFromScreen(screenX, screenY, out Point point)) return;
                OnViewportTouch(id, phase, point);
            }));
        }
        catch (InvalidOperationException) { }
    }

    internal void OnViewportTouch(int id, TouchPhase phase, Point point)
    {
        NoteTouch();
        long now = Environment.TickCount64;
        TouchGesture gesture = default;
        switch (phase)
        {
            case TouchPhase.Down:
                gesture = _gestures.Down(id, point.X, point.Y, now, !_gestures.Active && FingerDragsTool(point));
                break;
            case TouchPhase.Move: gesture = _gestures.Move(id, point.X, point.Y, now); break;
            case TouchPhase.Up: gesture = _gestures.Up(id, point.X, point.Y, now); break;
            case TouchPhase.Cancel: gesture = _gestures.Cancel(id); break;
        }
        ApplyGesture(gesture);

        if (_longPressTimer is null)
        {
            _longPressTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(40) };
            _longPressTimer.Tick += (_, _) =>
            {
                ApplyGesture(_gestures.Tick(Environment.TickCount64));
                if (!_gestures.AwaitingLongPress) _longPressTimer!.Stop();
            };
        }
        if (_gestures.AwaitingLongPress) _longPressTimer.Start();
        else _longPressTimer.Stop();
    }

    private void ApplyGesture(in TouchGesture gesture)
    {
        bool playing = _isInteractive && !_interactiveMenuOpen;
        switch (gesture.Kind)
        {
            case TouchGestureKind.Tap: TouchAct(new Point(gesture.X, gesture.Y), longPress: false); break;
            case TouchGestureKind.LongPress: TouchAct(new Point(gesture.X, gesture.Y), longPress: true); break;
            case TouchGestureKind.DragStart:
                BeginTouchDrag(new Point(gesture.X - gesture.DX, gesture.Y - gesture.DY));
                MoveTouchDrag(new Point(gesture.X, gesture.Y));
                break;
            case TouchGestureKind.DragMove: MoveTouchDrag(new Point(gesture.X, gesture.Y)); break;
            case TouchGestureKind.DragEnd: EndTouchDrag(); break;
            case TouchGestureKind.Look when playing:
                _pendingRawMouse.Add(gesture.DX * 1.6, gesture.DY * 1.6);
                break;
            case TouchGestureKind.Look:
                _yaw -= gesture.DX * 0.006;
                _pitch = Math.Clamp(_pitch + gesture.DY * 0.0055, -1.48, 1.48);
                ScheduleOrbitCameraUpdate();
                break;
            case TouchGestureKind.PanZoom when !_isInteractive:
                PanZoom(gesture.DX, gesture.DY, gesture.Zoom);
                break;
        }
    }

    private void PanZoom(double dx, double dy, double zoom)
    {
        _distance = Math.Clamp(_distance / zoom, 3.5, 500);
        double blocksPerDip = 2 * _distance * Math.Tan(_fieldOfView * Math.PI / 360) /
            Math.Max(1, OpenGlViewport.ActualHeight);
        var right = new Vector3D(Math.Cos(_yaw), 0, -Math.Sin(_yaw));
        var up = new Vector3D(-Math.Sin(_pitch) * Math.Sin(_yaw), Math.Cos(_pitch), -Math.Sin(_pitch) * Math.Cos(_yaw));
        _focus += (up * dy - right * dx) * blocksPerDip;
        ScheduleOrbitCameraUpdate();
    }

    /// <summary>Tap and long press become a click of the matching button, so every mode behaves as with a mouse.</summary>
    private void TouchAct(Point viewportPoint, bool longPress)
    {
        bool corners = IsSelectionToolActive() || _ghostClip is not null;
        MouseButton button = _activeTab == "attributes" || TouchGestures.Breaks(longPress, _tapBreaks, corners)
            ? MouseButton.Left : MouseButton.Right;
        _touchActing = true;
        try
        {
            RunBuildAction("Tap", () =>
            {
                _lastMouse = _lastPreviewPoint = ResolveBuildPointerPosition(viewportPoint, _isInteractive && _interactiveMenuOpen);
                WorldView_MouseDownCore(button, viewportPoint, nativeInput: true,
                    inputSource: PointerButtonInputSource.NativeRenderer);
                WorldView_MouseUpCore(button, viewportPoint, nativeInput: true,
                    inputSource: PointerButtonInputSource.NativeRenderer);
            });
        }
        finally { _touchActing = false; }
    }

    /// <summary>In the orbit view a finger draws, or moves a selection handle, instead of turning the camera.</summary>
    private bool FingerDragsTool(Point viewportPoint)
    {
        if (_isInteractive || _pickArmed || _ghostClip is not null || _activeTab == "attributes") return false;
        if (_editorMode == "Drawing") return true;
        return _editorMode == "Selection" && _selectionA is not null && _selectionB is not null &&
            HitSelectionHandle(ToRendererViewportPoint(viewportPoint)) is not null;
    }

    private void BeginTouchDrag(Point viewportPoint)
    {
        MouseButton button = _editorMode == "Selection" || _tapBreaks ? MouseButton.Left : MouseButton.Right;
        _touchDrag = button;
        _touchDragPoint = viewportPoint;
        _touchActing = true;
        try
        {
            RunBuildAction("Drag", () =>
            {
                _lastMouse = _lastPreviewPoint = ResolveBuildPointerPosition(viewportPoint, menuMouseEdit: false);
                WorldView_MouseDownCore(button, viewportPoint, nativeInput: true,
                    inputSource: PointerButtonInputSource.NativeRenderer);
            });
        }
        finally { _touchActing = false; }
    }

    private void MoveTouchDrag(Point viewportPoint)
    {
        if (_touchDrag is not MouseButton button) return;
        _touchDragPoint = viewportPoint;
        RunBuildAction("Drag", () => WorldView_MouseMoveCore(viewportPoint,
            button == MouseButton.Left, button == MouseButton.Right, false, nativeInput: true));
    }

    private void EndTouchDrag()
    {
        if (_touchDrag is not MouseButton button) return;
        _touchDrag = null;
        RunBuildAction("Drag", () => WorldView_MouseUpCore(button, _touchDragPoint, nativeInput: true,
            inputSource: PointerButtonInputSource.NativeRenderer));
    }

    private void ResetTouch()
    {
        _longPressTimer?.Stop();
        ApplyGesture(_gestures.Reset());
    }

    private void TouchHud_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || TouchHudBox.SelectedItem is not ComboBoxItem item) return;
        _touchHudMode = item.Tag?.ToString() is "On" or "Off" ? (string)item.Tag : "Auto";
        RefreshOverlays();
        SaveUserSettings();
    }

    private void RefreshTouchHud(bool usable)
    {
        bool show = usable && _editorStateInitialized &&
            (_touchHudMode == "On" || (_touchHudMode == "Auto" && _touchSeen));
        if (!show)
        {
            if (_padPopup is not null) _padPopup.IsOpen = false;
            if (_actionPopup is not null) _actionPopup.IsOpen = false;
            SetPadMask(0);
            return;
        }

        if (_padPopup is null) BuildTouchHud();
        var scale = new ScaleTransform(UiScale, UiScale);
        ShapeHudActions();
        foreach (Popup popup in new[] { _padPopup!, _actionPopup! })
        {
            var child = (FrameworkElement)popup.Child;
            child.LayoutTransform = scale;
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Size size = child.DesiredSize;
            double x = popup == _padPopup ? 10 : OpenGlViewport.ActualWidth - size.Width - 10;
            // First person draws the hotbar along the bottom edge.
            double lift = _isInteractive && !_interactiveMenuOpen ? 90 : 10;
            PlacePopup(popup, x, OpenGlViewport.ActualHeight - size.Height - lift);
        }
        // A narrow viewport drops the actions, then the pad, instead of stacking them.
        var pad = (FrameworkElement)_padPopup!.Child;
        var actions = (FrameworkElement)_actionPopup!.Child;
        bool padFits = pad.DesiredSize.Width + 20 <= OpenGlViewport.ActualWidth && pad.DesiredSize.Height + 10 <= OpenGlViewport.ActualHeight;
        bool actionsFit = actions.DesiredSize.Height + 10 <= OpenGlViewport.ActualHeight &&
            (padFits ? pad.DesiredSize.Width : 0) + actions.DesiredSize.Width + 30 <= OpenGlViewport.ActualWidth;
        if (!padFits) { _padPopup.IsOpen = false; SetPadMask(0); }
        if (!actionsFit) _actionPopup.IsOpen = false;
        UpdateTouchHudModeButton();
        SetPadMask(_padMask); // walking and flying drive a held pad differently
    }

    /// <summary>Three rows of actions; two narrower ones when the view is too low for three.</summary>
    private void ShapeHudActions()
    {
        double lift = _isInteractive && !_interactiveMenuOpen ? 90 : 10;
        const double threeRows = 3 * (64 + 6); // button height and margin
        bool low = threeRows * UiScale + lift > OpenGlViewport.ActualHeight;
        var actions = (WrapPanel)_actionPopup!.Child;
        foreach (Button button in actions.Children)
            button.Width = low ? 112 : button == _hudModeButton ? 264 : 129;
        actions.Width = low ? 354 : 270;
    }

    private void UpdateTouchHudModeButton()
    {
        if (_hudModeButton is null) return;
        _hudModeButton.Content = _tapBreaks ? "Break" : "Place";
        Ui.SetIcon(_hudModeButton, _tapBreaks ? "\uE738" : "\uE710");
        Ui.SetSelected(_hudModeButton, true);
    }

    private Button HudButton(string icon, string? label, double width, Action? click = null)
    {
        var button = new Button
        {
            Content = label,
            Width = width,
            Height = 64,
            Focusable = false,
            Background = new SolidColorBrush(Color.FromArgb(215, 37, 45, 59))
        };
        Ui.SetIcon(button, icon);
        if (click is not null) button.Click += (_, _) => click();
        return button;
    }

    private void BuildTouchHud()
    {
        var pad = new UniformGrid { Columns = 3, Rows = 2 };
        // Bits: forward, left, back, right, up, down.
        foreach ((string icon, int bit) in new[]
                 { ("\uE70E", 16), ("\uE74A", 1), ("\uE70D", 32), ("\uE76B", 2), ("\uE74B", 4), ("\uE76C", 8) })
        {
            Button key = HudButton(icon, null, 68);
            void Press() { NoteTouch(); SetPadMask(_padMask | bit); }
            void Release() => SetPadMask(_padMask & ~bit);
            key.PreviewMouseLeftButtonDown += (_, _) => Press();
            key.PreviewMouseLeftButtonUp += (_, _) => Release();
            key.LostMouseCapture += (_, _) => Release();
            // A second finger is not turned into a mouse, so touch needs its own events.
            key.TouchDown += (_, e) => { key.CaptureTouch(e.TouchDevice); Press(); e.Handled = true; };
            key.TouchUp += (_, e) => { key.ReleaseTouchCapture(e.TouchDevice); Release(); e.Handled = true; };
            key.LostTouchCapture += (_, _) => Release();
            pad.Children.Add(key);
        }

        var actions = new WrapPanel { Width = 270 };
        _hudModeButton = HudButton("\uE710", "Place", 264, () =>
        {
            _tapBreaks = !_tapBreaks;
            UpdateModeButtons();
        });
        actions.Children.Add(_hudModeButton);
        actions.Children.Add(HudButton("\uE7AD", "Rotate", 129, RotatePlacement));
        actions.Children.Add(HudButton("\uE8CB", "Flip", 129, FlipPlacement));
        actions.Children.Add(HudButton("\uE7A7", "Undo", 129, Undo));
        actions.Children.Add(HudButton("\uE700", "Menu", 129, () =>
        {
            if (_isInteractive && !_interactiveMenuOpen) OpenInteractiveMenu();
            else if (_isInteractive) CloseInteractiveMenu();
            else TogglePanel(menu: true);
        }));

        _padPopup = CreateOverlayPopup(OpenGlViewport);
        _padPopup.Child = pad;
        _actionPopup = CreateOverlayPopup(OpenGlViewport);
        _actionPopup.Child = actions;
        _padPopup.PreviewTouchDown += (_, _) => NoteTouch();
    }

    private void SetPadMask(int mask)
    {
        _padMask = mask;
        PlayerSimulationService.VirtualKeys = mask;
        if (mask == 0 || _isInteractive)
        {
            _padTimer?.Stop();
            return;
        }
        if (_padTimer is null)
        {
            _padTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
            _padTimer.Tick += (_, _) => MoveFocusFromPad();
        }
        if (_padTimer.IsEnabled) return;
        _padTick = Environment.TickCount64;
        _padTimer.Start();
    }

    /// <summary>In spectate the pad slides the orbit target over the ground.</summary>
    private void MoveFocusFromPad()
    {
        if (_isInteractive) return; // walking reads the pad as movement keys
        long now = Environment.TickCount64;
        double step = Math.Max(6, _distance * 0.8) * Math.Min(100, now - _padTick) / 1000.0;
        _padTick = now;
        var forward = new Vector3D(-Math.Sin(_yaw), 0, -Math.Cos(_yaw));
        var right = new Vector3D(Math.Cos(_yaw), 0, -Math.Sin(_yaw));
        var move = new Vector3D();
        if ((_padMask & 1) != 0) move += forward;
        if ((_padMask & 4) != 0) move -= forward;
        if ((_padMask & 2) != 0) move -= right;
        if ((_padMask & 8) != 0) move += right;
        if ((_padMask & 16) != 0) move.Y += 1;
        if ((_padMask & 32) != 0) move.Y -= 1;
        _focus += move * step;
        ScheduleOrbitCameraUpdate();
    }
}

namespace VoxelForge.Native;

[RegressionSuite]
internal static class ShellDiagnostics
{
    public static void RunAll()
    {
        TapAndLongPress();
        DragLooks();
        TwoFingers();
        Panels();
    }

    private static void TapAndLongPress()
    {
        var g = new TouchGestures();
        g.Down(1, 100, 100, 0);
        Require(g.Move(1, 105, 104, 20).Kind == TouchGestureKind.None, "jitter inside the slop");
        Require(g.Up(1, 105, 104, 120).Kind == TouchGestureKind.Tap && !g.Active, "quick touch is a tap");

        g.Down(2, 50, 60, 1000);
        Require(g.Tick(1400).Kind == TouchGestureKind.None, "too early to hold");
        TouchGesture held = g.Tick(1500);
        Require(held.Kind == TouchGestureKind.LongPress && held.X == 50 && held.Y == 60, "holding breaks");
        Require(g.Tick(1600).Kind == TouchGestureKind.None, "only once");
        Require(g.Move(2, 200, 200, 1700).Kind == TouchGestureKind.None, "no look after a long press");
        Require(g.Up(2, 200, 200, 1800).Kind == TouchGestureKind.None, "no tap after a long press");

        g.Down(3, 0, 0, 2000);
        g.Cancel(3);
        Require(!g.Active && g.Tick(9000).Kind == TouchGestureKind.None, "cancel acts on nothing");
    }

    private static void DragLooks()
    {
        var g = new TouchGestures();
        g.Down(1, 100, 100, 0);
        TouchGesture first = g.Move(1, 130, 90, 10);
        Require(first.Kind == TouchGestureKind.Look && first.DX == 30 && first.DY == -10, "first drag keeps the slop movement");
        TouchGesture next = g.Move(1, 135, 95, 20);
        Require(next.DX == 5 && next.DY == 5, "later drags are deltas");
        Require(g.Tick(5000).Kind == TouchGestureKind.None, "a drag never long presses");
        Require(g.Up(1, 135, 95, 30).Kind == TouchGestureKind.None, "a drag never taps");
    }

    private static void TwoFingers()
    {
        var g = new TouchGestures();
        g.Down(1, 100, 100, 0);
        g.Down(2, 200, 100, 5);
        g.Down(3, 300, 100, 6);
        TouchGesture pinch = g.Move(2, 300, 100, 10);
        Require(pinch.Kind == TouchGestureKind.PanZoom && Math.Abs(pinch.Zoom - 2) < 1e-9, "fingers apart zoom in");
        Require(pinch.DX == 50 && pinch.DY == 0, "the middle moves half as far");
        TouchGesture pan = g.Move(1, 100, 130, 20);
        Require(pan.DY == 15, "both fingers pan");
        Require(g.Up(1, 100, 130, 30).Kind == TouchGestureKind.None, "lifting one is not a tap");
        Require(g.Move(2, 320, 100, 40).Kind == TouchGestureKind.None, "the other finger does nothing more");
        Require(g.Up(2, 320, 100, 50).Kind == TouchGestureKind.None && !g.Active, "all lifted");
        g.Down(4, 1, 1, 100);
        Require(g.Up(4, 1, 1, 150).Kind == TouchGestureKind.Tap, "ready again");
    }

    private static void Panels()
    {
        Require(ShellRules.UiScale("", touchDigitizer: true) == 1.15 && ShellRules.UiScale("", false) == 1.0 &&
                ShellRules.UiScale("XL", false) == 1.3 && ShellRules.NormalizeUiSize("huge") == "", "UI size");
        Require(!ShellRules.IsNarrow(1280, 1.15) && ShellRules.IsNarrow(1280, 1.3) && ShellRules.IsNarrow(1099, 1), "narrow");

        PanelState state = ShellRules.WideDefault;
        Require(!state.Menu && state.Blocks, "right open by default");
        Require(ShellRules.Toggle(state, menu: true, narrow: false) == new PanelState(true, true), "both when wide");
        state = ShellRules.Resize(state, wasNarrow: false, narrow: true);
        Require(state == default, "both close when narrow");
        state = ShellRules.Toggle(state, menu: true, narrow: true);
        state = ShellRules.Toggle(state, menu: false, narrow: true);
        Require(state == new PanelState(false, true), "one at a time when narrow");
        Require(ShellRules.Toggle(state, menu: false, narrow: true) == default, "toggle closes");
        Require(ShellRules.Resize(state, wasNarrow: true, narrow: true) == state, "no change without crossing");
        Require(ShellRules.Resize(default, wasNarrow: true, narrow: false) == ShellRules.WideDefault, "wide again");
    }

    private static void Require(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException($"Shell: {what}");
    }
}

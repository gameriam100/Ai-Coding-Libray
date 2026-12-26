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
        ToolDrag();
        ClickRules();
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
        Require(ShellRules.Toggle(state, menu: true, single: false) == new PanelState(true, true), "both when wide");
        state = ShellRules.Resize(state, wasNarrow: false, narrow: true);
        Require(state == default, "both close when narrow");
        state = ShellRules.Toggle(state, menu: true, single: true);
        state = ShellRules.Toggle(state, menu: false, single: true);
        Require(state == new PanelState(false, true), "one at a time when narrow");
        Require(ShellRules.Toggle(state, menu: false, single: true) == default, "toggle closes");
        Require(ShellRules.Resize(state, wasNarrow: true, narrow: true) == state, "no change without crossing");
        Require(ShellRules.Resize(default, wasNarrow: true, narrow: false) == ShellRules.WideDefault, "wide again");
    }

    private static void BothPanels()
    {
        var both = new PanelState(true, true);
        foreach (double width in new[] { 1280.0, 1366, 1536, 1920 })
        foreach (string size in new[] { "S", "M", "L", "XL" })
        {
            double scale = ShellRules.UiScale(size, false);
            string at = $"{width} {size}";
            Require(!ShellRules.OneAtATime(width, scale), $"both panels fit at {at}");
            Require(ShellRules.Toggle(new PanelState(false, true), menu: true,
                ShellRules.OneAtATime(width, scale)) == both, $"the menu opens beside the blocks at {at}");
            (double menu, double blocks) = ShellRules.PanelWidths(width, scale, both);
            Require(menu is >= 300 and <= 400 && blocks is >= 300 and <= 440, $"panel widths at {at}");
            Require(width - (menu + blocks) * scale >= ShellRules.SmallestView(scale) - 0.001, $"view left at {at}");
            bool full = width - 840 * scale >= ShellRules.SmallestView(scale);
            Require(full == (menu == 400 && blocks == 440), $"narrower only when needed at {at}");
        }

        Require(ShellRules.PanelWidths(1280, 1.3, both) == (358, 382), "1280 XL gives up some width of both");
        Require(ShellRules.OneAtATime(800, 1.3) && !ShellRules.OneAtATime(800, 0.85), "a small window keeps one");
        Require(ShellRules.PanelWidths(800, 1.3, new PanelState(false, true)).Blocks == (800 - ShellRules.SmallestView(1.3)) / 1.3,
            "a single panel narrows for the view");
        Require(ShellRules.PanelWidths(400, 1.3, new PanelState(true, false)).Menu == 300, "never under 300");

        // The pad (with 10 px on each side) fits beside whatever panels are open.
        foreach (double width in new[] { 800.0, 1024, 1080, 1280 })
        foreach (string size in new[] { "S", "M", "L", "XL" })
        {
            double scale = ShellRules.UiScale(size, false);
            PanelState open = ShellRules.OneAtATime(width, scale) ? new PanelState(false, true) : both;
            (double menu, double blocks) = ShellRules.PanelWidths(width, scale, open);
            double view = width - ((open.Menu ? menu : 0) + blocks) * scale;
            Require(view >= ShellRules.PadWidth * scale + 24, $"pad fits at {width} {size}, view {view}");
        }
        Require(!ShellRules.OneAtATime(1024, 1.0), "both panels at 1024 M");
    }

    private static void ToolDrag()
    {
        var g = new TouchGestures();
        g.Down(1, 100, 100, 0, draggable: true);
        Require(g.Move(1, 104, 104, 5).Kind == TouchGestureKind.None, "jitter does not start a drag");
        TouchGesture start = g.Move(1, 130, 100, 10);
        Require(start.Kind == TouchGestureKind.DragStart && start.X - start.DX == 100, "drag starts where the finger landed");
        Require(g.Move(1, 150, 100, 20).Kind == TouchGestureKind.DragMove, "drag moves the tool, not the camera");
        Require(g.Up(1, 150, 100, 30).Kind == TouchGestureKind.DragEnd, "drag ends");

        g.Down(1, 0, 0, 100, draggable: true);
        g.Move(1, 40, 0, 110);
        Require(g.Down(2, 90, 0, 120).Kind == TouchGestureKind.DragEnd, "a second finger ends the drag");
        Require(g.Move(1, 50, 0, 130).Kind == TouchGestureKind.PanZoom, "then pans");
        g.Reset();

        g.Down(1, 0, 0, 200, draggable: true);
        g.Move(1, 40, 0, 210);
        Require(g.Cancel(1).Kind == TouchGestureKind.DragEnd, "a taken finger ends the drag");
        g.Down(1, 0, 0, 300, draggable: true);
        g.Move(1, 40, 0, 310);
        Require(g.Reset().Kind == TouchGestureKind.DragEnd && !g.Active, "losing the window ends the drag");

        // A release that never arrives must not turn the next tap into a two-finger pan.
        g.Down(7, 0, 0, 400);
        g.Reset();
        g.Down(8, 5, 5, 500);
        Require(g.Up(8, 5, 5, 550).Kind == TouchGestureKind.Tap, "tap after a lost release");
    }

    private static void ClickRules()
    {
        Require(!TouchGestures.Breaks(longPress: false, breakMode: true, placingCorners: true), "break mode still sets corners");
        Require(TouchGestures.Breaks(false, true, false) && TouchGestures.Breaks(true, false, true) &&
                !TouchGestures.Breaks(false, false, false), "tap and hold");

        BothPanels();
        Require(ShellRules.VisiblePage("attributes", menuOpen: false) == "menu" &&
                ShellRules.VisiblePage("attributes", true) == "attributes" &&
                ShellRules.VisiblePage("worlds", false) == "worlds", "no armed page behind a closed menu");

        Require(BuildViewModeRules.Reach(BuildViewMode.Spectate, false, 6, 160) == 160 &&
                BuildViewModeRules.Reach(BuildViewMode.FirstPerson, false, 6, 160) == 6 &&
                BuildViewModeRules.Reach(BuildViewMode.FirstPerson, true, 6, 160) == 160, "reach");
        Require(BuildViewModeRules.ShouldEnterFirstPersonFromViewportClick(false, BuildViewMode.Spectate, false, true) &&
                !BuildViewModeRules.ShouldEnterFirstPersonFromViewportClick(false, BuildViewMode.Spectate, false, true, placing: true),
            "a placing click is not spent on walking");
    }

    private static void Require(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException($"Shell: {what}");
    }
}

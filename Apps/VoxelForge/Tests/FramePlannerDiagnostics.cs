namespace VoxelForge.Native;

[RegressionSuite]
internal static class FramePlannerDiagnostics
{
    public static void RunAll()
    {
        IdleDrawsNothing();
        MotionRestoresFullResolution();
        SkyAndStallsAreThrottled();
        AutoScaleDropsOnlyWhenNeeded();
        PassingTimeAndFpsReading();
        StreamsAreBusyAndQuietFramesFull();
        GpuLimitSpacesFrames();
        DistanceShrinksOnlyWhenNeededAndComesBack();
        ACpuCutDoesNotHoldResolution();
        FenceWaitSaysWhetherItPassed();
        Require(UploadTimeBudget.MayStartAnother(0, 50, 2), "The first upload must always run.");
        Require(UploadTimeBudget.MayStartAnother(1, 1.9, 2), "Uploads under the cap must continue.");
        Require(!UploadTimeBudget.MayStartAnother(1, 2.0, 2), "Uploads at the cap must stop.");
    }

    private static void IdleDrawsNothing()
    {
        var planner = new FramePlanner();
        Require(planner.Plan(new FrameDemand(SnapshotChanged: true), 0).Draw, "A new snapshot must draw.");
        planner.Drawn(0, reduced: false, gpuMadeNoProgress: false);
        for (long t = 1; t < 5000; t += 7)
        {
            FramePlan plan = planner.Plan(default, t);
            Require(!plan.Draw && plan.WaitMilliseconds is > 0 and <= 100, "An idle editor must only wait.");
        }
        Require(planner.Plan(new FrameDemand(Invalidated: true), 6000).Draw, "New content must draw.");
        Require(planner.Plan(new FrameDemand(GpuWork: true), 6000).Draw, "Pending uploads must draw.");
        Require(planner.Plan(new FrameDemand(Particles: true), 6000).Draw, "Live particles must draw.");
        Require(planner.Plan(new FrameDemand(Initializing: true), 6000).Draw, "Initialization must draw.");
        Require(planner.Plan(new FrameDemand(Continuous: true), 6000).Draw, "Benchmarks must draw continuously.");
    }

    private static void MotionRestoresFullResolution()
    {
        var planner = new FramePlanner();
        FramePlan moving = planner.Plan(new FrameDemand(SnapshotChanged: true, CameraChanged: true), 1000);
        Require(moving.Draw && moving.InMotion, "A camera change is motion.");
        planner.Drawn(1000, reduced: true, gpuMadeNoProgress: false);
        FramePlan hold = planner.Plan(default, 1100);
        Require(!hold.Draw && hold.InMotion && hold.WaitMilliseconds == 80, "The restore frame waits out the motion hold.");
        FramePlan restore = planner.Plan(default, 1180);
        Require(restore.Draw && !restore.InMotion, "A full frame is due after motion stops.");
        planner.Drawn(1180, reduced: false, gpuMadeNoProgress: false);
        Require(!planner.Plan(default, 1200).Draw, "Only one restore frame is needed.");
    }

    private static void SkyAndStallsAreThrottled()
    {
        Require(FramePlanner.SkyFramesPerSecond(0) == 0 && FramePlanner.SkyFramesPerSecond(1) == 15 &&
            FramePlanner.SkyFramesPerSecond(20) == 30, "Sky rates must be 0, 15 and 30.");
        Require(Count(new FrameDemand(SkySpeed: 1), stalled: false) is >= 14 and <= 16, "Sky-only animation is capped at 15 fps.");
        Require(Count(new FrameDemand(SkySpeed: 5), stalled: false) is >= 28 and <= 31, "Fast time is capped at 30 fps.");
        Require(Count(new FrameDemand(GpuWork: true), stalled: true) is >= 9 and <= 10, "Refused uploads retry slowly.");

        static int Count(FrameDemand demand, bool stalled)
        {
            var planner = new FramePlanner();
            planner.Drawn(0, false, stalled);
            int frames = 0;
            for (long t = 1; t <= 1000; t++)
                if (planner.Plan(demand, t).Draw) { frames++; planner.Drawn(t, false, stalled); }
            return frames;
        }
    }

    private static void AutoScaleDropsOnlyWhenNeeded()
    {
        var controller = new ResolutionController();
        Require(controller.Scale(0, 1f, 0.5f, FrameKind.Quiet, false) == 1f &&
            controller.Scale(0, 1f, 0.5f, FrameKind.Busy, true) == 1f, "Auto starts at full resolution.");
        Require(controller.Scale(50, 1f, 0.35f, FrameKind.Busy, true) == 0.5f &&
            controller.Scale(50, 1f, 0.35f, FrameKind.Busy, false) == 1f, "A fixed motion scale applies only while moving.");
        Require(controller.Scale(100, 0.75f, 0.35f, FrameKind.Busy, true) == 0.75f, "Motion never exceeds the static scale.");

        double target = ResolutionController.TargetGpuMilliseconds(60);
        Require(Math.Abs(target - 12.5) < 1e-9 && ResolutionController.TargetGpuMilliseconds(0) == target &&
            Math.Abs(ResolutionController.TargetGpuMilliseconds(30) - 25) < 1e-9, "GPU targets follow the frame cap.");
        Require(Math.Abs(ResolutionController.TargetGpuMilliseconds(60, 60) - 10) < 1e-9 &&
            ResolutionController.TargetGpuMilliseconds(60, 90) == target, "The GPU limit tightens the target only below the headroom.");
        Feed(100, 5);
        Require(Scale() == 1f, "Cheap frames keep full resolution.");
        Feed(2, 40);
        Require(Scale() == 1f, "A short spike is ignored.");
        Feed(1, 5);
        Feed(3, 40);
        Require(Scale() == 0.85f, "Sustained slow frames drop one step.");
        for (int i = 0; i < 20; i++) controller.Observe(40, 1f, target, 1f, 0.5f);
        Require(Scale() == 0.85f, "Late results of an older scale must not drop further.");
        Feed(200, 40);
        Require(Scale() == 0.5f, "The floor bounds the drop.");
        Feed(200, 12);
        Require(Scale() == 0.5f, "Near-target frames do not oscillate upward.");
        Require(controller.Scale(0, 1f, 0.5f, FrameKind.Busy, false) == 0.5f,
            "Frames that keep coming stay reduced while standing still.");
        Require(controller.Scale(0, 1f, 0.5f, FrameKind.Quiet, false) == 1f, "The quiet frame is drawn in full.");
        Feed(300, 1);
        Require(Scale() == 1f, "Fast frames recover full resolution.");

        var low = new ResolutionController();
        for (int i = 0; i < 3; i++) low.Observe(40, 0.75f, target, 0.75f, 0.35f);
        Require(low.Current(0.75f, 0.35f) == 0.6f, "A drop must lower a reduced static scale at once.");

        // Fits at 0.85 but never at full: after the first failed rise it waits longer.
        var pumping = new ResolutionController();
        int rises = 0;
        float last = 1f;
        for (int i = 0; i < 2000; i++)
        {
            float scale = pumping.Current(1f, 0.35f);
            pumping.Observe(scale > 0.9f ? 40 : 5, scale, target, 1f, 0.35f);
            if (pumping.Current(1f, 0.35f) > last) rises++;
            last = pumping.Current(1f, 0.35f);
        }
        Require(rises is > 0 and <= 12, $"A rise that fails is retried ever more rarely, not {rises} times.");

        float Scale() => controller.Scale(0, 1f, 0.5f, FrameKind.Busy, true);
        void Feed(int samples, double milliseconds)
        {
            for (int i = 0; i < samples; i++)
                controller.Observe(milliseconds, controller.Current(1f, 0.5f), target, 1f, 0.5f);
        }
    }

    private static void StreamsAreBusyAndQuietFramesFull()
    {
        var planner = new FramePlanner();
        Require(Frame(new FrameDemand(Invalidated: true), 1000).Kind == FrameKind.Quiet,
            "A single change after quiet is drawn in full.");
        Require(Frame(new FrameDemand(Invalidated: true), 1030).Kind == FrameKind.Busy, "A second one starts a stream.");
        Frame(default, 1031, reduced: true);
        Require(Frame(new FrameDemand(Invalidated: true), 1300).Kind == FrameKind.Busy,
            "Gaps shorter than the hold stay in the stream.");
        Require(!planner.Plan(default, 1310).Draw && !planner.Plan(default, 1690).Draw,
            "The full frame waits for the stream to end.");
        FramePlan restore = planner.Plan(default, 1700);
        Require(restore.Draw && restore.Kind == FrameKind.Quiet, "One full frame once it is quiet.");
        planner.Drawn(1700, reduced: false, gpuMadeNoProgress: false);
        Require(!planner.Plan(default, 1800).Draw, "Only one.");

        // A frame that took a second: the work waiting behind it is the same stream.
        Require(Frame(new FrameDemand(GpuWork: true), 5000).Kind == FrameKind.Quiet, "Loading starts.");
        Require(Frame(new FrameDemand(GpuWork: true), 6000).Kind == FrameKind.Busy,
            "A slow machine that always finds work is in a stream.");

        var sky = new FramePlanner();
        FramePlan drift = sky.Plan(new FrameDemand(SkySpeed: 1), 100);
        Require(drift.Draw && drift.Kind == FrameKind.Sky, "Sky alone is its own kind.");
        sky.Drawn(100, reduced: true, gpuMadeNoProgress: false);
        Require(!sky.Plan(new FrameDemand(SkySpeed: 1), 120).Draw, "A reduced sky frame is not redrawn at once.");
        Require(sky.Plan(new FrameDemand(SkySpeed: 1, Particles: true), 130).Kind == FrameKind.Quiet, "First particle frame.");
        Require(sky.Plan(new FrameDemand(SkySpeed: 1), 300).Kind == FrameKind.Busy,
            "Sky frames inside a stream must not flip the resolution back and forth.");

        FramePlan Frame(FrameDemand demand, long at, bool reduced = false)
        {
            FramePlan plan = planner.Plan(demand, at);
            if (plan.Draw) planner.Drawn(at, reduced || plan.Kind == FrameKind.Busy, false);
            return plan;
        }
    }

    private static void GpuLimitSpacesFrames()
    {
        Require(GpuBudget.MinimumFrameTicks(12, 60, 1000) == 20, "A 12 ms frame at 60 % keeps the next one 20 ms away.");
        Require(GpuBudget.MinimumFrameTicks(10, 60, 10_000) == 167, "The wait rounds up, never down.");
        Require(GpuBudget.MinimumFrameTicks(12, 0, 1000) == 0 && GpuBudget.MinimumFrameTicks(-1, 60, 1000) == 0 &&
            GpuBudget.MinimumFrameTicks(double.NaN, 60, 1000) == 0, "No limit or no measurement: no wait.");
        Require(GpuBudget.MinimumFrameTicks(9000, 60, 1000) < 2000, "One stall cannot freeze the view for long.");
        Require(GpuBudget.Share(60) == 0.6 && GpuBudget.Share(0) == 0.75 && GpuBudget.Share(100) == 0.75, "Shares.");
    }

    private static void DistanceShrinksOnlyWhenNeededAndComesBack()
    {
        Require(DrawDistanceController.Load(8, 200, 60, resolutionAtFloor: false) < 1,
            "A slow GPU is first answered with resolution.");
        Require(DrawDistanceController.Load(8, 25, 60, resolutionAtFloor: true) > 1 &&
            DrawDistanceController.Load(8, 25, 0, resolutionAtFloor: true) < 1 &&
            DrawDistanceController.Load(50, 1, 0, resolutionAtFloor: false) > 1,
            "Under 25 fps on the limited GPU or the CPU is overload.");

        var distance = new DrawDistanceController();
        long now = 0;
        Require(distance.Cap(192, 48) == 192, "Nothing is cut at first.");
        for (int i = 0; i < 5; i++) distance.Observe(2, distance.Step, true, now += 200);
        Require(distance.Step == 0, "A few slow frames are not enough.");
        distance.Observe(0.5, distance.Step, true, now += 200);
        for (int i = 0; i < 40; i++) distance.Observe(2, 0, true, now += 100);
        Require(distance.Step == 1, "Late results of the old distance must not cut twice.");
        Require(Math.Abs(distance.Cap(192, 48) - 153.6) < 1e-9, "One step shorter.");
        for (int i = 0; i < 200; i++) distance.Observe(3, distance.Step, distance.Cap(192, 48) > 48.5, now += 100);
        Require(distance.Cap(192, 48) == 48, "Never below the camera's chunk and one ring.");
        int deepest = distance.Step;
        for (int i = 0; i < 100; i++) distance.Observe(0.9, distance.Step, false, now += 100);
        Require(distance.Step == deepest, "No room, no growth.");
        for (int i = 0; i < 15; i++) distance.Observe(0.1, distance.Step, false, now += 100);
        Require(distance.Step == deepest, "Growth needs a calm stretch, not a moment.");
        for (int i = 0; i < 10; i++) distance.Observe(0.1, distance.Step, false, now += 100);
        Require(distance.Step == deepest - 1, "Then one step at a time.");
        for (int i = 0; i < 600; i++) distance.Observe(0.1, distance.Step, true, now += 100);
        Require(distance.Step == 0 && distance.Cap(192, 48) == 192, "Full distance returns.");
    }

    // The host's rule: a cut distance comes back before resolution does.
    private static void ACpuCutDoesNotHoldResolution()
    {
        var resolution = new ResolutionController();
        var distance = new DrawDistanceController();
        long now = 0;
        void Frame(double cpu, double gpuAtFull)
        {
            float scale = resolution.Current(1f, 0.6f);
            double gpu = gpuAtFull * scale * scale;
            if (!distance.ComesBackFirst(cpu) || gpu > 10) resolution.Observe(gpu, scale, 10, 1f, 0.6f);
            distance.Observe(DrawDistanceController.Load(cpu, gpu, 0, scale <= 0.601f), distance.Step, true, now += 50);
        }
        for (int i = 0; i < 60; i++) Frame(45, 90);
        Require(resolution.Current(1f, 0.6f) < 0.7f && distance.Step > 0, "Both are cut.");
        for (int i = 0; i < 2400; i++) Frame(30, 4);
        Require(distance.Step > 0, "The processor keeps the distance cut.");
        Require(resolution.Current(1f, 0.6f) == 1f, "The idle GPU draws sharp again.");
        Require(distance.ComesBackFirst(8), "With a free processor the distance is first.");
    }

    private static void FenceWaitSaysWhetherItPassed()
    {
        int polls = 0, pauses = 0;
        Require(FenceWait.Until(() => ++polls < 3 ? null : true, () => false, () => pauses++) && pauses == 2, "Passed.");
        Require(!FenceWait.Until(() => null, () => ++pauses > 6, () => { }), "Given up: not passed.");
        Require(!FenceWait.Until(() => false, () => false, () => { }), "A failed wait did not pass.");
    }

    private static void PassingTimeAndFpsReading()
    {
        Require(FramePlanner.VisibleSkySpeed(false, true, 5) == 5, "Block light follows the clock with the sky off.");
        Require(FramePlanner.VisibleSkySpeed(true, false, 5) == 5, "The sky follows the clock.");
        Require(FramePlanner.VisibleSkySpeed(false, false, 5) == 0, "Nothing drawn shows passing time.");

        // Every frame followed a short wait (no interval), yet frames keep coming.
        Require(FpsReading.Shown(120, 0.008, 0) == 120, "Short waits are not idle.");
        Require(FpsReading.Shown(0, 0.02, 10) == 100, "Before the first window the interval counts.");
        Require(FpsReading.Shown(15, 0.066, 0) == 15, "A drifting sky reads its rate.");
        Require(FpsReading.Shown(120, 1.2, 8) == 0, "No frame for a second is idle.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

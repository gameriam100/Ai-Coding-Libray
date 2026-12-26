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
        Require(UploadTimeBudget.MayStartAnother(0, 50, 2), "The first upload must always run.");
        Require(UploadTimeBudget.MayStartAnother(1, 1.9, 2), "Uploads under the cap must continue.");
        Require(!UploadTimeBudget.MayStartAnother(1, 2.0, 2), "Uploads at the cap must stop.");
    }

    private static void IdleDrawsNothing()
    {
        var planner = new FramePlanner();
        Require(planner.Plan(new FrameDemand(SnapshotChanged: true), 0).Draw, "A new snapshot must draw.");
        planner.Drawn(0, reducedScale: false, gpuMadeNoProgress: false);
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
        planner.Drawn(1000, reducedScale: true, gpuMadeNoProgress: false);
        FramePlan hold = planner.Plan(default, 1100);
        Require(!hold.Draw && hold.InMotion && hold.WaitMilliseconds == 80, "The restore frame waits out the motion hold.");
        FramePlan restore = planner.Plan(default, 1180);
        Require(restore.Draw && !restore.InMotion, "A full frame is due after motion stops.");
        planner.Drawn(1180, reducedScale: false, gpuMadeNoProgress: false);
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
        var controller = new MotionResolutionController();
        Require(controller.Scale(0, 1f, 0.5f, false) == 1f && controller.Scale(0, 1f, 0.5f, true) == 1f,
            "Auto starts at full resolution.");
        Require(controller.Scale(50, 1f, 0.35f, true) == 0.5f && controller.Scale(50, 1f, 0.35f, false) == 1f,
            "A fixed motion scale applies only while moving.");
        Require(controller.Scale(100, 0.75f, 0.35f, true) == 0.75f, "Motion never exceeds the static scale.");

        double target = MotionResolutionController.TargetGpuMilliseconds(60);
        Require(Math.Abs(target - 12.5) < 1e-9 && MotionResolutionController.TargetGpuMilliseconds(0) == target &&
            Math.Abs(MotionResolutionController.TargetGpuMilliseconds(30) - 25) < 1e-9, "GPU targets follow the frame cap.");
        Feed(100, 5);
        Require(controller.Scale(0, 1f, 0.5f, true) == 1f, "Cheap frames keep full resolution.");
        Feed(2, 40);
        Require(controller.Scale(0, 1f, 0.5f, true) == 1f, "A short spike is ignored.");
        Feed(1, 5);
        Feed(3, 40);
        Require(controller.Scale(0, 1f, 0.5f, true) == 0.85f, "Sustained slow frames drop one step.");
        Feed(200, 40);
        Require(controller.Scale(0, 1f, 0.5f, true) == 0.5f, "The floor bounds the drop.");
        Feed(200, 12);
        Require(controller.Scale(0, 1f, 0.5f, true) == 0.5f, "Near-target frames do not oscillate upward.");
        Feed(300, 1);
        Require(controller.Scale(0, 1f, 0.5f, true) == 1f, "Fast frames recover full resolution.");

        var low = new MotionResolutionController();
        for (int i = 0; i < 4; i++) low.Observe(40, target, 0.75f, 0.35f);
        Require(low.Scale(0, 0.75f, 0.35f, true) == 0.6f, "A drop must lower a reduced static scale at once.");

        void Feed(int samples, double milliseconds)
        {
            for (int i = 0; i < samples; i++) controller.Observe(milliseconds, target, 1f, 0.5f);
        }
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

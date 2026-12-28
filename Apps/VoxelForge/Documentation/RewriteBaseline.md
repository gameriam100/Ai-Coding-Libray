# VoxelForge Rewrite Baseline

Captured: 2026-12-28  
Source commit: `ae2adf739f62f5f0628780a343c3e17971f8a889` (`main`, version 1.7.1)  
Rewrite branch: `voxelForge-rewrite`  
Safety branch: `backup/voxelForge-before-rewrite-2026-12-28`

## Verified

- Windows CI run #2503 passed on the source commit.
- The standalone diagnostics command completed successfully: `dotnet run --project Apps/VoxelForge/Tests/RleStorage.Tests.csproj -c Release`.
- All 28 auto-discovered regression suites passed, along with the directly invoked storage, world, rendering, GPU-allocation, frame-pacing, input, and movement checks.
- The Windows x64 self-contained single-file publish completed and the executable artifact uploaded successfully.
- No source files were changed for this baseline review.

CI run: https://github.com/gameriam100/Ai-Coding-Libray/actions/runs/52227235392

## Existing measurements

The app already has a full render benchmark. It tests the current scene, sky, void, floor, grid, blocks/chunks, particles, editor overlays, and all passes together. It records CPU time, asynchronous GPU time where supported, average and p95 render-submission intervals, per-frame allocations, draw calls, uploaded bytes, and pass-specific CPU time.

Each render stage runs for about 0.95 seconds, with the first 0.25 seconds reserved for warm-up. That leaves roughly 0.70 seconds of measured samples per stage.

The CPU benchmark also compares mesh settings and solid, hollow, sparse, and dense block layouts. It includes synthetic edits, live placement and breaking of 144 blocks with chunk rebuilds, grid generation, RLE storage, and WPF tab/layout work.

The phase collector can measure simulation, camera updates, edits, chunk building and queue wait, grid preparation, chunk visibility, renderer work, WPF callbacks, dispatcher delay, particles, and autosave. Resource sampling runs once per second during an explicit benchmark and can collect Windows GPU-engine and GPU-memory counters.

One Windows CI storage test reported 20,000 mixed RLE storage operations in 328.39 ms with 80,140,280 bytes allocated. It used one iteration on a hosted runner, so this is only a test-run reference, not a reliable gameplay or user-PC performance baseline.

## Not measured yet

No interactive VoxelForge session was launched by CI. Therefore, there are no verified target-machine FPS, GPU frame-time, p95 frame-time, draw-call, or live memory measurements for the user's normal scene. The benchmark's FPS value is based on render-submission intervals, not monitor scan-out.

A real in-game baseline still needs the diagnostics report from the target Windows PC. Capture the report with the same world, camera position, render distance, resolution, FPS cap, and graphics settings for each repeat. Run the benchmark at least twice and retain the copied reports before changing renderer or world code.

## Existing build warnings

The successful CI run reported these warnings:

- Possible null dereferences in `Tests/MicroVoxelRegionStoreDiagnostics.cs` and `Tests/VolumeGenerationScaleDiagnostics.cs`.
- Windows Registry platform warnings from `Platform/Hardware/GraphicsHardware.cs` when that code is included in the standalone test project.
- An unused exception variable in `Features/Building/BlockOperations.cs`.
- An assigned-but-unused `_breakAccumulator` field in `UI/Windows/MainWindowState.cs`.

These warnings were not changed as part of the baseline review.

## Step 2 status

Source, benchmark coverage, test coverage, and Windows CI build status are documented and verified. The actual in-game performance baseline remains unverified until a benchmark report is captured on the target PC. Do not treat CI results or synthetic timings as substitutes for that report.

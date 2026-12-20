# VoxelForge Update Log

This file restores the historical release notes and continues them through version 1.5.106. It summarizes feature-level updates; individual source-control commits remain available in the Git history.

## Version 1.5.106

- Improved chunk streaming and reduced repeated work during visibility updates.
- Added packed chunk vertices and grouped GPU draw submissions.
- Moved world storage to run-length encoding (RLE) and improved vertical edits.
- Improved performance and memory diagnostics.
- Removed diagnostic baseline saving; reports are copied with **Copy diagnostics**.

## Versions 1.5.100–1.5.105

- Added graphics quality presets and adjustable memory budgets; separated FPS and VSync controls from presets.
- Reworked frame pacing around WPF composition timing, then simplified it to direct elapsed-time pacing and an FPS accumulator.
- Added live FPS and resource monitoring; corrected monitor lifecycle and diagnostics display.
- Improved chunk streaming, resident-region updates, shared GPU buffer growth, and recovery from GPU allocation pressure.
- Added packed/indexed chunk meshes, background vertex packing, shared GPU range allocation, and regression tests.
- Improved chunk visibility filtering and reduced per-frame culling and particle overhead.
- Added finite-range ray picking, empty-chunk skipping, signed-coordinate collision occupancy, and regression tests.
- Replaced hardware resource profiles with explicit memory-budget and graphics-preset controls.

## Versions 1.5.90–1.5.99

- Reworked the sky into a lightweight full-screen shader and removed costly cloud/star sampling paths.
- Improved sky lighting, sun/moon direction, horizon transitions, and optional open-void rendering.
- Added chunk-region visibility culling, safer resident-region cache handling, and chunk streaming priority controls.
- Improved placement preview raycasts and reduced unnecessary preview geometry rebuilds.
- Expanded diagnostics with compact reports, bounded frame samples, and dispatcher-priority measurements.
- Improved chunk upload scheduling and visibility behavior during movement.

## Versions 1.5.80–1.5.89

- Introduced indexed chunk meshes and standalone rendering regression tests.
- Packed voxel vertices and moved mesh conversion to worker threads.
- Added shared GPU buffers, allocation tracking, range reuse, and buffer-growth safety checks.
- Added chunk visibility candidate filtering, culling counters, and render-distance diagnostics.
- Reduced per-frame chunk and particle culling overhead while preserving safe chunk-edge margins.
- Optimized sky rendering with cached cloud noise and depth-tested sky passes; later replaced the expensive cloud path with a simpler full-screen shader.

## Versions 1.5.72–1.5.79

- Simplified chunk culling and shader fade behavior, then restored shader-based chunk edge fading.
- Added sparse RLE voxel storage, vertical spans, cached column metadata, and direct span writes.
- Connected RLE storage to the live world through a compatibility adapter.
- Added batched edits, compact undo/redo snapshots, bulk project loading, and atomic project saves.
- Added RLE storage integrity checks and standalone regression diagnostics.
- Improved block placement, microblock rendering, chunk fade transitions, and GPU upload pacing.
- Organized the source tree and replaced long-form documentation with shorter build instructions and priorities.

## Version 1.5.71

- Reduced audio latency, debounced settings writes, reused UI timers, flushed settings safely, and stopped timers on close.

## Version 1.5.70

- Restored mixed microblock chunk rendering and visibility in the streaming pipeline.

## Version 1.5.69

- Improved rendering stability through combined clears and adaptive chunk uploads.

## Version 1.5.68

- Automated three-run baseline capture and per-run diagnostic report saving.

## Version 1.5.67

- Added full-benchmark WPF callback statistics beside dispatcher queue delays for comparison.

## Version 1.5.66

- Recorded Run 05 and identified dispatcher delay for targeted follow-up.

## Version 1.5.65

- Added full-benchmark dispatcher queue-wait averages, maxima, and total sample counts.

## Version 1.5.64

- Raised dispatcher probe frequency to stabilize UI queue-wait measurements reliably.

## Version 1.5.63

- Replaced dispatcher timer with a bounded background queue-delay probe.

## Version 1.5.62

- Fixed compact report version label and clarified FPS interval readings.

## Version 1.5.61

- Moved dispatcher probe to input priority and recorded diagnostic baseline.

## Version 1.5.60

- Added compact ChatGPT report copying while retaining full saved baselines.

## Version 1.5.59

- Restored compact menu and replaced expensive clouds with solid sky.

## Step 1

- Added Windows CI build, EXE publish, and fixture validation.

## Version 1.5.58

- Added repeatable benchmark fixtures, feature regression checklist, and report saving.

## Version 1.5.57

- Confirmed native C#/.NET 10 WPF and OpenGL runtime; HTML remained reference-only.
- Documented the no-browser/no-JavaScript architecture boundary and aligned project assembly metadata.
- Replaced generic E-key sidebar toggle with explicit menu/gameplay transitions to preserve the first-person camera pose.

## Version 1.5.56

- Widened the menu, refined the rounded GUI, and fixed single-block placement cadence.

## Version 1.5.55

- Restored camera and selection behavior; added texture LOD and sky clouds.

## Version 1.5.54

- Staged graphics initialization, background audio, asynchronous chunk sorting, and incremental publishing.

## Version 1.5.53

- Fixed WPF frame pacing by coalescing and pacing invalidations before rendering.
- Made WPF composition the sole VSync clock and measured renderer submission intervals.
- Corrected skybox depth behavior, extended the camera far plane, and faded the grid before the render-distance edge.
- Migrated older settings to updated sky and sunlight defaults while preserving saved VSync preference.
- Skipped sunlight occupancy allocation when disabled and throttled HUD refresh to 4 Hz.
- Synchronized benchmark phase timestamps and composition-driven render sampling.

## Version 1.5.52

- Moved diagnostics to a minimal top-right HUD.
- Added isolated render and CPU benchmark suites with resource sample capture.
- Replaced the gradient fullscreen background with a fixed-origin cube skybox render pass.

## Version 1.5.51

- Modularized source into App, UI, Features, Core, Platform, and Diagnostics folders.
- Split MainWindow into feature partials and repaired startup imports.

## Version 1.5.50

- Expanded render testing, infinite workspace, native resolution, and heap controls.

## Version 1.5.49

- Added system/process CPU, GPU, RAM, I/O, memory, render-pass, chunk, camera, and audio telemetry.

## Version 1.5.48

- Added one-second CPU, GPU, memory, I/O, audio, and subsystem monitoring.

## Version 1.5.47

- Added an infinite render-distance-independent sky and coarsened grid cache regions.
- Simplified live diagnostics with optional worker/UI/GPU/memory details.
- Added render-pass toggles and a detailed clipboard report.

## Version 1.5.46

- Removed repeated hardware discovery and hid unnecessary hardware settings.

## Version 1.5.45

- Made diagnostics opt-in and restored missing edit feedback helpers and normals.

## Version 1.5.44

- Replaced sound playback, cached streaming, and corrected rendered-frame FPS counting.

## Version 1.5.43

- Added distance-based attenuation for world-positioned block placement and breaking sounds.

## Version 1.5.42

- Paced nearby chunk streaming, responsive audio queuing, and incremental undo.

## Version 1.5.41

- Added configurable three-dimensional chunk range across horizontal and vertical axes.

## Version 1.5.40

- Reduced idle framebuffer queries and paused detailed diagnostics outside profiling.

## Version 1.5.39

- Removed toggles; added camera and cursor intent for upward placement.

## Version 1.5.38

- Simplified settings labels; fixed grid anchor and clarified axis helpers.

## Version 1.5.37

- Stabilized orbit grid anchors and coalesced camera updates, preventing rebuilds.

## Version 1.5.36

- Added render-pass isolation controls and fixed duplicate AxisValue declaration errors.

## Version 1.5.35

- Added Shift lines, face locks, previews, vertical assistance, and conservative interpolation.

## Version 1.5.34

- Removed Drawing mode rate limits and reduced Vanilla stroke interpolation.

## Version 1.5.33

- Added context-thread GPU resource cleanup and bounded shutdown handling safely.

## Version 1.5.32

- Introduced render coordination, immutable frame snapshots, and context ownership checks.

## Version 1.5.31

- Reduced mesh allocations, cached chunk transforms, and budgeted GPU uploads.

## Version 1.5.30

- Adapted chunk worker concurrency to processor capacity and rendering pressure.

## Version 1.5.29

- Reduced GPU buffer stalls using orphaning before dynamic geometry uploads.

## Version 1.5.28

- Reduced dispatcher load by coalescing camera and background render notifications.

## Version 1.5.27

- Identified active OpenGL adapters and added safe capability fallbacks automatically.

## Version 1.5.26

- Added phase timings for simulation, rendering, GPU, and dispatcher delays.

## Version 1.5.25

- Made hardware detection always active with emergency-only temporary quality fallback.

## Version 1.5.24

- Added startup hardware detection and applied capability-based performance recommendations automatically.

## Version 1.5.23

- Expanded GPU detection, OpenGL capability checks, and CPU compatibility support.

## Version 1.5.22

- Improved raycast targeting, face assistance, ghost previews, and placement feedback.

## Version 1.5.21

- Separated input, player simulation, camera synchronization, and diagnostics into services.

## Version 1.5.20

- Batched autosave snapshots and retried safely when world data changed.

## Version 1.5.19

- Reduced meshing allocations and accelerated sunlight occupancy lookups during rebuilds.

## Version 1.5.18

- Added hierarchical region visibility checks before individual chunk culling begins.

## Version 1.5.17

- Added asynchronous GPU timers and separate CPU rendering diagnostics measurements.

## Version 1.5.16

- Skipped unnecessary empty-scene render passes and idle particle copying operations.

## Version 1.5.15

- Added adjustable internal rendering resolution while preserving full-resolution picking coordinates.

## Version 1.5.14

- Removed editor placement range limits and clarified blocked placement feedback.

## Version 1.5.13

- Restored missing OpenGL position buffer upload helper for successful compilation.

## Version 1.5.12

- Moved grid geometry preparation off the interactive rendering thread safely.

## Version 1.5.11

- Corrected monitor refresh detection and removed competing frame limiters safely.

## Version 1.5.10

- Fixed nullable snapshot access and stack allocation warnings in Release.

## Version 1.5.9

- Reduced camera snapshot allocations and reused rendering preparation buffers throughout.

## Version 1.5.8

- Replaced collision dictionary lookups with sparse chunk occupancy bitsets efficiently.

## Version 1.5.7

- Reduced audio preload contention and adapted player polling to activity.

## Version 1.5.6

- Intermediate native editor build preceded the staged performance optimization series.

## Version 1.5.5

- Established native editing, OpenGL rendering, world management, and project foundations.

# Automated diagnostic results

Click **Run Full Tests ×3** in the VoxelForge diagnostics HUD. The application runs the automated suite three consecutive times and writes one timestamped JSON report per completed run.

When running from a Git source checkout, reports are saved here:

`Apps/VoxelForge/Diagnostics/Results/`

When running a published build outside a detectable source checkout, reports are saved under:

`%LOCALAPPDATA%\VoxelForge\Diagnostics\Results\`

Commit the generated JSON files from the source-checkout Results folder after a test run. Keep the three reports together; compare medians rather than selecting the fastest run. Do not commit reports from different machines as if they were directly comparable.

## Automated coverage

- Render-only captures for current scene, sky, void, floor, grid, blocks/chunks, particles, editor overlays, and all passes.
- Grid CPU generation at each supported diagnostic detail.
- Deterministic chunk-mesh builds for solid, hollow-shell, sparse, and dense voxel topologies, plus current settings and optimization variants.
- Synthetic dictionary-based block place/break/replace throughput and allocation measurements.
- WPF tab switching, layout update timing, and visual-tree node count across all editor tabs.
- Existing live phase counters, including camera, simulation, editing, particles, chunk mesh/queue/visibility, grid preparation, WPF callback, and dispatcher wait.
- Process/system resource samples, GC, memory, GPU counters when supported, and audio callback diagnostics.

## Important limits

These tests do not inject physical mouse/keyboard input, open native file dialogs, access external resource packs, or verify audible output. Synthetic block edits measure data-structure operation cost, not the full interactive placement pipeline. The live edit/camera/particle/chunk phase counters are recorded when those workloads naturally occur; zero samples mean that workload was not exercised during that capture. GUI tests time programmatic tab changes and WPF layout, not every control's user-driven behavior. Render intervals are renderer submission intervals, not monitor scan-out. Unsupported GPU counters are reported as unavailable, not zero.


## Automatic cleanup and dispatcher probe

On application startup, VoxelForge deletes only generated files matching
`diagnostic-*.json` from the diagnostics Results folders in the source checkout
and LocalAppData. The README and other files are preserved. Copy or commit any
reports you want to keep before reopening the application.

The dispatcher probe posts paired callbacks at WPF Input and Background
priority every 250 ms during a benchmark. Their queue waits are reported
separately. If Background wait is much higher than Input wait, lower-priority
work is being delayed by higher-priority dispatcher activity; if both are high,
the UI dispatcher is broadly congested. These measurements include timer-to-
dispatcher enqueue overhead and should be interpreted as queue-latency indicators,
not callback execution time.

## Dispatcher priority diagnostics

The full benchmark samples WPF dispatcher queue delay at Render, Input, Normal, Background, and ContextIdle priorities every 250 ms. Each priority has an independent in-flight callback guard; a callback delayed at Background or ContextIdle cannot suppress new higher-priority samples. Reports include minimum, average, median (p50), p95, maximum, completed sample count, and skipped probe count for each priority. A skipped probe means that priority's previous callback had not completed when the next timer tick arrived. High ContextIdle delay with low Render/Input delay indicates lower-priority starvation; similarly elevated delays at all priorities indicate broader dispatcher congestion. These are queue-delay measurements, not callback execution time or display scan-out.

## Automated live workload coverage

The full test button cycles every editor tab repeatedly and measures WPF layout and visual-tree size without user interaction. It then finds an unused safe patch in the current world, places 144 blocks through the normal placement method, rebuilds affected chunks, breaks those same blocks through the normal break method, and rebuilds again. The test cleans up remaining test blocks in a finally path and restores brush settings and selected block. Reports include placement and break elapsed time, allocations, changed-block count, and a world-restoration check. This exercises live world mutation, edit feedback, autosave scheduling, and chunk refresh rather than only a synthetic dictionary benchmark.

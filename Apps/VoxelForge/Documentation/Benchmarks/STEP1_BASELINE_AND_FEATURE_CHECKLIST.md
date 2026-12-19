# Step 1 — Baseline Capture and Feature Regression Checklist

**Target build:** VoxelForge 1.5.68  
**Purpose:** Record the current application's behavior and performance before changing its architecture.

This document is the reference checklist for the staged rewrite. The fixtures and procedures are repeatable, but numeric performance results must be captured on the Windows machine that runs VoxelForge. No hardware measurements are fabricated or pre-filled here.

## 1. Automated build gate

A GitHub Actions workflow at `.github/workflows/voxelforge-build.yml` runs on VoxelForge pushes and pull requests. It restores the project with .NET 10 on Windows, compiles Release, publishes the self-contained EXE, checks that the executable exists, and validates both JSON benchmark fixtures. The workflow is a compile/package check; it does not launch the GUI or replace the manual runtime and performance tests below.

## 1. Repeatable project fixtures

Open these files from VoxelForge using **Export → Open project (.json)**. Do not use the starter world for comparative benchmark runs.

| Fixture | Contents | Use |
|---|---:|---|
| `BaselineScene_Empty.json` | 0 blocks | Idle rendering, UI overhead, startup-to-empty-project behavior |
| `BaselineScene_Standard.json` | 7,152 blocks across 19 populated chunk coordinates; X/Z bounds 0–63; Y bounds 0–24 | Standard rendering, chunk streaming, visibility, mesh, edit, and camera regression |

The standard scene contains a 64×64 ground surface, four hollow towers with internal floors and roofs at different heights, an elevated bridge with supports, and eight vertical columns. Its contents and coordinates are deterministic. Opening the fixture replaces the current project, so save any work first.

## 2. Controlled benchmark settings

For a comparable throughput run, use the following settings in **Settings → Rendering and optimizations**:

- VSync: Off; Max FPS: Unlimited.
- Render resolution: 100%; Anti-aliasing: Off.
- Render distance: 24 chunks.
- Grid: On; detail: High.
- Chunk-region culling, camera-frustum culling, greedy meshing, hidden-face culling, ambient occlusion, particles, and editor overlays: On.
- Sunlight sampling, atmospheric fade, and emergency quality reduction: Off.
- Keep the same window size, display resolution, resource pack, and driver across comparison runs.

This is a test profile, not a recommendation for everyday use. Record any setting that cannot be matched. Do not change multiple settings between comparison runs.

## 3. Repeatable capture procedure

1. Record the VoxelForge commit, build configuration, Windows version, CPU, GPU, driver version, installed RAM, display resolution/refresh rate, and whether the app is running from the Release publish.
2. Start VoxelForge and open `BaselineScene_Empty.json`. Wait 30 seconds after the scene settles, then select **Run Full Tests ×3**. The diagnostic runner executes the full automated suite three times and automatically saves three separate JSON reports. Each run includes the render-pass suite, grid generation, multiple deterministic block-mesh topologies, synthetic block place/break/replace operations, and WPF tab/layout traversal.
3. Open `BaselineScene_Standard.json`. Wait until chunk streaming has settled. Confirm in the diagnostics report that `QueueDirty` is false, active mesh jobs are zero, pending chunk uploads are zero, and visible chunk meshes have finished building. Select **Run Full Tests ×3** to save three separate reports for the standard scene. The automated sequence runs in one application session; it does not restart VoxelForge between captures. In a source checkout, reports are written to `Apps/VoxelForge/Diagnostics/Results/`. In a published installation without a detectable source checkout, reports are written to `%LOCALAPPDATA%\\VoxelForge\\Diagnostics\\Results\\`.
4. For each fixture, compare the median of the three runs rather than selecting the best run. Preserve all three JSON reports.
5. Complete the functional checklist below. Mark each test Pass, Fail, or Not Run and record a short note for every failure.
6. Repeat the same procedure after each rewrite milestone. Keep the original baseline reports unchanged.

**Saved report location:** `%LOCALAPPDATA%\VoxelForge\step1-{scene}-run-{NN}-YYYYMMDD-HHMMSS.json`. The runner saves each completed capture automatically. The JSON files include environment/build metadata, the full benchmark report, CPU workload measurements, render-stage measurements, WPF/dispatcher metrics, resource samples, and audio diagnostics. The **Save baseline** and **Copy compact** controls remain available for manual exports and sharing.

## 4. Measurements to compare

The diagnostics report already captures these measurements:

| Area | Measurements |
|---|---|
| Rendering | Average and P95 frame interval, renderer CPU time, GPU timer-query time when supported, per-pass CPU time, draw calls, uploaded bytes, allocations per frame |
| CPU generation | Greedy mesh variants, hidden-face culling variants, ambient-occlusion variants, sunlight variants, grid detail levels, output vertex counts, elapsed time, allocated bytes |
| Chunk pipeline | Populated chunks, active mesh workers, mesh build time, queue wait, input cell count, allocation count, pending GPU uploads, cancellations, streaming backlog |
| Runtime/UI | Player simulation, camera updates, edit ticks, particle ticks, chunk visibility, grid preparation, render snapshot preparation, WPF callback time, dispatcher lateness |
| Memory/system | Working set, private bytes, managed heap, GC counts, process/system CPU, dedicated/shared GPU memory when available, I/O, threads, handles |
| Audio | Active voices, output callback count, average and maximum callback time |

Interpretation rules: unavailable GPU counters are not zero; CPU work performed concurrently can overlap and must not be summed as exclusive wall time; render callback intervals are not physical monitor scan-out; and whole-process memory samples cannot be attributed to an individual render pass.

## 5. Feature regression checklist

Use the standard fixture unless a test explicitly calls for the empty fixture. Mark each item only after verifying it on the baseline build and again after each migration that could affect it. The automated suite now measures WPF tab switching, layout updates, visual-tree size, synthetic block edit throughput, block-mesh topology variants, and isolated render passes. The functional checks below still require manual verification where they depend on physical input, native dialogs, external files, or audible output; automated performance measurements do not mark those functional checks as passed.

### Application and project lifecycle

- [ ] Application launches from the published EXE and reaches an interactive viewport.
- [ ] Opening either benchmark fixture replaces the current world without corrupting it.
- [ ] Saving and reopening a project preserves block positions, selected block, editing options, camera settings, and selection.
- [ ] Autosave restores the last saved/edited project after a restart.
- [ ] Settings persist across restarts.
- [ ] Undo and redo restore the exact world state.

### Block palette and assets

- [ ] Nature, wool, and concrete categories display the expected blocks.
- [ ] Selecting a block updates the preview and placement block.
- [ ] Favorites and recent blocks update and persist.
- [ ] Resource packs import from `.mcpack`, `.zip`, and extracted folders.
- [ ] Restoring defaults returns to built-in textures.

### Editing tools

- [ ] Vanilla, Drawing, and Paint modes work.
- [ ] Floor and wall drawing planes target the correct plane.
- [ ] Cube, sphere, cylinder, pyramid, plane, cone, diamond, hollow cube, ring, and dome brush shapes work.
- [ ] Brush sizes 1–16 work.
- [ ] X/Y mirror options and connected-block mode work.
- [ ] Single-click place/break is immediate; held single-block strokes respect the selected cadence.
- [ ] Brush and connected edits are not slowed by single-block placement speed.
- [ ] Placement preview, exact-face placement, collision/range limits, and block picking work.
- [ ] Small-block editing works when enabled.

### Camera, player, and input

- [ ] Orbit camera rotates and zooms predictably.
- [ ] E enters first-person mode and opens/closes the editor menu without moving the camera unexpectedly.
- [ ] WASD, jump, descend, sprint, mouse-look, and cursor release work.
- [ ] Collision and no-clip modes work.
- [ ] 2D view works from all six cardinal directions.
- [ ] Build range and infinite range behave as configured.
- [ ] Pinning and unpinning the menu preserve the intended viewport interaction.
- [ ] Viewport coordinates and overlays appear in the correct state and do not obstruct menu controls.

### Selection and structures

- [ ] Position 1 and Position 2 can be set reliably.
- [ ] Selection outline and axis handles render and resize/move correctly.
- [ ] Fill, hollow, replace, walls, ceiling, frame, pillars, checkerboard, and clear operations work.
- [ ] Selection can be hidden and cleared.
- [ ] Selected structures save, search, replace/load, and delete correctly.
- [ ] Waypoints save, navigate to, and delete correctly.

### World and rendering

- [ ] The 3D render distance applies horizontally and vertically and updates as the camera/player moves.
- [ ] Chunk streaming remains bounded and prioritizes nearby chunks.
- [ ] Sky, void, floor, and grid remain visually continuous.
- [ ] Frustum/region culling and hidden-face removal do not hide visible geometry.
- [ ] Greedy meshing preserves block boundaries and texture appearance.
- [ ] Near textures remain crisp and distant mip levels do not shimmer or blur excessively.
- [ ] Ambient occlusion, optional sunlight shading, and atmospheric fade behave as configured.
- [ ] Particles and selection/placement overlays render and disappear correctly.
- [ ] Reduced render resolution and anti-aliasing settings work without breaking world picking.

### Audio, exports, and diagnostics

- [ ] Place and break sounds trigger at the correct location and volume.
- [ ] Particle and sound toggles disable their respective effects.
- [ ] Bedrock `.mcstructure` export opens in a compatible Bedrock workflow.
- [ ] Java `.nbt` export opens in a compatible Java workflow.
- [ ] Run tests completes all CPU and render stages.
- [ ] Copy report and Save baseline produce valid JSON diagnostics reports.

### Block workload performance scenarios

- [ ] Run the block placement/breaking scenario in `Diagnostics/test8_block_placement_and_breaking.txt`; verify edit tick, mesh build, queue, upload, and frame measurements are populated.
- [ ] Run the dense-world scenario in `Diagnostics/test9_dense_block_scene.txt`; compare visible chunk count, draw calls, GPU time, mesh throughput, and memory after streaming settles.
- [ ] Repeat close-up and wide block views with the same fixture and camera positions; compare results across three captures rather than one.

### GUI and editor workload scenarios

- [ ] Run `Diagnostics/test10_gui_panels_tabs_and_tools.txt`; exercise each main tab, palette categories, settings expanders, and tool changes while the standard scene remains loaded.
- [ ] Run `Diagnostics/test11_grid_sky_and_render_toggles.txt`; compare sky-only, grid-only, floor/void, blocks-only, and all-pass views, then toggle grid visibility and grid detail.
- [ ] Run `Diagnostics/test12_combined_editor_stress.txt`; combine GUI navigation, camera movement, block edits, selection overlays, and effects to capture interaction costs.
- [ ] Record WPF callback and dispatcher wait alongside render CPU/GPU values. GUI tests are interactive workload captures, not isolated GPU-pass measurements; do not attribute whole-frame costs to the GUI alone.

## 6. Baseline result status

**Capture status:** Automated full-suite three-run capture is available for the currently loaded scene. Run it once with the empty fixture and once with the standard fixture. The runner saves each completed report automatically, including synthetic block-edit and GUI layout diagnostics. It automates performance-oriented CPU, render, synthetic block-edit, and WPF tab/layout checks, but it does not automate physical input, native dialogs, external-format validation, or audible output. It does not restart the application between captures. Numerical baseline values remain pending until the six reports are produced and reviewed. A rewrite step must not claim a performance improvement until its reports have been compared against these baseline captures.

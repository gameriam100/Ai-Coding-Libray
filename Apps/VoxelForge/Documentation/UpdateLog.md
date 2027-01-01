Rendering cleanup — remove off-screen chunk retention and look-ahead, per-frame region sorting, and per-chunk cave connectivity scans; keep core meshing, view culling, batching, worker limits, and upload budgets automatic. Replace the large optimization switchboard with visual settings only.
Startup and build pass — move world and waypoint disk reads off the UI thread, batch RLE collision rebuilds, preserve the first-person menu pose, simplify 3D-block daylight, and skip build analyzers by default (opt-in).
Engine rewrite checkpoint — standalone model/chunk foundation and resource-aware streaming policy merged to main; Windows run #2600 passed diagnostics, x64 publish, and artifact upload. Live renderer integration remains.
Render streaming governor — add GPU/RAM headroom reserves, resource- and frame-time-based tile admission, near-chunk priority, bounded upload shares, and allocation-failure backoff without increasing the GPU limit. Live renderer telemetry hookup remains.
Far model generation foundation — add a bounded worker queue, revision checks, six-face tile boundary snapshots, and a CPU mesh builder for ordinary solid blocks. Custom shapes and microvoxels fail explicitly until their far geometry is implemented.
Engine rewrite progress — add canonical custom-shape/microvoxel payloads, chunk and model-tile revisions, boundary dependency snapshots, bounded model-build workers, representation transitions, and a four-block atomic edit gate. App integration and production model meshing remain open.
Far model rendering plan — remove shadows from distant models/chunks, simplify far shaders/materials and texture mips, and use sky-matched fog with residency hysteresis at the render edge. Planned only; target-PC validation remains open.
Model-to-chunk streaming plan — distant world areas render as bounded 3D model tiles; nearby areas materialize into editable 16³ chunks from canonical source data. Remove infinite reach; enforce a 4-block mining/placement cap and reject edits against model-only regions.
Rewrite plan update — keep independent per-chunk meshes at every distance, batch draw submissions instead of merging geometry, and use revision-keyed cached per-chunk LODs with bounded background generation. Spatial groups are broad-phase only.
New engine foundation — add a standalone .NET 10 engine project with sparse 16³ material chunks, atomic batch edits, immutable snapshots, and revision checks. The legacy app stays separate; custom-shape and microvoxel migration is not complete.
GPU eviction protection — never evict a cached or resident chunk intersecting the configured active render distance; protect an entire 32³ region if any of its eight chunks overlaps that view. Use the latest camera focus at victim selection, and do not let adaptive drawn-distance reductions weaken the active-view guard. If no distant victim can make room, refuse the incoming upload and let the GPU view cap recover inward rather than removing an existing visible chunk. Added regressions for active-distance boundaries, cached chunks, whole-region protection, camera movement, and missing-focus fail-closed behavior.
1.7.1 renderer stability follow-up — far-only chunks keep temporary level-1 geometry until the merged region mesh is ready, then release it after the transition; atlas mappings and full texture-array uploads are staged and committed together; diagnostics report frustum/cave culling, far LOD/fallback state, pending builds/uploads and atlas failures. Edge dots shader behavior is unchanged.
1.7.1 — Fixes for everything reported after 1.7.0: the EXE starts on its own, closing does not crash, chunks load again, both side panels, the old dots and textures, and a preview that shows what is built. The next nine entries describe the parts. Tested on an NVIDIA RTX 3060 Ti only (weak PCs were imitated with 4 CPU threads); Intel graphics and real touch hardware are untested.
1.7.1 app — VoxelForge.exe starts alone (textures and sky files are built in; texture files and sky settings beside it still win, sky shaders always come from the EXE); closing no longer crashes; Menu and Blocks panels can be open together (they narrow on small windows); a light theme that switches live; contributors with their versions in Credits.
1.7.1 loading — a memory check that never opened again kept new chunks invisible; loading now never stops: only what unloading can free counts against the RAM setting, near chunks swap with far ones, and the view distance shrinks in steps only as a last resort, says so, and grows back. Full graphics memory drops the outermost ring first and keeps the rest without holes. Chunks just left stay ready for the way back. Chunks load nearest and in front first, ahead of the movement; far chunks load only their simplified form, so a first load or a long jump shows the whole view at once and sharpens near to far. The RAM setting goes up to half the PC's memory (8 GB at most).
1.7.1 dots and distance — the view distance ends in the old dot pattern again ("Edge dots"); far areas have three simplified levels that cross-fade with the same dots; "Far fade" is the optional haze.
1.7.1 textures — blocks look as in 1.6 again: hard pixels at every distance ("Smooth far textures" is optional), the old face brightness, inner faces of 3D blocks, microvoxel mirroring, sky at the horizon, and sharp block pictures in the menus.
1.7.1 preview — preview and building use the same function, so what is shown is what is built; nothing is drawn or built inside the player; the see-through block with a 3 px outline shows the exact cell; paint shows its colour; a refused click shows a short red outline; drags stay in reach and work up walls; the camera no longer rolls when looking up.
1.7.1 structures and bulk tools — structures, Fill, Clear, Hollow, Walls and Generate are worked out off the UI thread and swapped in at once; undo keeps only what changed. Fill never builds into the player and replaces 3D blocks; Generate adds its volume at the end, so Cancel adds nothing, and refuses occupied space, the place where the player stands and anything outside the 3D Maker room; undo while a tool runs cancels that tool. New structure files that mostly repeat themselves use version 3, which 1.7.0 cannot read; older files still load.
1.7.1 GPU — "GPU limit 60%" (on by default) paces drawing to a share of the graphics card's time; a slow PC first gets a lower resolution with a sharper upscale, and a shorter drawn distance only as the last step; the picture turns sharp again at rest, and nothing is drawn while nothing changes.
1.7.1 3D blocks — far-away and hidden shapes are skipped earlier, equal neighbours are merged, sealed rooms are not drawn from outside, and small shapes close up use fewer steps per pixel.
1.7.1 measured and left out — a distance field and a full 4x4x4 mask per 3D block (not faster, more memory), a disk cache for far chunks (at most a fifth of the load time), and a separate height picture (the simplified far chunks do that job).
1.7.0 — New renderer, structure mode, building tools, touch menu and data-safety fixes. The next six entries describe the parts. Tested on an NVIDIA RTX 3060 Ti only; Intel graphics and real touch hardware are untested.
1.7.0 review fixes — the Mine tab stays after the 3D Maker and new blocks open there; Pick (one-shot) and Axis lock buttons for touch; Texture Maker follows the UI size with face icons; far-region uploads share the upload time cap; short failure texts.
World switching fixes: load, new, import, export, delete and open project run one at a time, never during startup or in the 3D Maker; the new world is read before it replaces the old one, so edits made meanwhile are saved; loading a world keeps your settings and stars; a running Generate stops at the switch.
Data safety: unreadable worlds are backed up instead of overwritten; large worlds and microvoxel volumes save and load again; exports and structures carry their custom blocks; moving, rotating and cutting keep block lights and stay inside the world; undo restores lights and is bounded by memory.
Renderer rework: merged chunk meshes plus one instanced ray-traced draw for complex shapes and microvoxels, light volumes, cave culling, distance haze, far region meshes, draw on demand, and GPU-full handling that drops the farthest chunks and lowers the view distance. See Documentation/Renderer.md.
Touch-friendly shell — dark theme with 56 px icon buttons, hideable Menu and Blocks panels beside the viewport, a bottom mode bar, UI size S/M/L/XL (L with a touch digitizer), an on-screen touch pad, and finger gestures on the 3D view (tap, long press, drag, two-finger pan and pinch). The diagnostics box is hidden by default. Windows only.
Structures and tools: structures place at the cursor with rotate, flip and mirror, keep microvoxels, and are never deleted by loading the list (old files still load); copy, cut, paste, move, stack, line, curve, flood fill, replace, overlay, smooth, naturalize, scatter, hollow, walls and outline. R rotates and F flips the placed block; one Color Block replaces the growing colour list.
World replacement integration — invalidate both cached hierarchical voxel resolutions after project restore and when the 3D Block Maker enters its temporary workspace, so picking/material queries hydrate from the active RLE and microvoxel stores; add a two-layer world-replacement regression diagnostic.
Hierarchical world mutation bridge — add a lazy two-resolution world store that hydrates 64³ regions from existing RLE spans and compressed/materialized microvoxel data, coalesces writes by region, tracks immutable dirty snapshots, and invalidates cached layers after world or descriptor replacement. Route block, microvoxel, batch, and vertical-span edits through the bridge; add lazy-hydration and randomized mutation diagnostics.
Hierarchical voxel core — add a 64³ region model with packed voxel/2³/8³ occupancy, incremental ancestor counts, sparse-to-dense material storage, signed world addressing, revisioned immutable snapshots, and consumable dirty bounds; add deterministic and randomized hierarchy diagnostics.
1.6.103 — Add large-volume scale diagnostics for 400-million-position empty, uniform, sparse repeated-pattern, and 256-material repeated-pattern cases; verify descriptor-sized allocation/retention, exact 64-bit occupancy, one-page copy-on-write accounting, bounded sparse worker streaming telemetry, and worst per-batch dispatcher commit-slice reporting in Generate diagnostics.
1.6.102 — Add the VoxelForge Generate panel with live preflight estimates, solid/hollow/repeated-custom-shape/procedural generation, bounded worker batch controls, cancellation, and separate generation/commit/render-residency progress. Connect immutable batches to the existing single undo/autosave commit scope; report worker queue peaks, allocations, dispatcher apply time, pending GPU upload bytes, and GPU budget-rejected allocation bytes.
1.6.101 — Remove standalone 3D Blocks Build mode while preserving custom 3D block creation; anchor Drawing planes to adjacent top/side cells; add Ctrl+U undo and Ctrl+Shift+U redo; preserve the pinned Spectate menu during viewport build clicks. Coalesce Connected Blocks hover scans across same-type pointer movement to avoid repeated synchronous world snapshots.
Chunk priority distance math — replace overflowing signed-64-bit squared sums in streaming sort order and the four-chunk re-sort threshold with exact UInt128 comparisons; promote int chunk coordinates before world-center multiplication in edited and urgent build queues. Added int/long extreme, ordering, and threshold diagnostics.
Renderer profiling diagnostics — exported process-lifetime custom-shape geometry-cache hit/miss/coalescing/build/failure/eviction/bypass counters and retained bytes/entry count in full and compact reports. PR #255 passed standalone diagnostics, WPF build, and win-x64 publish; renderer visual checks and representative hardware measurements remain open.
Custom-shape geometry cache diagnostics — include process-lifetime hit/miss/coalescing/build/failure/eviction/bypass counters and retained bytes/entry count in both full performance exports and compact copied reports. Bumped the report schema to v10; counters are cumulative, so compare successive captures for workload deltas.
Occupancy halo culling rules — centralize the one-cell halo address check used by chunk mesh culling and the six-face fully-occluded test used by grouped microvoxel ray submission. Added diagnostics for negative/positive chunk-edge halo neighbors, a single missing/partial face, and out-of-halo reads.
DDA proxy allocation diagnostics — exercise successful paired GPU-handle ownership transfer, zero/throwing allocation failures, initialization failure, reverse-order cleanup, and cleanup continuation if the second release throws. The production proxy initializer now uses this transaction helper before publishing GL handles or updating memory accounting.
DDA proxy resource initialization — create the shared proxy VAO/VBO in local handles and publish them to renderer state only after buffer allocation and vertex-layout setup succeed. Failed partial allocations are deleted, and GPU memory accounting is applied only after successful publication.
Resident region index updates — extract the incremental sorted region-range insert/remove bookkeeping used by GPU chunk residency, and test 5,000 deterministic mixed add/remove operations against a full rebuild oracle, including insertion at region boundaries and removal of single-chunk regions.
Streaming range distance checks — reuse the overflow-safe signed horizontal-distance predicate when selecting chunks for the render range; extreme differences between int chunk coordinates are rejected before squaring, while the vertical radius remains an independent inclusive bound. Added range boundary and extreme-coordinate diagnostics.
Large-world region mapping — replace the overflow-prone negative-coordinate divide-by-two expression with a quotient/remainder floor-division helper; `int.MinValue` now maps to its correct negative parent region. Added signed-boundary, interval-invariant, and neighboring-region grouping diagnostics.
Large-world visibility candidates — bound signed chunk-coordinate offsets before squaring, preventing overflow when chunks near opposite 32-bit coordinate extremes are compared. Added regressions for int/long extremes and inclusive squared-distance boundaries.
Hybrid renderer upload resilience — when a mixed chunk's indexed mesh commits but its grouped-microvoxel DDA payload is refused by the GPU budget, keep the regular mesh resident and queue only the latest ray payload for a later frame. Retries coalesce per chunk, respect the upload count/byte budget (with an oversized-item progress fallback), and are invalidated by newer mesh, removal, clear, or shutdown commands. Added deterministic queue scheduling and invalidation diagnostics.
Renderer stability follow-up — apply the same region-identity validation to grouped-microvoxel DDA ray submissions; both triangle and ray passes now reject stale in-bounds ranges that cross into a neighboring region.
Renderer stability — draw submission now rejects stale resident-region ranges when their index/count is in bounds but the entries span more than one region. Added diagnostics for invalid bounds, cross-region ranges, and remove/reinsert traversal with neighboring regions preserved.
Build update 4/8 — expanded deterministic first-person diagnostics for the 8 ms tick, normalized yaw-relative movement and creative controls, 30–240 Hz displacement consistency, delta clamping, six-axis world bounds, signed block collision, mirrored wall sliding, solid corners, high-speed sweeps, thin 16³ microvoxel walls, and custom-shape wall contact. The production stop/restart path now uses the same tested pose selector to retain the canonical latest camera pose and sequence or fall back to a matching mailbox snapshot; stale revisions are rejected. Physical Windows movement/collision checks remain pending.
Build update 3/8 — GUI setting changes and normal world-edit actions commit during the session. Dirty chunks share one atomic manifest transaction; continuous pointer placement/break strokes and sliced selection Fill/Clear hold nested save batches through queue/operation completion and request one commit per action. Closing disables new settings/world saves and cancels uncommitted autosave writes without a final exit snapshot. Added nested-batch regression coverage.
Build update 2/8 — Drawing preview targets now resolve directly against the active drawing plane, so the preview remains visible in empty space without requiring another voxel hit. Added axis, negative-coordinate, parallel-ray, behind-camera, and invalid-axis regression coverage.
Autosave transaction safety — interrupt in-flight incremental chunk writes at chunk boundaries, remove uncommitted chunk files, and preserve the last committed manifest. Exit now cancels an unfinished write and does not start a final save.
Phase 5 — Clear selected regions by enumerating clipped occupied RLE vertical spans, skipping empty Y gaps and redundant voxel-presence probes; add randomized span-query validation and mutation-safe section-boundary regression coverage.
Phase 4 — Accelerate large sparse selection clears by enumerating only occupied RLE columns within the selected X/Y/Z range, with a mutation-safe horizontal chunk index and large-region diagnostics.
Phase 3 — Process large selection Fill/Clear operations in short dispatcher slices, report progress, allow cancellation, and batch custom 3D-block fills without queuing per-cell render work.
Phase 2 — Refresh rectangular selection edits from chunk bounds, remove per-voxel changed-cell lists for fill/clear, and add negative-coordinate/chunk-boundary range diagnostics.
Phase 1 — Reduce selection-fill overhead by querying occupied microvoxel pages instead of probing all 4,096 positions per block, using vertical collision-span updates, and sharing packed custom-shape collision masks across bulk placements.
1.6.100 — Restore the newest world save source on startup and world switching; commit only dirty chunks on shutdown and avoid redundant startup snapshots.
1.6.099 — Unify complete Connected Blocks traversal, generate merged exterior previews off-thread, and move shutdown persistence off the WPF dispatcher.
1.6.097 — Persist the active world snapshot at shutdown and restore it when it is newer than the autosave manifest.
1.6.096 — Unify first-person drag placement with editor strokes and release-to-commit previews; fix face-aligned previews, custom 3D-block selection fills, Structures region picking, Shift axis lock, and move-speed wheel adjustment.
1.6.095 — Keep native mouse capture for the full first-person pointer-lock session instead of releasing it on every button-up; right-click placement no longer drops the native input capture.
1.6.094 — Expose first-person routing, Raw Input activity, native capture, clip failures, button recovery, mirror metrics, and build-action camera sequences; add an executable Windows acceptance matrix.
1.6.093 — Sweep first-person collision against thin 16³ cells, preserve wall sliding, clamp noclip to world bounds, and gate held keys after focus/menu restart.
1.6.092 — Apply ordered mouse look before first-person build actions and bind raycasts to sequenced camera poses.
1.6.091 — Centralize first-person cursor lock, move clip recovery off the WPF dispatcher, and handle DPI/display/window visibility transitions.
1.6.090 — Keep deduplicated native button events as a Raw Input backup, retain native capture during holds, and recover missing releases.
1.6.089 — Verify and restore the Windows cursor clip after native input events throughout first-person gameplay; remove redundant native mouse-capture calls.
1.6.088 — Keep native first-person pointer capture locked across mouse clicks; restore hold-repeat build/break actions and scroll block selection.
1.6.087 — Make Selection a standalone Build mode with exclusive region picking/editing and legacy settings migration.
1.6.086 — Suppress duplicate mouse-button transitions across input routes and clear held state after interaction finalization.
1.6.085 — Cover player simulation snapshot revisions and final camera-state handoff with regression checks.
1.6.084 — Add regression diagnostics for accumulated and concurrent player mouse input.
1.6.083 — Detach the Raw Input window hook immediately when device registration fails.
1.6.082 — Include shared GPU memory in compact diagnostics for integrated graphics systems.
1.6.081 — Count rolling FPS on every native render callback instead of coalesced WPF metrics dispatches.
1.6.080 — Separate RLE storage-call measurements from correctness-check allocations; label unsampled profiler phases as unavailable.
1.6.079 — Keep native and WPF pointer capture stable during first-person block placement; preserve menu and focus-loss unlocks.
1.6.078 — Fixed first-person cursor lock and menu cursor release.
1.6.077 — Fixed placement input, connected tools, and selection edits.
1.6.076 — Grouped building tools and split large editing modules.
1.6.075 — Stabilized mouse capture, selection priority, and saved editor modes.
1.6.074 — Unified connected building and corrected placement targeting.
1.6.073 — Fixed first-person multi-place input and selection dragging.
1.6.072 — Unified build modes and improved selection tools.
1.6.071 — Fixed gameplay pointer routing and restored black block previews.
1.6.070 — Fixed first-person face-locked drag placement and visible previews.
1.6.069 — Fixed first-person menu input and preserved pin state.
1.6.068 — Added live previews for brush shapes and selection operations.
1.6.067 — Fixed first-person multi-place preview, vanilla floor placement, and shutdown delay.
1.6.066 — Locked first-person cursor and deferred multi-block placement until drag release.
1.6.065 — Consolidated six editor modes under one highlighted selector with dedicated panels.
1.6.064 — Fixed cursor-aligned drag placement, first-person mouse lock, and high-resolution FPS pacing.
1.6.060 — Baked fixed shapes; restored culling/LOD, ray-picking efficiency, and accurate diagnostics.
1.6.059 — Restored hybrid block meshing and optimized custom-shape ray rendering.
1.6.058 — Fixed mouse release, E menu toggle, held placement, and crosshair.
1.6.057 — Restored held placement and solid thick preview edges.
1.6.056 — Restored thick, solid-black block previews.
1.6.055 — Locked and hid the native cursor reliably in first-person mode.
1.6.054 — Restored placement previews and displayed diagnostics above the native viewport.
1.6.053 — Restored world rendering defaults and added a direct menu exit.
1.6.052 — Moved GLFW window setup and event pumping to the main thread.
1.6.051 — Fixed startup chunk streaming and removed unused legacy render paths.
1.6.050 — Restored ray-only chunk drawing when legacy mesh buffers are absent.
1.6.049 — Connected native viewport mouse input, camera picking, and editor overlays.
1.6.048 — Build voxel chunks as ray instances; skip duplicate triangle meshes.
1.6.047 — Replaced GLWpfControl with a dedicated OpenTK render thread and native window.
1.6.046 — Routed all voxel types through instanced GPU ray rendering.
1.6.045 — Fixed DDA edge/corner traversal in the ray voxel shader. Rays now advance all tied axes together instead of visiting zero-width side cells, preventing false edge hits that appear as outlines around blocks.
1.6.044 — Added a GPU-budget preflight for ray voxel shape textures, per-chunk instance buffers, and shared proxy geometry. If the ray representation would exceed the renderer's GPU limit, the chunk keeps its existing packed-mesh fallback instead of partially allocating ray resources.
1.6.043 — Fixed ray-rendered block face detection at cube entry so atlas selection and face lighting use the true entry normal instead of the dominant ray axis.
1.6.042 — Added a fast incremental development build mode that launches from a separate output folder; compressed self-contained single-file publishing is now an explicit option.
1.6.041 — Autosave and project-save UI timing now includes both the RLE world snapshot copy and project metadata DTO preparation; serialization and file writing remain measured separately on a worker.
1.6.040 — Diagnostics now report observed GC pause totals/maxima and separate UI-thread autosave snapshot preparation from background serialization/write timing. GC configuration is unchanged.
1.6.039 — Chunk streaming now limits cumulative synchronous chunk snapshot preparation to a 4 ms budget per dispatcher pass, while allowing one snapshot to finish and continuing remaining work on later passes.
1.6.038 — Full-block placement now probes only its own 4,096 microvoxel coordinates; microvoxel edits no longer force a global chunk-priority re-sort.
1.6.037 — Anchored terrain render-distance dithering in world space and re-query previously occluded regions so newly exposed chunks can become visible.
1.6.036 — Rebuild resident render-region ranges after each chunk upload/removal batch and validate range bounds before drawing, preventing stale indices from aborting the frame and hiding the grid/chunks.
1.6.035 — Increased orbit-camera, sky-animation, and first-person simulation cadence to 8 ms; added a deadline-based render retry when the FPS limiter skips an early callback so the viewport cannot stall waiting for another invalidation.
1.6.034 — Resolve each custom 3D block definition's baked shape once per chunk snapshot and reuse it for all instances, including boundary neighbors; added a 4,096-lookup regression check.
1.6.033 — Added conservative per-shape-batch frustum culling for custom 3D-block instances, skipping off-screen instanced draws without changing shape geometry or material data.
1.6.032 — Added per-frame custom 3D-block instance, instanced batch, and indexed vertex-reference submission counters to performance diagnostics.
1.6.031 — Reduced GPU work during orbit-camera movement with temporary 75% render resolution, and deferred occlusion queries until the view is stable; small scenes skip queries whose overhead outweighs their culling benefit.
1.6.030 — Coalesced rapid mouse-wheel zoom events with orbit-camera updates to avoid redundant camera applications and viewport invalidations.
1.6.029 — Fixed orbit-camera visibility scheduling to use the stable build focus and moved the coalesced camera timer to Input priority to reduce input starvation.
1.6.028 — Reduced camera stutter by limiting orbit-camera updates to a 16 ms cadence and requesting chunk visibility refreshes only when camera chunk coordinates change.
1.6.027 — Added geometry-cache hit, miss, coalescing, build-failure, eviction, and bypass counters with deterministic regression checks.
1.6.026 — Added project file size and workload counts to load diagnostics and a Windows CI workflow for standalone diagnostics plus the WPF build.
1.6.025 — Added geometry-cache failure recovery regression coverage; failed builds leave no cache entry and subsequent retries succeed and cache normally.
1.6.024 — Cached runtime material IDs by block ID during project microvoxel restoration.
1.6.023 — Coalesced concurrent voxel-shape geometry cache misses so identical shape/material requests share one CPU build.
1.6.022 — Split project-load diagnostics into background file read/decompression and UI-thread application time/allocation measurements.
1.6.021 — Added project-application elapsed-time and UI-thread allocation diagnostics to successful project loads.
1.6.020 — Reused one block-ID lookup across custom-color restoration and all later project ID resolution.
1.6.019 — Began Update 7 project-loading optimization by reusing the block-ID lookup during project application.
1.6.015 — Added UI-side chunk snapshot preparation timing to performance diagnostics and exposed average/worst values in worker details.
1.6.014 — Packed custom-shape collision snapshots into 512-byte bitsets, reducing per-instance mask storage by 8× while retaining immutable concurrent reads.
1.6.013 — Added regression coverage for chunk build generation invalidation and stale-result publication rejection using the production version tracker.
1.6.012 — Player collision now uses thread-safe occupancy maps and immutable custom-shape snapshots instead of live editor storage; added snapshot diagnostics.
1.6.011 — Chunk occupancy halo expansion and micro/block occupancy-set construction moved into mesh workers from immutable UI-captured inputs; added regression diagnostics.
1.6.010 — Chunk build priority queues now use stable coordinate tie-breakers for equal-distance jobs.
1.6.009 — Added regression diagnostics for voxel geometry cache LRU eviction, oversized-entry bypass, and concurrent publication.
1.6.008 — Baked-shape cache now invalidates when occupancy or per-voxel material input arrays change in place.
1.6.007 — Fixed baked voxel-shape cache identity across shape arrays and material configurations; added regression checks.
1.6.006 — Chunk mesh workers now use a per-job material-layer lookup snapshot instead of reading the live editor dictionary.
1.6.005 — Added bounded shared CPU shape-geometry caching keyed by voxel shape and material-layer configuration.
1.6.004 — Added focused RLE chunk-index regressions for run splitting/merging, negative coordinates, chunk-boundary edits, and chunk removal/replacement.
1.6.003 — Extracted a testable binary project archive codec and added round-trip, malformed-file, and legacy JSON compatibility regression checks.
1.6.002 — Unified normal and tiny voxel region versioning, snapshots, and occupancy/material query contracts.
1.6.001 — Replaced tiny-voxel dictionary storage with chunk-local 16³ pages, occupancy bitsets, and compact material arrays.
1.5.113 — Added shared material registry; tiny voxels now store compact 16-bit material IDs while saves and undo retain stable block IDs.
1.5.112 — Audited normal, microvoxel, custom-shape, collision, and rendering data paths; documented unified voxel data contract and migration invariants.
1.5.111 — Prevented FPS limiter catch-up bursts after slow frames.
1.5.110 — Smoothed GPU mesh uploads and reused adjacent buffer space.
1.5.109 — Fixed benchmark build and upload pacing.
1.5.108 — Prioritized nearby chunks, skipped rebuilds.
1.5.107 — Reduced chunk mesh CPU allocations.
1.5.106 — Improved chunk streaming and rendering.
1.5.100–1.5.105 — Expanded graphics controls and diagnostics.
1.5.90–1.5.99 — Simplified sky and chunk visibility.
1.5.80–1.5.89 — Added indexed meshes and buffers.
1.5.72–1.5.79 — Added RLE storage and editing.
1.5.71 — Reduced audio latency and settings.
1.5.70 — Restored mixed microblock chunk rendering.
1.5.69 — Improved rendering stability and uploads.
1.5.68 — Automated diagnostic baseline capture process.
1.5.67 — Added WPF callback benchmark statistics.
1.5.66 — Recorded dispatcher delay diagnostic measurements.
1.5.65 — Added dispatcher queue wait statistics.
1.5.64 — Stabilized dispatcher probe frequency measurements.
1.5.63 — Replaced timer with background probe.
1.5.62 — Fixed compact report version labeling.
1.5.61 — Improved dispatcher priority and baselines.
1.5.60 — Added compact diagnostic report copying.
1.5.59 — Restored compact menu and sky.
1.5.58 — Added benchmark fixtures and tests.
1.5.57 — Confirmed native architecture and transitions.
1.5.56 — Widened menu and refined controls.
1.5.55 — Restored camera behavior and textures.
1.5.54 — Staged graphics startup and audio.
1.5.53 — Improved frame pacing and sky.
1.5.52 — Added diagnostics HUD and benchmarks.
1.5.51 — Modularized source and split windows.
1.5.50 — Expanded rendering tests and workspace.
1.5.49 — Added system and process telemetry.
1.5.48 — Added continuous system resource monitoring.
1.5.47 — Added sky, diagnostics, and controls.
1.5.46 — Removed repeated hardware discovery overhead.
1.5.45 — Made diagnostics optional and feedback.
1.5.44 — Replaced sound playback and caching.
1.5.43 — Added positional audio distance attenuation.
1.5.42 — Improved streaming and incremental undo.
1.5.41 — Added configurable three dimensional ranges.
1.5.40 — Reduced idle framebuffer diagnostics work.
1.5.39 — Simplified camera and placement controls.
1.5.38 — Simplified settings and axis helpers.
1.5.37 — Stabilized orbit anchors and camera.
1.5.36 — Added render isolation and declarations.
1.5.35 — Added placement assistance and locks.
1.5.34 — Removed drawing limits and interpolation.
1.5.33 — Added safe GPU resource cleanup.
1.5.32 — Introduced rendering coordination and snapshots.
1.5.31 — Reduced mesh allocations and uploads.
1.5.30 — Adapted chunk workers to capacity.
1.5.29 — Reduced GPU buffer upload stalls.
1.5.28 — Reduced dispatcher load through coalescing.
1.5.27 — Added OpenGL detection and fallbacks.
1.5.26 — Added rendering and dispatcher timings.
1.5.25 — Added hardware detection and fallback.
1.5.24 — Added startup hardware capability recommendations.
1.5.23 — Expanded GPU and CPU compatibility.
1.5.22 — Improved raycasting and placement feedback.
1.5.21 — Separated input, simulation, camera services.
1.5.20 — Batched autosave snapshots and retries.
1.5.19 — Reduced meshing allocations, sunlight lookups.
1.5.18 — Added hierarchical chunk visibility checks.
1.5.17 — Added asynchronous GPU timing diagnostics.
1.5.16 — Skipped unnecessary empty rendering passes.
1.5.15 — Added adjustable internal rendering resolution.
1.5.14 — Removed editor placement range limits.
1.5.13 — Restored missing OpenGL buffer helper.
1.5.12 — Moved grid preparation offthread safely.
1.5.11 — Fixed monitor refresh and limiters.
1.5.10 — Fixed nullable snapshots and warnings.
1.5.9 — Reduced camera allocations and buffers.
1.5.8 — Replaced collision lookups with bitsets.
1.5.7 — Reduced audio contention and polling.
1.5.6 — Built intermediate native editor version.
1.5.5 — Established native editing and projects.
1 — Added Windows CI build validation.

## 2026-12-27 — Independent far-chunk LOD rendering

- Replaced the active merged 32^3 far-region draw path with independently built and uploaded LOD meshes for each 16^3 chunk.
- Each chunk now owns its far LOD revision, build job, mesh ranges, transition state, stale-build checks, and upload retry state. Region grouping remains only for visibility, transform, lighting slots, and batched draw submission.
- Far meshes are generated from one chunk at a time. Neighboring chunk data is not consulted for face culling, and boundary faces are retained.
- Added three distance-selected 3D detail levels and adjusted the switch distance using live memory pressure and GPU vertex-buffer utilization.
- Replacement uploads retain the old drawable representation on failure. GPU pressure can release far LOD ranges one chunk at a time while preserving that chunk's original full-detail or far-only fallback mesh.
- Added regression diagnostics for per-chunk bounds, all six retained outer faces, empty chunks, and adaptive pressure thresholds.
- Keep zero-near-face chunks resident whenever their far source data is non-empty, and show the first coarse far mesh immediately when there is no old triangle or ray representation to cross-fade from.
- Release a far-only chunk's temporary GPU fallback only after that chunk's own far LOD transition completes; retain the active far mesh if no other drawable fallback exists.
- Build and runtime verification are still pending; no performance improvement is claimed until the Windows build and in-app diagnostics are run.

## 2026-12-28 — Step 13 and startup far-chunk handoff

- Bounded chunk residency; repaired shaped fallback across five-chunk handoff.

## 2026-12-28 — Startup chunk atlas readiness

- Gated startup chunk builds until GPU atlas mappings are fully uploaded.

## 2026-12-28 — Startup chunk lifecycle diagnostics

- Added bounded per-chunk generation, meshing, upload, residency, eviction, and draw-stage recording.
- Added recorder regression tests for ordering, geometry metadata, and bounded history.

## 2026-12-28 — Correct chunk draw diagnostics

- Separate visible candidates from actual full-mesh, far-LOD, and transition submissions.
- Clarify that the draw metric counts region/ray submissions, not individual chunks.

## 2026-12-28 — Ray-only chunk diagnostics

- Distinguish ray-only chunks from chunks with no geometry and record per-chunk proxy visibility plus submitted ray batches.

## 2026-12-28 — Chunk upload transaction diagnostics

- Record source occupancy, generated ray payloads, upload attempts, ray upload failures, staged slots, and committed GPU residency.
- Add a regression test ensuring ray-only fallback meshes retain valid geometry and bypass the empty-upload path.

## 2026-12-28 — Expanded chunk startup regression suites

- Added randomized upload-budget, asynchronous build-generation, ray-payload/proxy, and chunk-command ordering tests.
- Extracted the production upload selector and command coalescing rules so tests exercise the same logic used by the renderer.

## 2026-12-28 — Ten startup chunk regression tests added to the app

- Added cold-start atlas gating, source snapshot integrity, CPU mesh completeness, atlas layout revision, GPU transaction failure, slot reuse, eviction recovery, six-direction ray hits, visibility changes, and out-of-order worker completion tests.
- Wired the suite into the app's Run Full Tests button and the standalone regression test project.

## 2026-12-28 — Add the engine host and near/far streaming pipeline

- Added VoxelEngine hosting, near-region meshing/collision, far-tile streaming, upload credits, view-region tracking, and host round-trip diagnostics.
- Connected hosting diagnostics to the standalone test runner and shared mesh accumulation to far and near geometry.


## 2026-12-28 — Remove per-frame ray-batch log traffic

- Keep lifecycle history for meaningful chunk events; ray batch totals remain in renderer counters.
- Populate the third test tile so the model pipeline verifies the two-tile burst cap.

## 2026-12-28 — Add ray-proxy isolation benchmark

- Compare the normal scene against the same scene with custom-shape and microvoxel ray proxies disabled, keeping other render passes enabled.

## 2026-12-28 — Reference the standalone engine library from the app

- Add the engine project as a Windows app dependency while keeping gameplay on the existing renderer until the production sink and host wiring are ready.


## 2026-12-28 — Add compact feature and optimization controls

- Group optional renderer and engine switches in one page, including ray-proxy rendering.


## 2026-12-28 — Keep complex blocks visible with ray proxies disabled

- Route complex custom shapes through regular chunk meshes when ray proxies are disabled; retain current proxies until replacement meshes upload.
- Save cave/frustum culling preferences and add ray-bounds and multi-draw diagnostic switches.

## 2026-12-28 — Speed up incremental development builds

- Keep the audio archive external in development builds; retain embedding for single-file publishing.
- Skip nonessential SDK analyzers and debug symbols in quick development builds.

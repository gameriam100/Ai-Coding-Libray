# Update Plans


## First-person mode reliability plan — five focused updates

Audit baseline: VoxelForge 1.6.089 on `main`. The recent first-person fixes span native cursor visibility, WPF/Raw Input/GLFW routing, button-transition deduplication, and cursor clipping. The code scan found three concrete risks: Raw Input registration is treated as proof of a live event route; alternate button paths are suppressed during that state; and same-packet look deltas are applied after button hit-testing. The fallback capture path and dispatcher-dependent clip watchdog also need Windows runtime validation. These are source-level findings, not proof of the user's exact runtime failure.

1. **Update 1 — make mouse-button routing authoritative and release-safe (in implementation as PR #217).**
   - Keep Raw Input as the preferred source when registered, but leave native GLFW button callbacks active as a secondary route. WPF remains the final route when the native renderer is unavailable; route selection must not treat `IsRegistered` as proof that every Raw Input button packet is delivered.
   - Pair short-lived source mirrors with the shared button-state gate so a complete press/release cycle delivered through Raw Input is not replayed by the native or WPF route, even if one route processes both transitions first. If Raw Input misses a button transition, the native route can still deliver it.
   - Capture the native renderer window while a first-person button is held. Reconcile the logical held-button mask against Windows' physical left/right/middle button state and synthesize a release when an up event was lost; clear the native capture bit during recovery.
   - Preserve intentional unlock and reset behavior on focus loss, menu transitions, gameplay exit, and source shutdown.
   - **Acceptance:** Raw Input, silent/missing Raw Input button events, native fallback, and WPF fallback all preserve left/right/middle down/up exactly once. Hold-to-place/break, full fast click cycles, releasing outside the viewport, and focus/menu resets cannot leave a button logically or natively stuck.

2. **Update 2 — centralize first-person pointer-lock lifecycle and enforcement.**
   - Give cursor hiding, the OS clip rectangle, and any required native capture one lifecycle owner with explicit locked/unlocked state.
   - Recheck the real clip rectangle after native input processing and viewport changes. The current 16 ms watchdog is a background-priority WPF `DispatcherTimer`; assess and remove its dependence on a potentially busy UI dispatcher for the recovery-critical path.
   - Cover enter/exit gameplay, menu open/close, Alt+Tab, minimize/restore, viewport visibility, resize/move, DPI changes, and multi-monitor transitions. Record Win32 clip failures instead of silently treating them as a successful lock.
   - **Acceptance:** the cursor remains hidden and confined during active gameplay, is released immediately for intentional menus/focus loss/exit, and is restored correctly after reactivation and DPI/monitor changes.

3. **Update 3 — order camera look input before click-to-build raycasts.**
   - Raw Input currently dispatches button flags before adding that same packet's mouse delta to the player-look buffer. A click that arrives with motion can therefore hit-test against the previously applied camera pose.
   - Route mouse deltas and button transitions through one ordered first-person input sequence. Publish an immutable camera/player pose sequence and make placement/break raycasts consume the pose corresponding to the input event, rather than whichever WPF snapshot happened to be applied last.
   - Cover click-while-turning, rapid flick-and-place, click immediately after recentering, hold-to-repeat while moving, and both Raw Input and fallback paths.
   - **Acceptance:** the target block and placement face match the aim at the time of the click; no first-person placement is lost or redirected because look input was still pending.

4. **Update 4 — verify player movement and collision behavior as a separate subsystem (implemented in PR #243; physical Windows runs pending).**
   - Add deterministic tests around the existing 8 ms player simulation, normalized diagonal movement at 30–240 Hz, frame-delta clamping, all six world bounds, and collision against regular blocks, 16³ microvoxels, and custom-shape occupancy, including ceiling ascent.
   - Review axis-separated collision resolution for corner sticking and inconsistent sliding. Tests cover mirrored wall faces, thin voxel walls, solid corners, and maximum configured sprint displacement. This mode is creative/fly movement: WASD moves on the yaw plane, Space ascends, Shift descends, and Ctrl sprints. There is no gravity, jumping, stepping, or crouching; preserve that control model.
   - Verify key state does not continue after focus loss, menu opening, or gameplay exit, and that returning to gameplay starts from the latest camera snapshot. The production stop/restart path uses the tested stopped-revision pose selector.
   - **Acceptance:** movement is deterministic across frame rates, cannot pass through supported collision shapes, has predictable corner/edge behavior, retains the latest camera pose across pause/re-entry, and follows the documented control model.

5. **Update 5 — add end-to-end first-person diagnostics and a Windows acceptance matrix (implemented in PR #222; physical Windows runs pending).**
   - Extend diagnostics beyond isolated mouse-delta accumulation, transition-gate rules, and lock-condition predicates. Expose the preferred and last accepted button sources, Raw Input registration/last-packet state, native capture state, last Win32 registration/clip error, current lock state, held-button mask, mirror matches/expired mirrors, recovered releases, and the camera sequence used for the last build action.
   - Add regression checks for Raw Input present/silent/unavailable cases, cross-source complete-cycle pairing, expired mirrors, native capture/release, physical-state recovery, focus/menu reset, ordered move-plus-click packets, and repeat placement/breaking.
   - Run a Windows matrix with Raw Input enabled, Raw Input button packets suppressed while mouse movement continues, forced registration failure, and the native renderer unavailable. Include quick click, hold, rapid repeated clicks, click while turning, release outside the viewport, open/close menu while held, Alt+Tab, minimize/restore, resize, DPI scaling, multi-monitor, and viewport hide/show. Keep a manual in-game check because CI compilation cannot prove physical mouse behavior.
   - **Automated acceptance:** expose the live first-person routing/lock/button/camera state, exercise source pairing, expiry, reset, ordering, capture rules, release recovery, and hold-repeat gating in standalone diagnostics, and pass the Windows build/publish checks. **Manual acceptance remains pending:** record each physical Windows matrix result separately; CI cannot mark those cases passed.

Implementation order: Updates 1–3 address input/cursor/build reliability; Update 4 is isolated movement/collision work; Update 5 supplies the regression and release gate for the preceding updates. Keep each update in its own focused branch and PR.

## In progress
## Build UX follow-up — status and remaining work

- **Already merged — Spectate / First-Person separation:** PR #238 adds the two view states and routes Spectate edits through the viewport pointer while First-Person edits use the centered crosshair. The editor tool, selected block, world, and undo history remain shared. The earlier branch-only status below has been corrected; physical Windows interaction checks are still required.
- **Already merged — Drawing plane preview:** PR #241 makes the active Drawing plane resolve from the pointer ray without requiring a voxel hit. This is not yet the full surface-offset behavior requested below: the follow-up must anchor a drawing plane one cell outside the support block's hit face so top/side drawing does not target the same block.
- **Already merged — Connected Blocks preview responsiveness:** PR #235 replaced the truncated preview plus separate full edit traversal with a shared snapshot-based component resolver, asynchronous preview work, obsolete-request cancellation, and voxel-revision validation. Because lag is still reported, profile current behavior on small/large connected components before adding another optimization; the edit must reuse the exact resolved component shown by the preview.
- **Remove the standalone 3D Blocks editor mode:** remove `3D Blocks` from the Build mode selector and editor-mode validity/layout routing. Migrate saved projects/settings that still contain `3D Blocks` to a safe general mode such as Vanilla. Preserve the 3D Block Maker, custom 3D block definitions, palette access, and already-placed custom blocks; this is a Build-mode cleanup, not removal of custom 3D-block support.
- **Surface-aware Drawing placement:** for a Drawing hit, use the hit-face normal to anchor the drawing plane in the adjacent empty cell layer (top face or any side face). Keep the current brush footprint, validity rules, and preview geometry; apply the offset only to Drawing. Verify all six face directions, edges/corners, negative coordinates, and drag/stroke continuity. Confirm the existing free-space fixed-plane preview still works.
- **Spectate undo/redo shortcuts:** expose the requested Spectate shortcuts at the window preview-key stage so they work while the viewport is active. Proposed mapping: Ctrl+U = Undo and Ctrl+Shift+U = Redo; retain Ctrl+Z/Ctrl+Y as aliases unless they conflict. Do not consume shortcuts while a text field or other editable control owns keyboard input. Route both shortcuts through the same shared undo/redo stacks used by the existing editor commands, and update the on-screen keybind guide.
- **Pinned Spectate build-click bug:** in Spectate with Pin enabled, left/right viewport clicks and drag edits must not collapse either `GuiPanel` or the Build/Blocks sidebar, change `_isPinned`, or enter First-Person. Centralize the view/menu/pin transition decision before pointer focus/capture work; test pinned/unpinned × Spectate/First-Person × left/right click/drag, including button release and focus changes. Preserve the intended unpinned click-to-enter-First-Person behavior.
- **Spectate feature-parity audit:** compare Spectate against First-Person for every supported editor action (Vanilla, Drawing, Painting, Connected Blocks, Selection, Structures, attributes, custom-block palette/maker access, undo/redo, shortcuts, and previews). List each missing action and either implement it or explicitly mark it as First-Person-only with an intentional UI explanation; do not silently make tools unavailable.
- **Acceptance gate:** add deterministic rules/tests for mode transitions, Drawing face offsets, old-mode settings migration, Spectate shortcut routing, and pinned-menu visibility. Run Windows standalone diagnostics/build/publish, then manually verify the interaction matrix in the app. Keep Connected Blocks profiling separate from correctness tests; capture elapsed time, allocations, component size, cancellations, and stale-result rejection on representative worlds.

- Exit persistence policy: normal actions commit during the session; closing the application stops new world/settings writes and cancels uncommitted chunk-file work. No final world snapshot or autosave is started on exit. The last committed manifest remains authoritative; verify close during active placement, selection, and autosave on Windows.

- Shared build view modes (requested build update 1/8; implemented in PR #238, merged 2026-12-24): `BuildViewMode` separates Spectate/editor-camera controls from First-Person/player-camera controls while retaining one shared editor tool selection, placement/break pipeline, world, and undo history. Spectate resolves build actions from the viewport pointer and does not start player movement; First-Person resolves actions from the centered crosshair and uses player movement. Source-level diagnostics are present; physical Windows UI/runtime verification and the pinned-menu regression remain open.
- Drawing preview logic (requested build update 2/8; initial plane-preview implementation merged in PR #241, 2026-12-24): when a drawing plane is active, compute the preview directly from the viewport/crosshair ray rather than requiring a separate hit on an existing voxel. Keep the same brush validity checks and preview geometry. Follow-up still required: surface-anchored Drawing should target the adjacent cell beyond the hit face (top or side), not overlap the support block; preserve the fixed-plane/empty-space preview and leave Vanilla, Painting, Structures, Selection, and Connected Blocks preview behavior unchanged. Automated axis/negative-coordinate/parallel-ray/behind-camera checks exist; Windows visual interaction checks remain pending.
- Action-driven persistence (requested build update 3/8): save GUI settings and normal world-edit actions during use; let the chunk autosave transaction include all dirty chunks in one atomic manifest commit. Hold a nested autosave batch across continuous pointer placement/break strokes until their edit queues drain, and across sliced selection Fill/Clear until the full selection completes; repeated cells and dispatcher slices release one commit request for the entire action. On application exit, disable new persistence requests and cancel any uncommitted write without a final save. Windows close/recovery validation remains pending.
- First-person movement and collision (requested build update 4/8): preserve the 8 ms creative-flight simulation and yaw-relative WASD/Space/Shift/Ctrl contract. Extend deterministic diagnostics across 30–240 Hz displacement, frame clamping, all world bounds, high-speed full-block collision, signed coordinates, thin 16³ microvoxel walls, custom-shape faces, mirrored wall sliding, and solid corners. Extract the stopped-revision camera-pose handoff rule used when gameplay pauses/restarts; reject stale poses and preserve the canonical eye/yaw/pitch and pose/input sequence. Physical Windows movement, edge/corner traversal, focus/menu/exit, and re-entry checks remain pending.

- Ray-renderer migration: completed as a hybrid pipeline. Ordinary blocks and custom 3D shapes are chunk-owned indexed meshes; only grouped 16³ microvoxel volumes use the DDA ray pass. Chunk snapshots, shared six-neighbor occupancy-halo culling, per-shape GPU sharing, instance batching, frustum culling, tested transactional paired GPU object allocation, shared-proxy VAO/VBO initialization, and context-thread resource release remain in place for microvoxels. When a mixed chunk's regular mesh commits but its DDA payload is refused by the GPU budget, keep the regular mesh resident and retry only the latest ray payload in later upload batches; newer mesh/remove/clear commands invalidate stale retries. Windows visual and large-world performance verification remains outstanding.

- Custom 3D-block lighting: implemented simplified directional shading with neutral baked sunlight and no per-block light propagation; regular terrain retains its normal sunlight and ambient-occlusion path.

- Custom 3D-block chunk meshing: implemented. Baked 16³ occupancy and per-voxel materials into cached shape quads, merged outer surfaces into the base indexed range, and staged interior surfaces in the detail range. Sparse plane rows cap temporary mask memory; detail is omitted when it exceeds the shared 65,536-quad limit. Collision and saved source data remain unchanged.

- Renderer stability: resident region ranges are reconstructed from the sorted chunk list after GPU upload/removal batches. Both indexed-triangle and grouped-microvoxel DDA draw submission validate range bounds and the identity of every resident chunk in the range, so stale in-bounds metadata that crosses into a neighboring region skips only the affected region in either pass. Incremental resident-region insert/remove bookkeeping is shared with a platform-neutral helper and stress-tested against full rebuilds; rapid chunk-boundary traversal and grid persistence still need target-hardware verification.

- Camera/frame pacing follow-up: orbit, sky animation, and first-person simulation now use an 8 ms cadence. FPS-limited render callbacks that arrive before their deadline schedule one retry at the remaining interval, preserving the cap without dropping the next redraw.


- Custom shape visibility: baked custom geometry now uses the standard chunk-level frustum and region submission path. Per-shape instance culling is retired with the old custom-shape instancing renderer; measure chunk visibility and dense mixed-scene frame times on target hardware.
- Large-world visibility candidate math: reject out-of-radius signed chunk offsets before squaring, so extreme differences between 32-bit chunk coordinates cannot overflow the 64-bit distance check and admit distant candidates. Diagnostics cover positive/negative extremes and exact radius boundaries; target-hardware traversal timing remains separate.
- Streaming render-range math: apply the same overflow-safe horizontal squared-distance check to world chunk scheduling, with vertical distance kept as a separate inclusive bound. Regressions cover opposite signed chunk-coordinate extremes, negative deltas, exact radius boundaries, and the `int.MinValue` radius edge.
- Chunk priority distance math: use exact widened squared-distance comparisons for streaming sort order and the four-chunk refresh threshold; promote signed chunk coordinates before computing double-precision center distances for edited and urgent build queues. Diagnostics cover opposite signed int limits and long.MinValue deltas.
- Large-world resident region mapping: use overflow-safe mathematical floor division for the two-chunk region key, including `int.MinValue`; keep region sorting, transforms, and removal keys consistent at signed coordinate limits. Diagnostics cover negative odd/even values, both integer extremes, and the two-chunk grouping invariant.

- Grouped microvoxel ray profiling: diagnostics now report parent volumes, ray shape batches, and proxy-vertex submissions. Capture CPU/GPU timings on target hardware; these counters describe submission work, not frame-rate improvement.

- Camera stutter follow-up: temporarily reduce render resolution to 75% while orbit input is active, then restore the configured resolution 180 ms after input stops. Defer occlusion queries until the camera view is stable, and skip them for fewer than eight render regions where query overhead is unlikely to pay back. These changes target GPU fragment and driver-query work in dense custom 3D block scenes without changing saved quality settings.


## Completed

- Background processing Step 6 (UI-thread snapshot preparation): custom baked shapes are resolved once per block definition per chunk snapshot instead of revalidating 4,096 occupancy and material entries for every placed instance. A standalone regression diagnostic verifies 4,096 repeated lookups retain one entry per block type. Implementation is complete; representative target-hardware before/after timing remains part of renderer profiling and is not inferred from this diagnostic.

- Editor ray picking now checks sparse packed occupancy against each ray's conservative chunk segment; multi-chunk AABBs scan allocated pages only, and active-stroke preview rebuilds are rate-limited. Collision occupancy diagnostics cover signed and multi-page queries.

- Grouped microvoxel ray counters: performance exports now report parent volumes, ray shape batches, and proxy vertices submitted. These are submission counters, not inferred GPU execution counts.

- Background processing Step 6 (geometry cache failure recovery): failed single-flight factories now remove their in-flight entry so later requests can retry; diagnostics verify failed builds leave no cached bytes or entries and a subsequent successful build is cached.

- Background processing Step 6 (single-flight geometry caching): concurrent chunk workers requesting the same baked shape/material configuration now share one in-flight geometry build instead of racing duplicate CPU generation; unrelated cache keys remain parallel. Added a concurrent regression check that verifies exactly one factory execution and shared immutable result publication.

- Background processing Step 6 (snapshot-preparation profiling): records the UI-thread cost of preparing immutable chunk mesh inputs and displays average/worst snapshot time alongside worker mesh timings; added phase collector diagnostics.

- Background processing Step 6 (packed custom collision masks): custom-shape collision snapshots now store 16³ occupancy in 64 `ulong` words (512 bytes per placed shape rather than 4 KiB of booleans); player simulation tests the packed bit directly.

- Background processing Step 6 (stale build publication tests): extracted the chunk generation tracker used by production admission, invalidation, cancellation/fault handling, and mesh publication; added regression checks proving superseded generations cannot publish and per-chunk versions remain isolated.

- Background processing Step 6 (thread-safe player collision snapshots): player simulation now reads atomic full-block/microvoxel occupancy maps and immutable custom-shape mask snapshots instead of querying editor-owned RLE and microvoxel dictionaries from its worker thread. World edit, removal, span, and rebuild paths maintain those snapshots; added concurrency and defensive-copy diagnostics.

- Background processing Step 6 (worker-side chunk preparation): UI-thread capture now copies immutable RLE column transitions, neighboring microvoxel coordinates, and boundary custom-shape references; mesh workers expand the 18³ occupancy halo and build micro/block occupancy sets. Added diagnostics for transition expansion, fallback columns, and cancellation.

- Background processing Step 6 (deterministic priority admission): urgent and edit-triggered chunk queues now break equal camera-distance ties by stable chunk coordinates, avoiding hash-set iteration order from deciding which equal-priority job starts first.

- Background processing Step 6 (geometry cache regression coverage): added checks for least-recently-used eviction at the 8 MiB budget, regeneration after eviction, oversized-entry bypass without disturbing retained entries, and concurrent same-key publication.

- Background processing Step 6 (mutable cache-input safety): baked-shape cache buckets now detect in-place occupancy changes, and material keys snapshot per-voxel material IDs and material names. Added regressions for mutation invalidation.

- Background processing Step 6 (baked-shape cache correctness): cache entries are now scoped to the voxel shape array and material configuration, preventing shared material buffers or changed material names from returning geometry baked for another shape/material set. Added regression checks.

- Background processing Step 6 (worker-input isolation): each chunk mesh job now receives a defensive snapshot of the material-layer lookup, so worker threads do not read the live UI-owned dictionary while resource/material mappings can be rebuilt.

- Background processing Step 6 (initial cache slice): added a bounded, thread-safe CPU geometry cache keyed by baked voxel-shape identity and a snapshot of its material-layer mapping; custom-block detail geometry reuses immutable cached vertex arrays, with regression checks for cache hits and material-key isolation.

- RLE chunk-index regression Step 6: added focused checks for vertical span splitting at section boundaries, RLE run splitting/merging, negative chunk coordinates, cross-chunk edits, and final-voxel removal/replacement.
- Binary project persistence Step 5: extracted the Brotli archive codec from the WPF window layer and added standalone round-trip, malformed archive, bounds/palette validation, and legacy JSON DTO-shape checks.
- Unified voxel data Step 4: normal RLE regions and tiny 16³ pages now share region identity, versioned dirty tracking, immutable snapshot metadata, and material/occupancy query contracts. Existing RLE autosave snapshots remain compatible.
- Unified voxel data Step 3: tiny voxels now use chunk-local 16³ pages with occupancy bitsets and compact material arrays; project and undo APIs retain stable block IDs.
- Unified voxel data Step 1 audit: documented current normal, microvoxel, custom-shape, collision, rendering, and persistence representations; defined the shared logical data contract, scale-specific storage strategy, and migration invariants in `Documentation/UnifiedVoxelData.md`.
- FPS limiting preserves fractional target rates while discarding multi-frame backlog after a slow callback, preventing brief above-cap catch-up bursts.
- GPU mesh uploads are spread across frames using adaptive count and byte budgets; oversized meshes no longer block smaller queued uploads, and chunk GPU ranges grow in place when adjacent space is free.
- Replaced the `IDictionary` compatibility wrapper with a typed `RleVoxelWorld` backed directly by `RleVoxelStorage`; editor, project, undo/redo, and export paths now use the RLE world API. The separate microvoxel layer remains isolated because it uses a different coordinate scale.
- Autosave now writes versioned per-chunk RLE span files and atomically swaps a manifest; unchanged chunks are reused, removed chunks are dropped, and legacy `autosave.json` remains readable.
- Added a Worlds library with fixed search, create/load/delete controls, per-world incremental autosaves, and ZIP import/export containing a complete binary world snapshot.
- Removed Minecraft structure export and resource-pack importing; Voxel Forge now uses its built-in block textures only.
- S4: Structure files now use a block palette and RLE runs (including compact air runs) instead of one nullable entry per cell; legacy structure files are migrated on load.
- Rendering P1-P6: shared static quad indices, an opaque no-discard interior pass, front-to-back region ordering, invalidation-driven rendering with animation redraws, back-face culling disabled after startup visibility regression; reconsider only after visual verification of generated mesh winding, and per-region model-view-projection matrices.
- Chunk visibility uses conservative region and chunk frustum bounds; camera/frustum parameters are precomputed once per frame and reused without background culling jobs or per-frame allocations.
- Region occlusion culling uses a small round-robin budget of delayed OpenGL queries; stale or unavailable results draw normally, and camera, projection, or mesh changes invalidate cached occlusion.
- Greedy block meshing groups exposed faces by atlas texture layer, face direction, plane, and sunlight bucket, allowing compatible faces from different block IDs to share quads; microvoxels retain their separate fine-grid mesher.
- Distance LOD keeps regular block geometry solid and renders microvoxel detail in a separate pass with an optional 256-block (sixteen-chunk) start with a long gradual fade capped at 15% microvoxel coverage reduction; the graphics settings include a persistent toggle for A/B testing. The microvoxel LOD fade uses a screen-space ordered Bayer pattern instead of irregular hash noise; render-distance edge fading blends toward the horizon color rather than discarding fragments, keeping block silhouettes solid. Distant texture minification blends mip levels while retaining nearest-neighbor texel sampling. Disabling LOD draws all visible microvoxel detail without the LOD cutoff; normal render-distance edge fading remains active.

## Update 7 — project-loading efficiency

- First slice: reuse the post-restoration block-ID dictionary for tint, custom-color, selected-block, favorite, and recent-block resolution. This removes repeated linear scans of the block registry during project application without changing project serialization or validation.
- Second slice: build the lookup before custom-color restoration, resolve custom-color source IDs through it, and add restored definitions to that same dictionary. Custom-texture definitions are then folded into the lookup, avoiding a second full dictionary construction.
- Third slice: report synchronous project-application elapsed time and current-thread allocated bytes after each successful load. This gives a repeatable baseline for the UI-thread restoration phase without adding per-item instrumentation.
- Fourth slice: measure file read/decompression time and worker-thread allocations separately from UI-thread project application. Successful-load status now exposes both phases, making large-file parsing costs distinguishable from restoration costs.
- Fifth slice: cache runtime microvoxel material IDs by stable block ID during project restoration, so repeated microvoxels of the same material do not perform a second registry string lookup for every cell.
- Sixth slice: successful-load diagnostics now include source file size and DTO workload counts (normal blocks, microvoxels, attributes, and custom definitions) alongside separate read/apply elapsed times and allocations. This makes small/medium/large project samples comparable without guessing their composition.
- Validation: added a Windows GitHub Actions workflow to run the standalone diagnostics, build the WPF application, and verify the 64-bit self-contained single-file publish on pushes and pull requests.
- Further work: collect small, medium, and large real-project measurements using these workload fields before changing DTO/list construction.

## Update 8 — renderer profiling and verification

- Added thread-safe geometry-cache counters for direct cache hits, newly admitted misses, coalesced in-flight requests, actual geometry factory executions, failed builds, LRU evictions, and entries bypassed by the cache-size policy. A snapshot also reports current retained bytes and entry count.
- Extended standalone regression diagnostics to verify cache counters against deterministic hit, miss, coalescing, failure, and bypass scenarios. These counters expose whether repeated custom-shape geometry is being reused without inferring performance from cache size alone.
- Exposed the same process-lifetime cache counters, retained bytes, and entry count in full and compact performance diagnostics exports so representative-scene captures can compare deltas.
- Runtime profiling and visual verification remain measurement-gated: collect representative scene results and verify all six face orientations, idle redraw behavior, and integrated-GPU frame times before changing rendering policies.
- Reduced redundant camera-driven visibility scheduling: orbit/interactive camera updates now enqueue chunk visibility work only when the camera crosses a 16-block chunk boundary. Explicit world/edit refresh paths remain unchanged.
- Changed the orbit camera dispatcher timer from 8 ms to 16 ms so WPF camera updates are coalesced at a 60 Hz cadence instead of scheduling up to 125 updates per second.

## Next

1. Windows validation passed for PR #255 head `a1fd3f20547d93ec618059df21186154c8d84742` (merged as main commit `df9c6ea16621c6078911df8046787771a70ca85c`): standalone storage/rendering diagnostics, incremental WPF build, and win-x64 single-file publish completed; repeat this workflow after subsequent source changes.
2. Use the new cache statistics together with in-game frame/worker diagnostics on representative scenes; avoid claiming a speedup until before/after measurements are available.
3. The standalone harness verifies the six indexed-voxel face winding conventions; still visually verify generated greedy and microvoxel faces in the renderer, idle redraw behavior, and integrated-GPU frame times.
4. Recheck autosave recovery after interrupted writes and dispatcher responsiveness with copied in-game diagnostics.

## Later

- Reduce project-loading allocations and review remaining chunk snapshots.
- Keep render performance stable during large edits and fast movement.
- Measure chunk-streaming queue efficiency and stale-result rejection under rapid camera movement.
- Validate single-file cleanup and integrated-GPU upload pacing on Windows.
- Keep documentation short and update this plan as priorities change.

- Camera stutter follow-up: orbit/editor camera visibility throttling now uses the same stable focus anchor as chunk streaming. Camera rotation no longer causes repeated visibility scans just because the orbit eye crosses chunk boundaries. The orbit camera coalescing timer runs at Input priority so queued mouse input is processed before camera application; rendering remains independently scheduled at Render priority.

- Camera input coalescing also covers mouse-wheel zoom. Rapid wheel deltas update the zoom target immediately but defer WPF camera application and viewport invalidation to the same 16 ms coalesced input-priority timer used for orbit rotation.


## Update 15 — stable render-distance fade

- Changed the terrain distance-fade dither from screen-space pixel coordinates to a world-space pattern projected along the dominant face plane. This keeps the dissolve threshold attached to terrain as the camera moves, reducing distant block shimmer and flicker.
- Preserved existing render-distance boundaries, fade width, texture sampling, frustum culling, and chunk submission behavior.
- Validate in-app by orbiting and translating across the render-distance boundary, including repeated chunk-boundary crossings. Check that distant blocks fade consistently and that no gaps appear between streamed chunks.
- Runtime visual confirmation is still required; CI can verify compilation and standalone diagnostics but cannot measure visual stability.


### Occlusion visibility refresh correction

- Previously occluded regions must continue receiving scheduled visibility queries. Query the region before consulting the cached occluded set, then skip its draw only while the latest completed query still reports zero visible samples.
- This allows regions exposed by changes in depth coverage to reappear without requiring camera movement or a chunk upload to invalidate the cache.
- Validate by moving an occluding wall/block out of the way while the camera remains stationary, then orbiting across region boundaries and checking that visible distant terrain returns without flicker.

- Update 16 (targeted microvoxel edits): full-block placement probes only the block's own 16³ microvoxel coordinates rather than scanning all microvoxels in its render chunk. Ordinary microvoxel edits request normal chunk-visibility maintenance without forcing a world-wide chunk-priority re-sort; occupancy-manifest changes still trigger sorting when chunks are actually added or removed. Validate dense mixed-block chunks, negative horizontal coordinates, and boundary edits.

- Update 17 (chunk snapshot preparation budget): chunk streaming now spends at most approximately 4 ms per dispatcher pass starting synchronous chunk snapshots. At least one eligible snapshot may complete even when it exceeds the budget; remaining chunks continue on subsequent streaming passes. This limits back-to-back UI-thread capture work without starving a single chunk. Validate load throughput and dispatcher/frame lateness under dense chunk streaming.

- Update 19 (complete autosave preparation measurement): the UI-thread preparation timer now includes both the RLE storage clone and project metadata DTO capture for world snapshots and manual project saves. Background serialization and file writing remain separately timed. The live RLE storage is not thread-safe, so moving the clone itself to a worker would race UI-thread edits; do not do that without introducing and validating a synchronization or immutable snapshot boundary.

- Update 18 (measurement before changing GC/autosave): diagnostics record observed GC pause durations alongside collection counts, and separately time UI-thread autosave snapshot preparation versus background serialization/file writing. `System.GC.ConserveMemory=2` and the safe snapshot boundary remain unchanged until representative runtime data demonstrates a problem. GC pause data is sampled after collection-count changes to avoid requesting full GC memory snapshots every frame.


## Update 20 — faster development builds

- The default `Build-EXE.bat` path restores incrementally and uses `dotnet build` to compile into the separate `bin/dev` folder, then launches the development apphost. This avoids the single-file bundle and compression work during normal edit/test cycles.
- `Build-EXE.bat --build-only` runs the same incremental development compile without launching the application, for CI and verification.
- `Build-EXE.bat --publish` retains the self-contained, compressed, x64 single-file output at `bin/VoxelForge.exe` for distribution. Development builds do not overwrite the published executable.
- Validation: Windows CI checks the development build path, standalone diagnostics, and the full single-file publish. Compare local elapsed times on a warm build cache; no speedup is claimed until measured on the target PC.

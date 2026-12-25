# Update Plans

## Demo 7 engine replacement — first working slice

The previous unified DDA work still retained the old world store and old editor pipelines. This milestone starts a real engine replacement rather than extending that architecture.

- **Engine world:** a separate 128×64×128 authoritative voxel volume. Occupancy is packed as 4×4×8 voxel groups in an RGBA32UI texture, with 8³ brick summaries and 64³ region summaries. Material IDs use a separate R8UI 3D texture.
- **Renderer:** one full-screen triangle and one GLSL ray traversal pass. Each pixel casts a camera ray, skips empty large regions/bricks, reads the packed occupancy bit, and shades the hit material. The active path does not initialize per-block proxies, indexed chunk meshes, the old sky/grid/particle/overlay programs, or scaled-frame presentation.
- **Editing:** editor left-click removes the hit voxel; right-click places the selected hotbar block next to the hit face; middle-click picks the hit material. These operations update the Demo 7 world directly, and revisioned snapshots are uploaded to the GPU on demand.
- **Acceptance completed in source diagnostics:** initial terrain and GPU snapshot dimensions, packed occupancy/material addressing, ray hit and face normal, place adjacent to the hit face, remove the same voxel, and restore the occupied count.
- **Still outstanding:** a real Windows/OpenGL startup and visual check on the Intel Iris Xe target; block texture atlas and richer per-material appearance; save/load and compatibility with existing project files; undo/redo; continuous drag/hold editing; and reintroducing editor features only when they are adapted to the new world API.

The first target is intentionally small: open VoxelForge into the Demo 7 terrain, aim at a block, left-click to remove it, right-click to place the selected hotbar material, and middle-click to pick a material. Do not route these actions through the legacy RLE voxel store, WPF hit-test/stroke queues, or per-chunk mesh builder.
 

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

- Unified hierarchical voxel engine migration — CPU Steps 1–4 data structures, mutation bridge, picking, collision, and persistence remain merged in PRs #265/#266. The renderer is now switched to one DDA submission path for all voxel classes: ordinary cubes, custom 3D block shapes, materialized microvoxels, and compressed microvoxel pages. The previous indexed-mesh path remains only as a disabled emergency rollback; ray-only chunk records no longer upload voxel triangles. 16³ block/custom/tiny page shapes and adaptive packed 64³ microvoxel regions share one shader, proxy mesh, instance stream, GPU budget, and residency lifecycle. Tiny-voxel proxies now span their full parent block (rather than being scaled by an extra 1/16), and LOD dissolve is restricted to tiny detail so regular terrain/custom shapes remain solid. The shader's iteration limit is derived from the selected grid size to avoid a fixed 256-iteration compile-time loop. CPU diagnostics verify that normal/custom, 16³, and 64³ voxel classes coexist in ray-only chunks. Remaining acceptance: actual Windows/OpenGL startup and shader compile on the target GPU, face/material/AO/lighting parity, save/reopen/edit/collision smoke tests, and target-GPU performance profiling.
- Unified hierarchical voxel engine — Step 4 implementation merged into `main` in PR #266 (merge commit `93e2cb59e42deefee254cd366e94b69779d34226`). Automated acceptance passed on the merged code head, while interactive Windows runtime acceptance remains open. The implementation retains the current hotfixed renderer baseline from PR #267. Editor block picking uses canonical hierarchical material/occupancy queries and 64³/8³/2³ empty-space steps. Small-block picking also skips canonical empty microvoxel 64³/8³/2³ groups, but only after confirming the aligned whole-block parent AABB is empty, so ordinary and custom parent-block surfaces cannot be skipped. Broad empty 64³ micro groups are subdivided into 8³ steps for parent checks, allowing empty parent neighbors to be skipped even when another block elsewhere in the broad group is occupied; compressed-region presence is cached once per render chunk. Regular/microvoxel picking resolves the separate canonical layers and traces custom shapes at fine 16³ occupancy through a WPF-free coordinate traversal helper. Render-chunk candidates are checked against canonical whole-block AABBs and materialized microvoxel candidate coordinates; compressed descriptor chunk bounds are clipped to a camera-centred streaming window before enumeration, with a four-chunk priority-sort travel margin, and descriptor cells are never expanded. The player simulation keeps atomic materialized-cell collision projections and queries compressed descriptors through its existing bounded callback. Selection Fill and Clear now remove compressed uniform/repeated regions by bounded descriptor subtraction before writing/removing parent blocks, clear the corresponding packed collision AABBs by visiting only intersecting collision chunks, and iterate materialized pages separately. Compressed-region render refresh also avoids enumerating the descriptor's full chunk-space extent: it intersects already-known chunks and the current bounded camera candidate window, then expands only touched face/edge/corner seam neighbors. A shared seam-overlap planner uses interval overlap across the two non-boundary axes; diagnostics cover partial overlap on all six faces, edge/corner combinations, and non-overlap. Project/reload chunk-index rebuild uses a lazy materialized-page-only iterator, avoiding both descriptor-sensitive legacy enumeration and a world-sized temporary cell list; compressed descriptor bounds remain separate render candidates. Project DTO replacement and 3D Block Maker temporary-workspace replacement now clear both cached hierarchy resolutions after the RLE and microvoxel backing stores are swapped, so picking/material queries hydrate the active world rather than stale regions; standalone diagnostics cover the two-layer cache reset. A warm-cache copy-on-write diagnostic also materializes a compressed 16³ microvoxel page inside the canonical SetVoxel backing callback and verifies the edited hierarchy value, untouched page neighbors, and remaining descriptor values without a full-region rebuild. Selection Fill/Clear now reserve their undo position before asynchronous edits and commit/discard that reservation based on actual storage changes, preserving order across interleaved edits and retaining redo for no-ops; synchronous selection presets and connected-group operations also avoid no-op undo entries. Structure-library replacement first compares the block map and microvoxel presence, so loading an identical structure does not clear/rebuild world state or consume undo history. Remote compressed selection removal explicitly refreshes chunk visibility after advancing the chunk manifest. Empty hierarchical read regions use a bounded negative cache instead of retaining empty 64³ occupancy arrays; edits and invalidation clear misses, and dirty empty regions are kept until their removal snapshot is published. Diagnostics also exercise the actual editor DDA skip routine across signed negative 2³/8³/64³ boundaries in both ray directions (including edge ties, entry time, face normals, ray-exit and trace-reach guards), verify that microvoxel hierarchy skipping is blocked by occupied whole-block parent AABBs, test custom-shape cut-out picking at negative parent coordinates and segment exits, verify whole-block parent guards and 8³ subgroups inside broad empty micro regions, camera-window clipping of world-sized compressed descriptors, and verify that post-clear uniform/repeated descriptor snapshots round-trip with the removed hole and untouched material phases preserved. Region/chunk frustum culling still runs over the resident candidate set. Selection fills/handles remain explicit world-space overlays so empty selection volumes are still visible. Remaining Step 4 acceptance includes end-to-end first-person placement/break/region selection, undo/redo and generated-world consistency, additional frustum/editor parity checks, and interactive Windows runtime validation. Placement-face selection is centralized in a deterministic dominant-axis helper used by click-to-place; standalone diagnostics cover all six faces, floor placement, signed coordinates, and X/Y/Z edge/corner tie-breaking. GitHub Actions run #2091 passed diagnostics, Windows app build, x64 single-file publish, and executable artifact upload on the final pre-merge head `ad627ceaccf466362807b7bd3f4394da50c2d925`. Step 4 is not visually/runtime accepted until the pending Windows interaction, project-reopen, collision, overlay, and performance checks are recorded.


- Exit persistence policy: normal actions commit during the session; closing the application stops new world/settings writes and cancels uncommitted chunk-file work. No final world snapshot or autosave is started on exit. The last committed manifest remains authoritative; verify close during active placement, selection, and autosave on Windows.

- Shared build view modes (requested build update 1/8; implemented in PR #238): `BuildViewMode` separates Spectate/editor-camera controls from First-Person/player-camera controls while retaining one shared editor tool selection, placement/break pipeline, world, and undo history. Spectate resolves build actions from the viewport pointer; First-Person uses the centered crosshair and player movement. Physical Windows interaction verification remains required.
- Drawing preview logic (initial plane-ray preview implemented in PR #241; adjacent-cell surface anchoring implemented in this build-UX change): active planes resolve directly from the viewport/crosshair ray and target the cell outside the support block on its top or selected side face. Keep the same brush validity checks and preview geometry; other modes retain their existing preview routing. Physical Windows visual verification remains required.
- Action-driven persistence (requested build update 3/8): save GUI settings and normal world-edit actions during use; let the chunk autosave transaction include all dirty chunks in one atomic manifest commit. Hold a nested autosave batch across continuous pointer placement/break strokes until their edit queues drain, and across sliced selection Fill/Clear until the full selection completes; repeated cells and dispatcher slices release one commit request for the entire action. On application exit, disable new persistence requests and cancel any uncommitted write without a final save. Windows close/recovery validation remains pending.
- First-person movement and collision (requested build update 4/8): preserve the 8 ms creative-flight simulation and yaw-relative WASD/Space/Shift/Ctrl contract. Extend deterministic diagnostics across 30–240 Hz displacement, frame clamping, all world bounds, high-speed full-block collision, signed coordinates, thin 16³ microvoxel walls, custom-shape faces, mirrored wall sliding, and solid corners. Extract the stopped-revision camera-pose handoff rule used when gameplay pauses/restarts; reject stale poses and preserve the canonical eye/yaw/pitch and pose/input sequence. Physical Windows movement, edge/corner traversal, focus/menu/exit, and re-entry checks remain pending.

- Ray-renderer migration: active unified DDA path for ordinary blocks, custom 3D shapes, and both tiny-voxel representations. Indexed chunk meshes are no longer submitted for voxel surfaces by default. A shared instanced proxy stream draws 16³ block/custom/page textures and packed 64³ microvoxel regions with 2³/8³ occupancy summaries. Dense tiny regions pack material IDs to 1/2/4/8 bits; empty parent cells are skipped before fine material fetches. Ray-only chunks retain region ordering and upload-budget retry semantics without allocating a legacy vertex range. The indexed mesh generator remains compiled as a disabled emergency fallback until OpenGL visual parity is accepted. CI validates CPU payloads and Windows builds/publish; actual GL shader compilation, runtime loading, material/AO/light parity, and target-GPU profiling still require a Windows GPU session.

- Custom 3D-block lighting: implemented simplified directional shading with neutral baked sunlight and no per-block light propagation; regular terrain retains its normal sunlight and ambient-occlusion path.

- Custom 3D-block chunk meshing: implemented. Baked 16³ occupancy and per-voxel materials into cached shape quads, merged outer surfaces into the base indexed range, and staged interior surfaces in the detail range. Sparse plane rows cap temporary mask memory; detail is omitted when it exceeds the shared 65,536-quad limit. Collision and saved source data remain unchanged.

- Renderer stability: resident region ranges are reconstructed from the sorted chunk list after GPU upload/removal batches. Both indexed-triangle and grouped-microvoxel DDA draw submission validate range bounds and the identity of every resident chunk in the range, so stale in-bounds metadata that crosses into a neighboring region skips only the affected region in either pass. Incremental resident-region insert/remove bookkeeping is shared with a platform-neutral helper and stress-tested against full rebuilds; rapid chunk-boundary traversal and grid persistence still need target-hardware verification.

- Camera/frame pacing follow-up: orbit, sky animation, and first-person simulation now use an 8 ms cadence. FPS-limited render callbacks that arrive before their deadline schedule one retry at the remaining interval, preserving the cap without dropping the next redraw.

- Build UX cleanup (implemented in 1.6.101): removed the standalone `3D Blocks` Build mode while preserving custom 3D block creation and definitions; legacy saved mode values normalize to Vanilla. Added Ctrl+U undo and Ctrl+Shift+U redo (Ctrl+Z/Ctrl+Y remain aliases) and protected the pinned Spectate menu during viewport build input. The Spectate feature-parity audit and Windows interaction checks remain open.
- Connected Blocks hover responsiveness (implemented in 1.6.101): coalesce pointer movement over the same block type/world revision onto one in-flight component scan, rather than cloning the full RLE world snapshot for each hovered block. Verify the current pointer still belongs to the resolved component before publishing; restart only for another component. Continue measuring large-component scan/outline time and allocations on representative worlds.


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

## Update 21 — high-volume tiny-voxel and custom-volume generation

**Status:** Steps 1–5 implemented on `plan/high-volume-microvoxel-generation`; Steps 6–7 remain. Step 5 adds stable-ID compressed-region project/autosave persistence, descriptor-aware undo/redo snapshots, and a single undo/autosave transaction scope for generation batches. The transaction scope is ready for the Generate UI, which remains Step 6.

### Goal

Provide one Generate operation for very large tiny-block fields and dense custom voxel volumes while keeping the editor responsive and CPU, RAM, and GPU use bounded. Generation must be chunk/page based and incremental. It must not synchronously create one object, undo record, mesh, draw call, or GPU resource per voxel.

The supplied example uses 4,000 × 100,000 = 400,000,000 positions. Treat 400 million as a synthetic scale target for procedural, sparse, or compressed data—not as a promise to materialize 400 million independent editable cells in RAM on every PC. Arbitrary unique per-cell materials and attributes still have a real storage cost.

### Existing VoxelForge architecture and constraints

- A custom 3D block definition is currently a fixed 16×16×16 (4,096-position) occupancy shape. `BakedBlockShape` caches its surface geometry and `BakedChunkMesher` combines custom-block surfaces into chunk meshes. Keep this representation and existing saved definitions compatible; do not expand a reusable definition into millions of world objects.
- Tiny world voxels use `MicroVoxelStorage`: allocated 16³ pages with a 512-byte occupancy bitset and a 4,096-entry `ushort` material array. At 400 million fully occupied cells, the packed occupancy + material lower bound is about 850 MB (811 MiB). The current fixed-page layout can use substantially more for awkward volume aspect ratios; object/dictionary overhead, snapshots, undo, temporary buffers, serialization, mesh data, and GPU resources are additional.
- The renderer already groups 16³ microvoxel volumes into the DDA ray pass, shares proxy geometry, culls using occupancy/visibility information, and applies GPU upload count/byte budgets. Keep that grouped path; never add one draw call or GPU object per microvoxel.
- `MemoryBudget` and `CpuWorkerScheduler` already adapt chunk admission and worker concurrency to observed CPU/RAM/GPU pressure. `PendingRayVoxelUploadQueue` coalesces pending data by chunk and retries within upload budgets.
- Existing edit and selection paths slice work across dispatcher passes and batch autosave requests. Extend those transaction boundaries instead of adding another unbounded edit queue.

### External reference reviewed: GVOX Engine

Repository: https://github.com/GabeRundlett/gvox_engine (default branch `rewrite`); the supplied video is https://www.youtube.com/watch?v=T4HtRU80o_A. Source files were inspected on the repository's `rewrite` branch. The repository root declares the MIT License; review dependency/submodule licenses separately before copying any third-party code.

Observed techniques worth evaluating:

- **Small fixed bricks:** GVOX uses 8×8×8 bricks (512 occupancy positions) inside 128×128×128 chunks. The chunk therefore has a 16×16×16 array of brick slots. Each occupancy bitmap is 512 bits (64 bytes), and empty bricks can be represented by null pointers. This is a finer allocation unit than VoxelForge's existing 16³ page.
- **Bit-packed occupancy and boundary summaries:** generation records whether any voxel is occupied and whether each of the six brick faces contains air. Neighboring brick summaries are then used to decide whether a brick is exposed. This avoids treating every voxel as an independent scene object and limits later work to relevant brick surfaces.
- **Skip uniform space early:** a conservative density min/max check can reject chunks that are entirely outside the procedural surface before per-voxel sampling. A similar conservative region test can let VoxelForge represent uniform solid/empty procedural regions without allocating 16³ pages.
- **Vectorized procedural generation:** `src/voxels/generation/generation.ispc` uses ISPC `foreach` work over packed voxel words; `generation.cpp` provides a C++ fallback. The CMake configuration disables ISPC under the Visual Studio generator, so this is not an unconditional Windows acceleration path.
- **Surface-only shading payloads:** the renderer creates packed 32-bit per-voxel shading attributes for bricks that contain occupied voxels and are exposed to neighboring air, instead of generating that shading payload for every interior brick.
- **Brick-level GPU traversal:** the renderer uploads one AABB primitive per renderable brick, with the packed occupancy bitmap and shading data in shared buffers. Vulkan ray queries first find a brick, then shader code tests the local bitmap. It does not issue an individual draw call for each voxel.

Important differences and limitations; do not copy these blindly:

- GVOX is a C++20/Vulkan/Daxa engine using hardware ray tracing and device-addressed GPU buffers. Its BLAS/AABB and ray-query shader path cannot be transplanted into VoxelForge's WPF/OpenGL 3.3 renderer without a major renderer replacement.
- The current `rewrite` branch sets `CHUNK_LEVELS = 1`; do not assume it currently provides a working multi-level LOD hierarchy.
- Its `VoxelObject` uses a dense 3D array of brick pointers for the object's bounding grid, even though individual empty bricks are null. This is not a sparse tree for arbitrarily large extents.
- `update_voxel_world` dispatches a bounded group of background tasks but then waits for the group in the update call. A task-count ceiling of 32 is not a frame-time budget and is not a model for hitch-free generation.
- `update_render_voxel_object` currently comments that it uploads all voxel data, allocates a staging buffer for the full brick set, and rebuilds the brick BLAS when dirty. That can create substantial spikes for large edits; VoxelForge should keep its existing coalesced, byte-budgeted incremental upload/retry path.
- The README explicitly says the engine is nowhere near usability. Treat it as an architectural reference and source of experiments, not a drop-in generation library or proof that 400 million independently editable voxels can be held and edited cheaply.
- `src/voxels/voxel_allocator.cpp` labels its slab allocator as temporary and completely LLM-generated. Do not port that allocator as a proven solution. Reuse the general idea of reducing allocation churn only after implementing and testing an allocator suitable for VoxelForge.

Transfer only the ideas that fit VoxelForge's data and runtime contracts: bit-packed occupancy, smaller allocation units where measured beneficial, conservative uniform-region rejection, cached boundary/exposure metadata, SIMD-friendly batch generation, and surface-scoped render preparation. Preserve VoxelForge's current save model, edit semantics, worker ownership, and OpenGL context-thread rules.

### Step-by-step implementation sequence

1. **Step 1 — generation request and preflight (implemented; pure logic only).**
   - Add immutable request fields for signed microvoxel origin, 64-bit width/height/depth, generation pattern, material ID, deterministic seed, and estimated occupancy in basis points.
   - Validate positive dimensions, signed 32-bit coordinate extents, known patterns, nonzero material IDs, and occupancy estimates before any worker or buffer is created.
   - Calculate logical positions, estimated occupied positions (rounded upward), page count at the current 16³ layout, packed occupancy/material lower bounds, and the current page-array payload upper bound with checked 64-bit arithmetic.
   - Keep this code allocation-free: preflight must not allocate pages or voxel arrays. Explicitly exclude dictionary/object overhead, snapshots, undo, worker buffers, meshes, and GPU memory from the page payload estimate.
   - Regression coverage: 16³ single page; exact page seams; signed coordinate limits; sparse/zero occupancy; a thin 400-million-position shape; invalid requests; and Int64 overflow.
   - **Acceptance:** invalid or overflowing requests fail before mutation; large requests return a deterministic estimate without allocating the requested volume. No application UI or generation is wired yet.

2. **Step 2 — adaptive region storage and copy-on-write (implemented; representation only).**
   - Preserve the existing 16³ microvoxel page API. Add immutable, bounded region descriptors for uniform-material and repeated 16³ occupancy/material patterns. Empty space is represented by absence, not an allocated empty descriptor.
   - Repeated patterns own a copied, bit-packed occupancy template and compact material-ID array. Descriptor splits share the immutable template; they do not clone it for every remainder.
   - Keep large uniform/repeated regions compressed. A cell edit, removal, or bounded block-page operation materializes only its containing 16³ page and removes that page's intersection from the descriptor. The remainder is split into at most six disjoint slabs.
   - Preserve materialized-page legacy enumeration only. Enumeration and snapshot paths that cannot represent descriptors explicitly reject compressed data rather than silently expanding, dropping, or saving incomplete contents.
   - Guard the current per-cell project serializer and dirty-page snapshot path until descriptor-aware persistence is implemented in Step 5. The new descriptor store is not yet exposed through Generate UI.
   - Keep current 16³ pages; benchmarking 8³ bricks and sparse runs remains a later measured optimization. No storage-format migration is made based solely on GVOX's brick size.
   - **Acceptance:** 400 million uniform positions remain one descriptor; repeated patterns return exact material/occupancy; one touched page transfers only its intersecting occupied cells; untouched regions remain compressed; page splits are disjoint and count-preserving; existing storage/query/collision/save diagnostics pass.

3. **Step 3 — bounded worker generation and cancellation (implemented; service contract only).**
   - Add `VolumeGenerationCoordinator` as an async batch stream. Solid requests emit one uniform descriptor; repeated custom shapes emit one repeated-pattern descriptor; hollow-shell and seeded procedural-mask requests emit fixed 16³ page batches. Fully empty/full procedural masks collapse to empty/uniform output without walking pages.
   - Bound batches to 1–64 pages. Derive the bounded channel and reservation-slot count from `MaxInFlightBytes / MaximumBatchPayloadBytes`. Reserve the worst-case page payload before allocating; hold the reservation while the consumer processes the current batch; release queued/current reservations on cancellation or early iterator disposal.
   - Use the existing `CpuWorkerScheduler` shared active-worker count and adaptive `CurrentLimit` through atomic worker admission. Record generation timing, allocation, page input, and peak concurrency separately from mesh-build telemetry.
   - Add an optional `canAdmitBatch` predicate for the host to pause new work during memory/scene pressure. It is checked before batch memory or CPU worker slots are reserved.
   - Give every request a monotonically increasing generation ID and cancellation token via `VolumeGenerationGate`. Workers check the lease between pages and before queue publication; consumers must also call `batch.IsCurrent(lease)` immediately before committing a batch to world state.
   - Workers produce immutable descriptors/page payloads only. They do not mutate world state, update WPF controls, or call OpenGL. Dispatcher commit, render preparation, and actual `MemoryBudget` callback wiring remain later integration work.
   - **Acceptance covered by diagnostics:** fixed batch sizes, byte-ceiling/backpressure, external admission pause/resume, adaptive worker ceiling, deterministic output for a seed, cancellation on supersession, queued-reservation cleanup, and empty/full procedural fast paths. UI frame-time impact still requires the later world/UI integration and Windows profiling.

4. **Step 4 — incremental render preparation and GPU upload.**
   - Reuse grouped 16³ microvoxel DDA instances and shared proxy geometry. Update only affected chunks/regions and coalesce repeated invalidations.
   - Track compact brick-level occupancy and six-face exposure summaries where they reduce work without changing the renderer's visibility rules.
   - Prepare render payloads off-thread, but perform OpenGL resource changes only on the context-owning render path. Use existing upload count/byte budgets and latest-value retry queue.
   - Keep the prior resident representation visible until its replacement is accepted; invalidate retries on a newer edit, remove, clear, or shutdown.
   - Do not introduce a per-voxel draw call, mesh object, physics object, or GPU allocation.
   - **Acceptance:** bounded upload bytes per frame; no stale payload replaces newer data; all six face orientations, ray picking, collision, and mixed regular/microvoxel chunks remain correct.

5. **Step 5 — one logical undo transaction and persistence (implemented; wired to Generate in Step 6).**
    - Persist compressed uniform/repeated descriptors using stable block IDs, never session-local material IDs. The binary .vxf version 2 archive adds a bounded descriptor section outside JSON metadata; version 1 archives remain readable. Repeated patterns store occupancy bits, a compact stable-ID palette, and palette indexes.
    - Autosave writes a versioned Brotli sidecar first, then atomically swaps the existing manifest to reference it. The prior manifest remains authoritative until the new sidecar and manifest are complete; abandoned sidecars are cleaned only after commit. Legacy manifests without a sidecar remain readable.
    - Undo/redo capture materialized microvoxels separately from immutable compressed descriptor snapshots. Restoring history clears descriptors before reconciling materialized pages, then atomically restores the target descriptor set.
    - Add a dispatcher-owned generation commit scope. The first accepted batch captures one undo snapshot and starts one autosave batch; all later batches join it. Completion closes one save transaction. Cancellation keeps already applied batches as one undoable partial operation; cancellation before the first accepted batch has no world/save side effects. Stale generation IDs are rejected before mutation.
    - Bulk descriptor restore validates bounds, non-overlap, and checked occupancy counts before publication. Single-page descriptors are validated in page buckets to avoid quadratic full-list scans for large batches.
    - **Automated coverage:** stable-ID project record round trips; binary sidecar round trips; 400-million-position uniform region retained as one descriptor; repeated material palette and signed-origin round trips; version-1 project compatibility; malformed/overlapping archive rejection; bulk page restore; multi-batch one-undo/one-autosave, stale-batch rejection, partial/no-op cancellation, and apply-failure semantics. Full in-app recovery/undo interaction with the Generate UI remains Step 6/Windows runtime acceptance.

6. **Step 6 — Generate interface and diagnostics (implemented).**
   - Add pattern/source selection, microvoxel dimensions and origin, fixed 1/16-block resolution, seed, procedural occupancy estimate, preflight estimate, bounded batch controls, Start, Cancel, and three progress stages.
   - Show logical positions, estimated occupied positions, page payload bounds, generated target chunks, renderer residency, and explicit world-coordinate/render-chunk caps.
   - Report producer queue high-water bytes, worker duration/allocations/input/concurrency, dispatcher apply time, pending GPU upload count/bytes, budget-rejected GPU allocation bytes, memory pressure, completed batches, and stale/cancelled batches.
   - Stream immutable batches through the existing dispatcher-owned one-undo/one-autosave commit scope. Cancellation and failures close the scope while retaining accepted batches as one partial undo operation.
   - Distinguish producer completion, world-data commit completion, and render-residency completion; a timed-out render phase remains pending and continues to update as uploads become resident.
   - **Acceptance implemented:** users can inspect estimates before starting, cancel safely, and track generation, commit, and rendering without moving WPF or OpenGL work onto generation workers.

7. **Step 7 — scale verification and performance tuning (automated scale coverage implemented; target-PC profiling and visual acceptance remain open).**
   - Preserve the existing deterministic coverage for dimensions, negative coordinates, page seams, uniform-to-materialized conversion, compressed storage and persistence round trips, stable material identity, one-undo transactions, cancellation, and stale-result rejection.
   - Stress 400 million logical positions as empty, uniform solid, sparse repeated-pattern, and 256-material repeated-pattern volumes. These scenarios assert exact 64-bit occupancy and bounded descriptor-sized allocation/retention without creating a dense 400-million-cell array.
   - Exercise 400-million-position copy-on-write by materializing only one intersecting 16³ page, editing one cell, and checking the remaining descriptors are disjoint and occupancy accounting remains exact.
   - Stream a multi-million-cell deterministic sparse procedural volume through the real bounded channel. Record worker allocations/input cells, pages per second, bytes per million input cells, queue high-water bytes, and maximum consumer batch-processing slice.
   - The standalone consumer-slice metric is a headless proxy, not a WPF Dispatcher measurement. The Generate panel now reports the worst individual world-commit dispatcher slice as well as the cumulative apply time. GPU upload bytes/frame and overall frame-time impact must still be captured on representative target hardware.
   - Complete the Windows in-app matrix: six-face appearance and seams with neighboring world content; ray picking; collision; save/reload; page materialization and edits; undo/redo; cancellation; and recovery after interrupted autosave.
   - **Acceptance:** automated tests show exact 64-bit accounting, descriptor-sized retained storage, bounded in-flight bytes, released worker/reservation resources, and no per-voxel scene objects. Do not claim target-PC performance or visual acceptance until measured on target hardware.

### Current implementation notes

- Added `Core/World/VolumeGenerationPreflight.cs`: immutable request validation and allocation-free 64-bit estimates.
- Added `Core/World/MicroVoxelRegionStore.cs`: immutable uniform/repeated descriptors, exact occupancy queries, non-overlapping region storage, and one-page copy-on-write with disjoint remainder splitting.
- Integrated compressed descriptors into `MicroVoxelStorage`. Logical Count is 64-bit; legacy page enumeration rejects compressed descriptors rather than silently dropping or expanding them. Project DTO capture stores only materialized microcells plus stable-ID descriptors.
- Updated whole-parent microvoxel break/custom-shape checks to query/materialize one bounded page.
- Added `Core/World/VolumeGenerationCoordinator.cs`: deterministic solid/repeated/hollow-shell/procedural-mask output, bounded channel batches, byte reservations, shared adaptive CPU worker admission, external pressure pause, generation IDs, cancellation, stale-result checks, and separate generation metrics.
- Added `Tests/VolumeGenerationPreflightDiagnostics.cs`, `Tests/MicroVoxelRegionStoreDiagnostics.cs`, and `Tests/VolumeGenerationCoordinatorDiagnostics.cs` covering preflight, compression/COW, batch/memory bounds, pressure admission, deterministic masks, worker limits, and cancellation cleanup.
- Added `Core/Rendering/MicroVoxelRayPayloadBuilder.cs`: converts each affected compressed descriptor into one renderer-owned 16³ DDA instance per occupied parent page, caches one translated full-page template per descriptor, merges disjoint partial descriptors, and snapshots material-layer mappings before worker execution. The existing shared proxy geometry, render-thread OpenGL upload, per-frame count/byte budgets, latest-value retry queue, and chunk-version invalidation path are reused.
- Compressed region bounds now contribute render-chunk manifest keys; adding a region invalidates only its affected chunks. Immutable descriptor-array publication lets render and player-simulation readers query stable region snapshots. Collision uses early-exit descriptor intersection; a single-cell copy-on-write edit promotes the remaining cells in that 16³ page into the existing chunk index and collision bitset.
- Added `Tests/MicroVoxelRayPayloadDiagnostics.cs` for a 4,096-page render chunk sharing one shape, partial-page merge, repeated-pattern phase/material mapping, negative coordinates, six boundary-face samples, and cancellation. Player movement diagnostics now include a compressed microvoxel wall. Existing page-storage, retry-queue, and stale-build tests remain enabled.
- Added Core/World/MicroVoxelRegionPersistenceCodec.cs and MicroVoxelRegionPersistenceBinaryCodec.cs: stable block-ID archive records, compact binary pattern palettes, bounded/cancellable sidecar streams, and versioned VXMR autosave sidecars. Binary .vxf version 2 stores descriptors outside JSON metadata and continues to read version 1.
- Integrated compressed-region save/load into ProjectData; autosave commits a sidecar before atomically publishing the manifest reference. Legacy materialized tiny cells remain supported. The saved representation never expands compressed regions into per-cell JSON.
- Added compressed descriptor snapshots to undo/redo. A generation commit scope captures undo once, batches autosave through the existing gate, rejects stale generations, and keeps completed batches as one undoable partial operation on cancellation.
- Added a host world-commit adapter that atomically appends descriptor/page batches, requests autosave, and invalidates only intersecting render chunks and the necessary boundary halo. Step 6 adds the Generate UI and producer-to-dispatcher loop over this adapter.
- Optimized bulk descriptor replacement/restore with single-page buckets and added diagnostics for a 4,096-page restore, 400-million uniform-region round trip, repeated palette/phase round trips, malformed archives, v1 compatibility, and transaction/cancellation semantics.
- **Windows verification:** Step 6 PR #262 passed standalone diagnostics, WPF development build, win-x64 single-file publish, and executable artifact upload. Manual Generate-driven save/reopen/recovery, undo/redo, six-face visuals, and target-hardware measurements remain runtime acceptance work.
- Added `Tests/VolumeGenerationScaleDiagnostics.cs`: 400-million-position empty/solid/sparse-repeated/256-material scenarios, bounded allocation and retained-heap checks, large-region one-page copy-on-write accounting, and bounded multi-million-cell sparse streaming telemetry. Wired into the standalone diagnostics entry point. The headless consumer slice is explicitly not reported as dispatcher latency.


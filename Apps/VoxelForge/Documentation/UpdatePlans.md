# Update Plans

## In progress

- Ray-renderer migration: the OpenGL 3.3 DDA pass currently owns chunks containing only regular full cubes. Chunk snapshots, GPU shape sharing, instance batching, frustum culling, and context-thread resource release are integrated. Custom 3D shapes, microvoxels, and any mixed chunk still use the established indexed/instanced mesh path because the ray shader does not yet preserve their complete material/UV and transparency behavior. Do not remove the legacy path until those cases and selection/lighting behavior have equivalent coverage. Ray-specific GPU allocations now preflight the shared memory budget and fall back to the packed mesh when they cannot fit. Windows visual and large-world performance verification remains outstanding.

- Custom 3D-block lighting: use neutral baked sunlight and no per-block light propagation for custom-block mesh vertices. The detail pass uses a minimal ambient-plus-directional shader path while retaining normal direction, texture color, atmosphere, and distance LOD; regular terrain keeps its existing lighting path.

- Custom 3D-block chunk meshing: replace per-shape instance batches with chunk-owned indexed geometry. Keep outer faces in the base LOD range and append interior microvoxel detail after other chunk detail; retain per-material atlas layers, simple directional face shading, hidden-face culling, and collision/source data. Omit staged detail if adding it would exceed the shared 65,536-quad index limit.

- Renderer stability: resident region ranges are reconstructed from the sorted chunk list after GPU upload/removal batches. Draw submission validates every region range before indexing the resident list, so stale metadata skips the affected region instead of terminating the render callback. Verify rapid chunk-boundary traversal and grid persistence on target hardware.

- Camera/frame pacing follow-up: orbit, sky animation, and first-person simulation now use an 8 ms cadence. FPS-limited render callbacks that arrive before their deadline schedule one retry at the remaining interval, preserving the cap without dropping the next redraw.

- Step 6 UI-thread snapshot preparation: custom baked shapes are now resolved once per block definition per chunk snapshot, rather than revalidating 4,096 occupancy bytes and material inputs for every placed instance. A regression diagnostic exercises 4,096 repeated lookups and verifies one retained entry per block type.

- Step 7 custom 3D-block visibility: conservative per-shape-batch bounds are now tested against the camera frustum before instanced draw submission. Next, validate culling behavior and measure batch/instance submission changes in representative scenes; do not infer frame-rate gains from submission counters alone.

- Step 8 custom 3D-block render profiling: initial per-frame custom instance, instanced batch, and indexed vertex-reference counters are implemented. Expand repeatable normal/custom/mixed workload benchmarks and capture GPU/CPU frame timings on target hardware.

- Camera stutter follow-up: temporarily reduce render resolution to 75% while orbit input is active, then restore the configured resolution 180 ms after input stops. Defer occlusion queries until the camera view is stable, and skip them for fewer than eight render regions where query overhead is unlikely to pay back. These changes target GPU fragment and driver-query work in dense custom 3D block scenes without changing saved quality settings.


## Completed

- Step 8 (custom 3D-block instancing counters): the renderer now reports custom detail instances submitted, instanced draw batches, and indexed vertex references for the last frame in performance exports. These are submission counters, not inferred GPU execution counts.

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
- Runtime profiling and visual verification remain measurement-gated: collect representative scene results and verify all six face orientations, idle redraw behavior, and integrated-GPU frame times before changing rendering policies.
- Reduced redundant camera-driven visibility scheduling: orbit/interactive camera updates now enqueue chunk visibility work only when the camera crosses a 16-block chunk boundary. Explicit world/edit refresh paths remain unchanged.
- Changed the orbit camera dispatcher timer from 8 ms to 16 ms so WPF camera updates are coalesced at a 60 Hz cadence instead of scheduling up to 125 updates per second.

## Next

1. Run the standalone tests and Windows single-file publish workflow; the local environment does not provide the Windows/.NET runtime needed to verify them here.
2. Use the new cache statistics together with in-game frame/worker diagnostics on representative scenes; avoid claiming a speedup until before/after measurements are available.
3. Visually verify generated greedy and microvoxel face windings, idle redraw behavior, and integrated-GPU frame times.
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

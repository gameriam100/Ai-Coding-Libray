# VoxelForge rewrite review

Source version: 1.7.1  
Source commit: `82107c3fe8321cb6318d0f9a5cfbe828abd9c433`  
Review branch: `voxelForge-rewrite`

## Step 3 — slowdown review

No live FPS or GPU profile was available from the target PC. The following are source-level candidates, not confirmed causes.

1. **Region preparation on every drawn frame.** `DrawChunks` copies the resident-region list, sorts it front-to-back, and updates cave visibility. It then checks chunk visibility within regions and checks it again while preparing draw batches. This is a high-priority camera-motion profiling target when many chunks are resident.
2. **Chunk snapshot work before worker handoff.** `QueueChunkBuildCore` captures RLE spans, material/shape data, sunlight heights, occupancy transitions, light sources, and boundary custom shapes before starting the mesh worker. The project already times snapshot preparation separately. Large builds or sunlight-covered regions may put pressure on the UI thread.
3. **Grid preparation and upload.** The renderer requests grid/floor/void preparation from the current build focus and records request, build, and upload counts. Compare stable camera movement with focus-boundary crossings; orbit camera motion should not move the grid anchor by itself.
4. **Block drawing has two paths.** Regular and far chunk meshes are grouped by region and submitted through multi-draw calls. Complex shapes and microvoxels use the ray-volume path. These must be profiled separately; one path's result does not prove the other is fast.
5. **Diagnostics are partly bounded.** Frame samples use fixed-size circular buffers. GPU timer queries are enabled during the explicit benchmark, and OS resource sampling runs once per second during that benchmark. The source does not show continuous GPU-engine polling during normal play.

## Step 4 — optimization inventory

| System | Where it lives | What it does | Initial status |
|---|---|---|---|
| RLE world storage | `Core/World/RleVoxelStorage.cs` | Stores vertical block runs in indexed columns; also supports snapshots and undo-friendly copying. | Keep; backed by tests. |
| Hierarchical occupancy | `Core/World/HierarchicalVoxelWorldStore.cs` and `HierarchicalVoxelChunk.cs` | Provides 64³ regions with 8³/2³ occupancy steps for fast empty-space checks. | Review duplication with legacy stores; migration is still hybrid. |
| Greedy block meshing | `Core/Rendering/BinaryGreedyMesher.cs` and `Features/World/ChunkBuildQueue.cs` | Combines matching block faces and removes hidden faces before upload. | Keep; measure output and build time. |
| Custom-shape mesh baking | `Features/Blocks/BakedChunkMesher.cs` | Builds reusable meshes for supported custom shapes. | Keep; separate from ordinary blocks. |
| Ray-volume rendering | `Features/Rendering/VoxelOpenGlRenderer.RayShader.cs` and ray chunk helpers | Draws complex shapes/microvoxels through grouped ray data instead of ordinary triangles. | Measure GPU cost and visual coverage before changing. |
| Chunk/region batching | `Features/Rendering/RendererRegionCulling.cs` | Groups chunk meshes and submits multi-draw batches per region. | Keep batching; profile region traversal. |
| Frustum/cave visibility | `Features/Rendering/RendererRegionCulling.cs` | Skips chunks outside the view or hidden behind sealed geometry. | Needs camera-motion measurement; do not remove blindly. |
| Far chunk LOD | `Features/Rendering/VoxelOpenGlRenderer.FarChunks.cs` and far-region helpers | Uses simplified chunk meshes farther away and transitions between detail levels. | Measure GPU savings against CPU, memory, and upload cost. |
| Lighting volumes | `Core/Rendering` and `Features/World/ChunkBuildQueue.cs` | Builds and uploads local light data for blocks and custom geometry. | Measure; preserve visual and six-face shading correctness. |
| Grid cache | `Features/Rendering` and `Core/Rendering/RenderPreparationWorker.cs` | Reuses grid geometry around the build focus and prepares changes away from the draw path. | Keep the focus anchor; profile edge changes. |
| Demand rendering/frame pacing | `Core/Performance/FramePacing.cs` and `Platform/Rendering/OpenTkRenderHost.cs` | Avoids continuous redraw while idle and schedules active frames. | Keep; frame pacing has regression tests. |
| Adaptive resolution/distance | `Core/Performance/FramePacing.cs` and render controllers | Reduces work when measured GPU/CPU time misses the budget. | Measure separately; verify image quality and stability. |
| GPU memory budget | `Core/World/MemoryBudget.cs` and renderer upload/eviction files | Limits allocations and protects active-view chunks when memory is scarce. | Keep safety rules; test pressure behavior. |
| CPU worker scheduling | `Core/Performance/CpuWorkerScheduler.cs` | Changes background mesh concurrency based on backlog and frame/UI headroom. | Keep safety limits; verify overhead and response. |
| Input handoff and pointer lock | `Core/Concurrency`, `Controllers`, and `Platform/Rendering` | Passes mouse input safely and keeps the first-person cursor locked. | Keep reliability fixes; not a rendering optimization. |
| Diagnostics and reports | `Diagnostics`, `Debug`, and `Tests` | Collects timings, resource use, event logs, and regression results. | Keep; simplify presentation later. |

## Step 5 — initial classification

**Keep unless a measured test proves otherwise:** RLE save/world storage, hidden-face and greedy meshing, indexed chunk meshes, region multi-draw batching, worker-based mesh building, bounded build/upload queues, demand rendering, frame pacing, GPU memory safety, pointer-lock recovery, and regression checks.

**Measure before deciding:** region sorting and visibility checks, cave culling, far LOD transitions, ray-volume drawing, sunlight/AO work, grid preparation, adaptive render scale/distance, and automatic worker tuning. These features can save GPU work while adding CPU, memory, or upload costs.

**Potentially overlapping data systems:** the hierarchical world store currently sits beside the established RLE and compressed microvoxel stores as a lazy read/write-through layer. Do not remove either side until persistence, edits, undo, selection, collision, and rendering all use one verified source of truth.

**Not yet proven unused:** no optimization is classified as unused or harmful from source alone. A full call-site and target-hardware comparison is required before removing it.

## Step 6 gate

Do not remove the planned 75% yet. First capture the same in-game benchmark at least twice on the target PC. Then test one optimization group at a time and compare frame intervals, CPU/GPU time, allocations, draw calls, uploads, memory, and visual correctness.

## Current step status

- Step 1: complete — backup and rewrite branches exist.
- Step 2: CI/test/publish baseline recorded; target-PC FPS/GPU/memory measurements still missing.
- Step 3: source-level candidates identified; interactive grid-edge, camera, and large-world tests remain.
- Step 4: initial optimization inventory recorded.
- Step 5: initial keep/measure/overlap classification recorded.
- Step 6: waiting for a target-PC baseline; no performance features removed.
- Step 7: started a clearer folder layout while preserving the native app structure.
- Step 8: moved the first-person pointer-lock controller into `Controllers/`; no class or namespace changes.
- Step 9: renamed `Features/Building/` to `Features/Blocks/` (43 files); updated test includes and guide references.
- Step 10: the existing partial-class split is retained. A broader controller/engine/UI separation is still open.
- Step 11: rendering paths were reviewed, but block drawing code has not been rewritten.
- Step 12: renderer/grid/snapshot costs are identified for profiling; no performance improvement is claimed.
- Step 13: the hierarchical store and legacy RLE/microvoxel adapters remain unchanged until a full migration can be validated.
- Step 14: created `Debug/` for event logs and the shared issue history.
- Step 15: issue tracking now links input/window, world/rendering, and rendering/world failures.
- Step 16: added issue-history regression tests for ordering, capacity, snapshot isolation, clearing, and concurrent writes.
- Step 17: cross-feature failure links are in place for the first three integration points; broader feature coverage remains open.
- Step 18: copied diagnostics now include recent feature issues; the full report layout has not been simplified.
- Step 19: completed the first set of safe incremental moves; broader feature moves remain.
- Step 20: not started; final performance comparison requires a target-PC baseline and a completed rewrite build.

The latest Windows CI run must pass against the final `Features/Blocks/` rename before that move is treated as build-verified.

This review is source analysis, not a claim that runtime performance improved.

## Complete engine rewrite — initial implementation

The previous incremental-refactor direction is superseded by the standalone engine project. The legacy app remains available as the working reference.

- Step 5: started — `Engine/VoxelForge.Engine.csproj` is an independent `net10.0` library. The WPF app excludes its source; the standalone tests reference the project. The app host interface is still to be built.
- Step 6: started — the new `Engine/World` area and project boundary exist. Editing, meshing, streaming, rendering, collision, and runtime modules remain to be added.
- Step 7: started — the first canonical material-grid store is implemented with sparse 16³ chunks. It is not yet the final cell format because custom block shapes and microvoxel descriptors need a unified payload.
- Step 8: implemented in the foundation — chunks retain revision numbers even after becoming empty; batch edits increment each affected chunk once; immutable snapshots can be checked against the live revision ledger.
- Steps 9–20: not yet implemented in the new engine.

New foundation diagnostics cover signed coordinate boundaries, cross-chunk batch edits, last-write-wins edits, no-op edits, snapshot isolation, stale result rejection, empty-chunk revision retention, and concurrent writes. The tests are included in the standalone test project; a Windows CI result for this new project is still pending.

See `Documentation/EngineRewriteCompatibility.md` for legacy systems that must be replaced or adapted and the custom-shape/microvoxel data-model blocker. No legacy renderer or world store has been connected to the replacement engine.

## Updated model-to-chunk streaming plan

The previous per-chunk far-LOD plan is superseded by the user's latest direction. Distant areas are represented by bounded 3D model tiles. As the player approaches, the engine materializes the relevant 16³ editable chunks from the same authoritative region source. Model tiles remain visible while conversion runs and are replaced only when chunks, local meshes, and collision are ready.

The model mesh is not the source of truth. The canonical region payload/generation recipe plus edit journal must preserve exact materials, custom 3D block occupancy, microvoxels, and metadata. Do not voxelize the simplified GPU model as the only way to recover editable data.

Interaction is finite: remove all infinite-range paths and start with a hard maximum of 4 world blocks for both mining and placing. ModelOnly and PreparingChunks regions reject selection and edits at the engine transaction layer. Start chunk preparation at least one 16-block chunk before the player can reach that interaction boundary.

The representation manager owns ModelOnly, PreparingChunks, EditableChunks, and ReturningToModel transitions with hysteresis. Render distance, culling, collision residency, memory/eviction, and GPU upload budgets all use this same ownership state. Chunks may return to model representation only after edits are committed and the updated model is ready.

## Far model visual-cost plan

The far-rendering plan now includes three low-end GPU measures, owned by the shared model/chunk distance manager:

1. **Shadows:** distant model tiles and distant chunks do not cast shadows. Restrict shadow-map work to the close gameplay ring.
2. **Shaders and textures:** far representations use simple lighting without expensive specular or extra material passes, a small shared material set, and progressively lower-resolution texture mips. Preserve near-quality materials.
3. **Outer edge:** blend far model silhouettes into sky-matched atmospheric fog. Use a small residency hysteresis buffer so models are prepared just inside the configured render edge and retained slightly beyond it before unload. Fog keeps the visible limit unchanged.

These are plan requirements, not implemented or measured optimizations yet. Validate GPU shadow cost, material state changes, mip selection, fog seams, and edge flicker on the target PC after the model-to-chunk pipeline exists.


## Engine rewrite implementation pass — current status

Added to the standalone engine:
- Canonical voxel cells for empty, solid, and custom-shape blocks.
- Immutable custom-shape descriptors with 16³ occupancy, optional per-cell material indices, and material palettes.
- Immutable uniform and repeated-pattern microvoxel region descriptors, owned by 16³ block chunks at 256³ microvoxel coordinates.
- Chunk and 2³-chunk model-tile revision tracking; boundary edits invalidate adjacent chunk meshes and any affected model-tile revisions.
- Immutable 3×3×3 chunk meshing snapshots, including empty-neighbor revision stamps so later neighbor insertion invalidates a running build.
- Sparse model-region snapshots containing only materialized source chunks.
- Bounded background model-build coordinator with a builder contract, CPU geometry validation, stale-result rejection, and host-consumed ready/failure queues.
- Region representation manager with hysteresis, source-revision job tokens, model/chunk visibility ownership, and a fixed finite edit reach.
- World edit transaction service that checks every target region and range before atomically applying a multi-edit transaction.

Regression coverage has been wired for canonical payloads, signed coordinates, region snapshot invalidation, boundary dependencies, conversion transitions, stale work, finite edit reach, model-only edit refusal, batch atomicity, and stale background model builds.

Remaining compatibility blockers:
- The current material cell/descriptor store is now richer, but it still needs persistent region serialization, generation recipes, edit journal/undo, and stable asset metadata before it can replace existing project storage.
- The model-build coordinator currently depends on an injected `IRegionModelBuilder`; a production builder for ordinary blocks, custom shapes, and microvoxels is not implemented.
- Chunk materialization is not yet a separate bounded cache/service; canonical source and live chunk residency are not fully separated.
- The new engine is not connected to WPF/OpenTK or the player's edit tools.


## Initial far model geometry implementation

The replacement now has an injected model-build worker pipeline plus a default CPU builder for ordinary solid blocks. It removes hidden faces within a tile and across adjacent chunk/tile boundaries using eight core chunk snapshots and 24 six-face halo snapshots. Results are revision-checked before they enter a bounded ready queue; an emptied region produces an explicit empty model result so deleted geometry can be removed safely.

The initial builder deliberately throws a clear unsupported-payload error when a tile contains custom 3D shapes or microvoxels. It does not approximate those features as cubes or silently omit them. Those two geometry paths, GPU upload/rendering, and real residency/cache integration remain open. The model path is therefore functional for standard solid blocks only at this stage.


## Resource-aware render-distance governor

Added a controller that does not increase the GPU allocation ceiling. It reserves GPU and RAM headroom, reserves estimated capacity for nearby chunks, rate-limits far model admissions according to remaining resources and frame pacing, separately rate-limits nearby chunk materialization, and applies temporary exponential backoff after GPU allocation refusals. It also divides the existing per-frame upload cap into near and far shares.

Both the far model coordinator and nearby chunk materialization coordinator require one-use admissions. Ready/pending revision tracking prevents repeated model/chunk work from building up while results wait for installation.

**Important limitation:** the replacement renderer has not yet been connected to real GPU telemetry or to the actual render-distance radius setting. The controller and queue policies are implemented, but this does not yet fix disappearing chunks in the existing game window. The legacy GPU allocator/eviction/handle path remains a separate system until the new renderer is built and hosted.


## Merged checkpoint validation

PR #308 and the validation follow-up PR #309 are merged to `main`. Windows workflow #2600 passed all standalone diagnostics, the 64-bit single-file publish, and artifact upload. The run includes the corrected region-boundary/edit-batch fixtures, explicit representation-policy defaults, and the resource-governor tests.

This confirms the standalone engine foundation builds and its current regression suite passes. It does **not** confirm in-game rendering or fix the reported disappearing chunks: the new engine still needs a production renderer, live GPU telemetry, actual render-radius application, GPU resource retention/rollback, and integration into the game window. Workflow #2601 is checking the post-merge main commit.

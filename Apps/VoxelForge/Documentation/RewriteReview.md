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
| Custom-shape mesh baking | `Features/Building/BakedChunkMesher.cs` | Builds reusable meshes for supported custom shapes. | Keep; separate from ordinary blocks. |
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
- Steps 7–10: folder/job organization is being started incrementally. Large folder moves remain.
- Steps 11–13: rendering and world-data review started; changes are gated on profiling and compatibility checks.
- Step 14: Debug folder established for feature logs and bounded issue history.
- Step 15: initial cross-feature issue tracker now records input, world-build, and rendering failures together.
- Step 16: added a regression suite for issue attribution, capacity, ordering, snapshots, and concurrent writes.
- Step 17: initial cross-feature links cover input/window, world/rendering, and rendering/world failures; broader feature combinations remain.
- Step 18: copied diagnostics now include recent issues in plain language; report layout can be simplified further.
- Step 19: incremental file moves are the chosen migration method.
- Step 20: comparison remains blocked until the target-PC baseline and rewritten build exist.

This review is source analysis, not a claim that runtime performance improved.

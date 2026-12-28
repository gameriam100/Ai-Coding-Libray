# Renderer

OpenGL 3.3. A frame is drawn only when the picture can have changed: every content path must publish a snapshot or raise `IVoxelRenderBackend.Invalidated`.

## A 16^3 chunk

Built off-thread (`ChunkBuildQueue`) into one `IndexedChunkMesh`:

- **Mesh**: plain blocks (`BinaryGreedyMesher`) and custom shapes (`BakedChunkMesher`): shapes of at most 24 quads always, the chunk's complex ones too while all of them stay within a budget by hardware tier (512 / 1024 / 1536 quads).
- **Ray volume**: the other complex shapes and microvoxels (`RayChunkAssembler`). `RayVolumeTraversal` is the CPU reference of the shader.
- **Light**: an 18^3 RG8 volume (sun, block light) with soft corners.
- **Connectivity**: which faces see each other, for cave culling.
- **Far data**: full cubes, plus per partial cell its bounds, a 4x4x4 mask and, with several materials, a material per sub-cell.

### Ray drawing

- Each 4x4x4 group of cells has a tight proxy box (joined when that adds little empty space). Content in a cavity without a way out (flood fill over the chunk plus one cell) is only drawn while the camera is inside that cavity.
- A ray skips 64, 16, 4 or 2 microvoxels of empty space; the 2^3 test reads the 128-bit word group it already has. Shapes with small or solid bounds (slabs, pillars) are clipped to them on entry, a filled box is a hit at once. That test lives in a second compile of the shader, used only for chunks that have such a shape.
- Measured and left out: a per-voxel distance field (8x the memory, not faster) and a mask of completely full 4^3 blocks (no gain).

## Far chunk LODs

Beyond the hardware-adjusted switch distance, each 16^3 chunk builds and owns its own far meshes (VoxelOpenGlRenderer.FarChunks). The 32^3 region remains only a visibility, transform, lighting-slot, and draw-batching group; it is not a mesh owner.

- **No cross-chunk mesh merging:** FarRegionMesher.BuildChunkLod receives exactly one FarChunk. It does not read neighboring chunk data or cull faces against another chunk. Every generated vertex stays inside its owning 16^3 chunk bounds, including negative world coordinates. Boundary faces remain present, so rebuilding or evicting a neighbor cannot erase this chunk's faces.
- **Nearby rendering:** chunks inside the LOD switch distance keep their existing full-detail mesh and ray-volume path. The far mesh is prepared independently and cross-fades per chunk only after its upload succeeds.
- **Far-only residency:** a chunk whose nearby mesh has zero visible faces but whose FarChunk data is non-empty remains in the resident-chunk list. This is required because its independent far mesh can still have boundary faces; it is not discarded as an empty chunk.
- **Three far levels:** ordinary full blocks are drawn individually at level 1, as one cube per 2x2x2 blocks at level 2, and one cube per 4x4x4 blocks at level 3. Custom shapes use progressively coarser 8x8x8, 4x4x4, and 2x2x2 proxies where the source data supports them. Coarse cell widths divide 16, so none can straddle a chunk boundary.
- **Per-chunk transitions:** each chunk has its own revision, build job, three mesh ranges, retry state, and LevelSwap. A stale worker result cannot publish over a newer chunk snapshot. Region-level grouping does not combine geometry or revisions.
- **Adaptive distance:** the starting switch distance is hardware-tier adjusted. Live MemoryBudget.Pressure and vertex-buffer utilization then move simplification closer: high/critical pressure and 70%, 80%, or 90% vertex-buffer utilization progressively increase LOD aggressiveness. The adaptive threshold keeps a 48-block floor when the configured base is at least 48 blocks, and never exceeds that base; hysteresis prevents rapid level oscillation.
- **No-hole replacement:** a replacement uploads to a distinct range. The old far mesh remains allocated until the new upload succeeds. Full-detail chunks keep their original mesh. Chunks with an outgoing triangle or ray representation keep it until replacement succeeds. If a chunk has no outgoing form, it first establishes the smallest 3D level (level 3) before refining. A far-only chunk's temporary fallback range is released only after its own far mesh finishes the transition. If GPU capacity is unavailable during replacement, the current representation remains drawable and retries wait for a revision or capacity change.
- **Per-chunk GPU relief:** under vertex-buffer pressure, the farthest eligible chunk's far LOD allocations can be released independently. Its original full-detail or far-only fallback mesh remains resident and is drawn instead. The freed chunk is not immediately rebuilt into the same pressure.
- **Ray content:** ray volumes are faded or suppressed per chunk as that chunk's far mesh takes over. A neighboring chunk's LOD transition does not change this chunk's ray state.

## The 1.6 look

Defaults draw faces as 1.6 did; keep it that way.

- **Textures**: nearest, level 0, no anisotropy at any distance. "Smooth far textures" (off) adds mip levels and anisotropy.
- **Brightness** (`FaceShading`, `Shade`): face light times orientation is rounded in 1.6's seven steps, then multiplied by the smooth exposure from the light volume.
- **Inside a block**: faces of a custom shape that are not on the block border (`PackedVoxelVertex.InnerFace`) take 0.72 + 0.28 * sun, without light or tint, meshed, ray traced and on level 1. Microvoxels are lit like cubes.
- **Mirroring**: microvoxel textures are mirrored on the bottom, west and north faces (`RayChunkVolume.MicroFlag`); custom shapes are not.
- **Haze**: only with "Far fade". While it is off the sky keeps 1.6's gradient across the horizon.

## Atlas replacement

Atlas layout changes are staged against a cloned `AtlasLayoutRegistry`. The render thread builds a complete replacement texture array in a temporary GL texture and reserves that temporary allocation against `MemoryBudget`. It publishes the replacement only after storage and every layer upload succeed. A failed allocation keeps the previous texture and its matching layer map; the application commits staged layer assignments and remeshes only after the upload callback reports success. Failed attempts are rate-limited before retrying.

## Edge dots

With `Optimizations.EdgeDots` the last 16 blocks of the render distance dissolve in a world-anchored 4x4 dot pattern (the 1.6 look); with "Far fade" on as well, the haze is limited to 0.45 so the dots stay visible. `discard` exists only in the second block program (`VF_DOTS`), used for regions that touch this band or are cross-fading, so the other regions keep early depth testing. Ray volumes use the same test (`Dissolved`).

## GPU memory

`MemoryBudget.GpuLimitBytes` bounds buffer and texture growth. When a chunk or a far mesh does not fit (or the driver reports out of memory), `GpuRoom` names what gives way, one victim per retry: first far meshes kept for regions drawn from their chunks, then cached chunks, then whole far regions (their chunks and meshes), then regions with full chunks. Regions go outermost ring first, within a ring those behind the camera first; a victim that would free nothing of what ran out stays. **GPU eviction cannot remove a chunk intersecting the configured active render distance.** A whole region is protected if any of its eight chunks overlaps that view, and this guard uses the latest camera focus rather than the upload's original focus snapshot. Adaptive shortening of the current drawn distance does not weaken this protection. With no eligible distant victim left, the incoming chunk or region is refused and `GpuViewCap` lowers the view to just inside what was dropped, not below 3 chunks; the cap resets when the view distance is changed or the world is reloaded. A far mesh keeps its old range until its new one has a place; a region that also has full chunks evicts nothing for it and tries again when something was freed. Each candidate is measured once per search: the mesh cache changes under the render thread. Driver limits are written to `%LOCALAPPDATA%\VoxelForge\renderer.log` at start.

## Streaming and RAM

The RAM setting bounds what streaming can free again: meshes, light and ray data, uploads and snapshots, on CPU and GPU (`ChunkCost`). The process size never gates loading; only the PC's free memory and driver refusals do, as a safety net.

Order (`StreamingPolicy.Priority`): chunks within 3 of the camera, then those in view, then the rest, each nearest first, counting the position about one second ahead. Uploads use the same order. Near chunks always load. A chunk that does not fit replaces worse loaded ones; when one in view still does not fit, `StreamingDistance` shortens the view in steps (never below 3), shows "Memory: N chunks", and grows it back when the next ring fits. `GpuViewCap` (see GPU memory) grows back the same way, when the next ring (vertex bytes per resident chunk, far meshes included) fits in what is free now, inside the vertex buffer and the budget, with a tenth of the budget to spare. Light slots and ray pools must have room too (`GpuRoom.SlotsFit`: free slots plus the layers the budget can still add, at the share the resident chunks take; ray pools count only chunks built in full, since far-only ones carry no ray data; after a ring that did not hold, a slot for every such chunk of the ring in the pool that ran out), because they cannot use what is free in the vertex buffer. Lifting either cap is a step of its own with the same wait and checks, for what comes without a cap: the ring kept beyond the view and the whole vertical distance. Until that fits, the cap stays at the requested distance, where no such ring is loaded. Neither cap grows before everything inside it is loaded.

While a slow machine draws less than the view distance (speed cap), chunks more than one chunk beyond the drawn distance (`DrawnDistance`) load after all others and only when nothing else is on its way, one every 50 ms (`StreamingPolicy.IsHidden`).

A finished chunk that leaves the view keeps its meshes (`ChunkMeshCache`, oldest dropped first), so walking back builds nothing. The cache gets at most an eighth of the RAM setting and of the GPU limit, only what the wanted chunks leave free, and nothing while memory limits the view or the GPU budget is over 80 % used. Edits, remeshing and a full GPU drop cached chunks first. The 2D view draws all that is loaded and keeps none.

Loading leaves slack in the managed heap. Once streaming is done and the view has rested, one compacting collection gives it back (`HeapTrim`, only for heaps up to 384 MB of live data).

## Frame pacing

`OpenTkRenderHost` draws only on demand. Each frame is timed with two GL timestamps (uploads included); the rules live in `Core/Performance`.

- **GPU limit** (`GpuBudget`): the host waits for the frame's fence, then starts the next one no sooner than `gpu / 0.6` after it. Without timestamps the wall time to the fence counts. A CPU stall inside a frame can count in part, which errs on the safe side.
- **Resolution** (`ResolutionController`, Auto): while frames keep coming the scale steps down until the GPU time fits its share of the frame; a drifting sky has its own controller and rate. A single change, and the picture after things settle, are drawn in full.
- **Distance** (`DrawDistanceController`): only when the lowest resolution (or the CPU) cannot hold 25 fps, less distance is drawn, never under 48 blocks past the focus. Loaded chunks stay; haze follows. While the CPU alone keeps the distance cut, resolution may rise again.
- **Sharp upscale**: a picture smaller than the window is enlarged by a contrast-adaptive filter.

## Limits

- Far boxes of multi-material custom shapes use a 16x16 top, bottom and side picture baked into the atlas (`FarShapePicture`); cells merged from several sources, loose microvoxels and shapes that no longer fit the atlas use their most common material.
- GLSL: ASCII only, loop bounds from uniforms (Intel).

## Credits

- The two-level ray traversal and the 4x4x2 RGBA32UI bit layout follow Demo 7 and [DeadlockCode/voxel_ray_traversal](https://github.com/DeadlockCode/voxel_ray_traversal) (MIT or Apache-2.0).
- The greedy mesher is adapted from [cgerikj/binary-greedy-meshing](https://github.com/cgerikj/binary-greedy-meshing) (MIT; notice kept in `Core/Rendering/BinaryGreedyMesher.cs`).
- The sharp upscale is adapted from [AMD FidelityFX CAS](https://github.com/GPUOpen-Effects/FidelityFX-CAS) (MIT; notice kept in `Features/Rendering/RendererPresentation.cs`).

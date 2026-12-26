# Renderer

OpenGL 3.3. A frame is drawn only when the picture can have changed: every content path must publish a snapshot or raise `IVoxelRenderBackend.Invalidated`.

## A 16^3 chunk

Built off-thread (`ChunkBuildQueue`) into one `IndexedChunkMesh`:

- **Mesh**: plain blocks (`BinaryGreedyMesher`) and simple custom shapes (`BakedChunkMesher`, at most 24 quads).
- **Ray volume**: complex shapes and microvoxels (`RayChunkAssembler`). All visible volumes are one instanced draw. `RayVolumeTraversal` is the CPU reference of the shader.
- **Light**: an 18^3 RG8 volume (sun, block light) with soft corners.
- **Connectivity**: which faces see each other, for cave culling.
- **Far data**: full cubes plus one box per partial cell.

## Far regions

Beyond about 16 pixels per block (up to 160 blocks, scaled by hardware tier, never under 48) a 32^3 region is one mesh built from its chunks' far data (`FarRegionMesher`). A region draws its chunks or its far mesh, never both, and keeps its chunks until the mesh is ready. Setting: "Far detail LOD". Off in the 2D view.

## GPU memory

`MemoryBudget.GpuLimitBytes` bounds buffer and texture growth. When a chunk does not fit (or the driver reports out of memory) the farthest chunks are dropped, the incoming one if nothing is farther, and `GpuViewCap` lowers the view distance. The cap resets when the view distance is changed or the world is reloaded. Driver limits are written to `%LOCALAPPDATA%\VoxelForge\renderer.log` at start.

## Frame pacing

`OpenTkRenderHost` draws only on demand. Each frame is timed with two GL timestamps (uploads included); the rules live in `Core/Performance`.

- **GPU limit** (`GpuBudget`): the host waits for the frame's fence, then starts the next one no sooner than `gpu / 0.6` after it. Without timestamps the wall time to the fence counts. A CPU stall inside a frame can count in part, which errs on the safe side.
- **Resolution** (`ResolutionController`, Auto): while frames keep coming the scale steps down until the GPU time fits its share of the frame; a drifting sky has its own controller and rate. A single change, and the picture after things settle, are drawn in full.
- **Distance** (`DrawDistanceController`): only when the lowest resolution (or the CPU) cannot hold 25 fps, less distance is drawn, never under 48 blocks past the focus. Loaded chunks stay; haze follows.
- **Sharp upscale**: a picture smaller than the window is enlarged by a contrast-adaptive filter.

## Limits

- Far boxes of multi-material custom shapes use a 16x16 top, bottom and side picture baked into the atlas (`FarShapePicture`); cells merged from several sources, loose microvoxels and shapes that no longer fit the atlas use their most common material.
- GLSL: ASCII only, loop bounds from uniforms (Intel).

## Credits

- The two-level ray traversal and the 4x4x2 RGBA32UI bit layout follow Demo 7 and [DeadlockCode/voxel_ray_traversal](https://github.com/DeadlockCode/voxel_ray_traversal) (MIT or Apache-2.0).
- The greedy mesher is adapted from [cgerikj/binary-greedy-meshing](https://github.com/cgerikj/binary-greedy-meshing) (MIT; notice kept in `Core/Rendering/BinaryGreedyMesher.cs`).
- The sharp upscale is adapted from [AMD FidelityFX CAS](https://github.com/GPUOpen-Effects/FidelityFX-CAS) (MIT; notice kept in `Features/Rendering/RendererPresentation.cs`).

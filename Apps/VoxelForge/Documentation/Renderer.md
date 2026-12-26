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

`MemoryBudget.GpuLimitBytes` bounds buffer and texture growth. When a chunk does not fit (or the driver reports out of memory) the farthest chunks are dropped (those behind the camera first), the incoming one if nothing is farther, and `GpuViewCap` lowers the view distance, not below 3 chunks. The cap resets when the view distance is changed or the world is reloaded. Driver limits are written to `%LOCALAPPDATA%\VoxelForge\renderer.log` at start.

## Streaming and RAM

The RAM setting bounds what streaming can free again: meshes, light and ray data, uploads and snapshots, on CPU and GPU (`ChunkCost`). The process size never gates loading; only the PC's free memory and driver refusals do, as a safety net.

Order (`StreamingPolicy.Priority`): chunks within 3 of the camera, then those in view, then the rest, each nearest first, counting the position about one second ahead. Uploads use the same order. Near chunks always load. A chunk that does not fit replaces worse loaded ones; when one in view still does not fit, `StreamingDistance` shortens the view in steps (never below 3), shows "Memory: N chunks", and grows it back when the next ring fits.

A finished chunk that leaves the view keeps its meshes (`ChunkMeshCache`, oldest dropped first), so walking back builds nothing. The cache gets at most an eighth of the RAM setting and of the GPU limit, only what the wanted chunks leave free, and nothing while memory limits the view or the GPU budget is over 80 % used. Edits, remeshing and a full GPU drop cached chunks first.

Loading leaves slack in the managed heap. Once streaming is done and the view has rested, one compacting collection gives it back (`HeapTrim`, only for heaps up to 384 MB of live data).

## Limits

- Far boxes of multi-material custom shapes use a 16x16 top, bottom and side picture baked into the atlas (`FarShapePicture`); cells merged from several sources, loose microvoxels and shapes that no longer fit the atlas use their most common material.
- GLSL: ASCII only, loop bounds from uniforms (Intel).

## Credits

- The two-level ray traversal and the 4x4x2 RGBA32UI bit layout follow Demo 7 and [DeadlockCode/voxel_ray_traversal](https://github.com/DeadlockCode/voxel_ray_traversal) (MIT or Apache-2.0).
- The greedy mesher is adapted from [cgerikj/binary-greedy-meshing](https://github.com/cgerikj/binary-greedy-meshing) (MIT; notice kept in `Core/Rendering/BinaryGreedyMesher.cs`).

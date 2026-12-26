# Renderer

OpenGL 3.3. A frame is drawn only when the picture can have changed: every content path must publish a snapshot or raise `IVoxelRenderBackend.Invalidated`.

## A 16^3 chunk

Built off-thread (`ChunkBuildQueue`) into one `IndexedChunkMesh`:

- **Mesh**: plain blocks (`BinaryGreedyMesher`) and custom shapes (`BakedChunkMesher`): shapes of at most 24 quads always, the chunk's complex ones too while all of them stay within a budget by hardware tier (512 / 1024 / 1536 quads).
- **Ray volume**: the other complex shapes and microvoxels (`RayChunkAssembler`). `RayVolumeTraversal` is the CPU reference of the shader.
- **Light**: an 18^3 RG8 volume (sun, block light) with soft corners.
- **Connectivity**: which faces see each other, for cave culling.
- **Far data**: full cubes plus one box per partial cell.

### Ray drawing

- Each 4x4x4 group of cells has a tight proxy box (joined when that adds little empty space). Content in a cavity without a way out (flood fill over the chunk plus one cell) is only drawn while the camera is inside that cavity.
- A ray skips 64, 16, 4 or 2 microvoxels of empty space; the 2^3 test reads the 128-bit word group it already has. Shapes with small or solid bounds (slabs, pillars) are clipped to them on entry, a filled box is a hit at once. That test lives in a second compile of the shader, used only for chunks that have such a shape.
- Measured and left out: a per-voxel distance field (8x the memory, not faster) and a mask of completely full 4^3 blocks (no gain).

## Far regions

Beyond about 16 pixels per block (up to 160 blocks, scaled by hardware tier, never under 48) a 32^3 region is one mesh built from its chunks' far data (`FarRegionMesher`). A region draws its chunks or its far mesh, never both, and keeps its chunks until the mesh is ready. Setting: "Far detail LOD". Off in the 2D view.

## GPU memory

`MemoryBudget.GpuLimitBytes` bounds buffer and texture growth. When a chunk does not fit (or the driver reports out of memory) the farthest chunks are dropped, the incoming one if nothing is farther, and `GpuViewCap` lowers the view distance. The cap resets when the view distance is changed or the world is reloaded. Driver limits are written to `%LOCALAPPDATA%\VoxelForge\renderer.log` at start.

## Limits

- Far boxes of multi-material custom shapes use a 16x16 top, bottom and side picture baked into the atlas (`FarShapePicture`); cells merged from several sources, loose microvoxels and shapes that no longer fit the atlas use their most common material.
- GLSL: ASCII only, loop bounds from uniforms (Intel).

## Credits

- The two-level ray traversal and the 4x4x2 RGBA32UI bit layout follow Demo 7 and [DeadlockCode/voxel_ray_traversal](https://github.com/DeadlockCode/voxel_ray_traversal) (MIT or Apache-2.0).
- The greedy mesher is adapted from [cgerikj/binary-greedy-meshing](https://github.com/cgerikj/binary-greedy-meshing) (MIT; notice kept in `Core/Rendering/BinaryGreedyMesher.cs`).

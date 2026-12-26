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

Beyond about 16 pixels per block (up to 160 blocks, scaled by hardware tier, never under 48) a 32^3 region is one mesh built from its chunks' far data (`FarRegionMesher`). A region draws its chunks or its far mesh and keeps what it shows until the next mesh is ready. Setting: "Far detail LOD". Off in the 2D view.

Three levels (`RegionLod`, `LevelSwap`):

| Level | From | Content |
| --- | --- | --- |
| 1 | switch distance | Full blocks; custom shapes as 4x4x4 cubes (`FarShapeMask`, a cell is full when half filled). Over `ShapeQuadBudget` quads the region uses one box per shape. |
| 2 | 6x | One cube per 2x2x2 blocks. |
| 3 | 12x | One cube per 4x4x4 blocks. |

Coarse cubes take the material of the top blocks. Rows one block wide keep their tight bounds, small loose parts are dropped, and faces on a region border are removed only behind a solid area.

A change of level cross-fades for 250 ms: the two forms use complementary dots (`RegionFade`), frames are requested while it runs.

## Edge dots

With `Optimizations.EdgeDots` the last 16 blocks of the render distance dissolve in a world-anchored 4x4 dot pattern (the 1.6 look) and the haze is limited to 0.45 so the dots stay visible. `discard` exists only in the second block program (`VF_DOTS`), used for regions that touch this band or are cross-fading, so the other regions keep early depth testing. Ray volumes use the same test (`Dissolved`).

## GPU memory

`MemoryBudget.GpuLimitBytes` bounds buffer and texture growth. When a chunk does not fit (or the driver reports out of memory) the farthest chunks are dropped, the incoming one if nothing is farther, and `GpuViewCap` lowers the view distance. The cap resets when the view distance is changed or the world is reloaded. Driver limits are written to `%LOCALAPPDATA%\VoxelForge\renderer.log` at start.

## Limits

- Far boxes of multi-material custom shapes use a 16x16 top, bottom and side picture baked into the atlas (`FarShapePicture`); cells merged from several sources, loose microvoxels and shapes that no longer fit the atlas use their most common material.
- GLSL: ASCII only, loop bounds from uniforms (Intel).

## Credits

- The two-level ray traversal and the 4x4x2 RGBA32UI bit layout follow Demo 7 and [DeadlockCode/voxel_ray_traversal](https://github.com/DeadlockCode/voxel_ray_traversal) (MIT or Apache-2.0).
- The greedy mesher is adapted from [cgerikj/binary-greedy-meshing](https://github.com/cgerikj/binary-greedy-meshing) (MIT; notice kept in `Core/Rendering/BinaryGreedyMesher.cs`).

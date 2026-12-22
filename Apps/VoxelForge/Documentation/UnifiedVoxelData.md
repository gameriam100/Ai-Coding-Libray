# Unified Voxel Data — Step 1 Audit

## Purpose

Establish one logical voxel/material model for normal blocks, tiny blocks, and custom 3D block assets before changing meshing, rendering, or collision. This is an architecture audit and migration specification; it deliberately does not change runtime storage or serialized data.

## Current implementation verified on `main`

| Layer | Current representation | Observed behavior / constraint |
|---|---|---|
| Normal world blocks | `RleVoxelWorld` over `RleVoxelStorage` | Sparse column-oriented RLE storage; runtime material/type IDs are `ushort`; world coordinates are whole-block `Cell` coordinates. |
| Tiny world blocks | `MicroVoxelStorage` | Chunk-local 16³ pages; each page uses a 512-byte occupancy bitset and a 4096-entry `ushort` material array. Coordinates remain 1/16 of a normal block. `_smallCellsByChunk` remains the render-chunk index. |
| Custom 3D block definition | `bool[4096]` occupancy on `BlockDefinition.CustomShapeVoxels` | Fixed 16³ occupancy mask. `BakedBlockShape` derives cached surface quads and edge masks from the bool array. The placed parent block supplies the material/texture layer. |
| Normal collision occupancy | `CollisionOccupancyMap` | Sparse 16³ chunk bitsets (64 64-bit words per chunk); stores occupancy only, not material. |
| Tiny collision | Mixed-grid queries in the microvoxel mesher and player/world paths | Must preserve micro-coordinate precision and distinguish tiny occupancy from the parent full-block occupancy. |
| Rendering input | Whole-block spans/snapshots plus separate tiny-cell snapshots | Both eventually feed a shared render-chunk build, but normal greedy meshing, baked custom-shape meshing, and tiny-grid meshing remain separate paths. |
| Persistence | Normal blocks use RLE chunk spans; tiny voxels are a separate layer | Existing project/undo/autosave behavior and compatibility must be preserved during migration. |

## Problems this audit identifies

1. Tiny world voxels use compact chunk-local pages. A page is allocated only when a 16³ micro-region is occupied; within an allocated page, occupancy is tracked separately from material values.
2. Normal and micro data have separate chunk indexes and snapshot/build inputs, increasing duplicated bookkeeping and making invalidation easy to get wrong.
3. The custom 3D shape asset is occupancy-only and uses its parent block's material. That is a valid compact asset representation, but it is not the same thing as a placed tiny-voxel field with independently selectable materials.
4. `CollisionOccupancyMap` is a good bitset primitive for whole-cell occupancy, but it does not yet express a shared multi-resolution occupancy contract.
5. Forcing every scale into the same physical compression format would be counterproductive: vertical RLE is effective for normal world columns, while a 16³/32³ microchunk palette plus occupancy bitset is a better fit for dense tiny-voxel regions.

## Target logical model

Use one shared material registry and one common logical voxel-data contract, with scale-specific storage backends:

- **Material registry:** canonical stable block/material ID mapped to the existing block definition, texture layers, transparency/render flags, and collision flags. Runtime storage uses compact numeric IDs; serialized data continues to use stable block IDs.
- **Voxel address:** integer coordinates plus an explicit resolution/scale. Whole-block and 1/16-block coordinates must never be silently mixed. Conversion to/from world-space units is centralized and tested, including negative coordinates.
- **Voxel storage contract:** query material/occupancy, write/remove, enumerate changed regions, capture immutable region snapshots, and expose per-region version/dirty state.
- **Normal storage backend:** retain the existing RLE column storage initially; it already provides compact spans and established save/undo/autosave behavior.
- **Micro storage backend:** replace per-voxel `BlockDefinition` references with compact material IDs and chunk-local palette/bitset or sparse-run storage selected by measured occupancy. Keep micro-coordinate precision.
- **Custom 3D asset:** retain a compact 16³ occupancy shape and a material reference/ID. Treat it as reusable immutable shape data, not 4096 world entities. Do not expand it into individual physics objects.
- **Shared services:** common material lookup, coordinate conversion, dirty-region/version semantics, snapshots, and occupancy queries. Rendering and collision can then consume the same logical data contract while using scale-appropriate algorithms.

## Migration invariants

- Existing worlds, projects, autosaves, structures, undo/redo, and custom-block definitions remain readable.
- No change to the existing 16³ custom shape indexing or 1/16 micro-coordinate convention.
- Negative coordinates must use floor division/modulo consistently.
- A full-size block continues to own/replace its 16³ microvoxel volume.
- Material/texture identity, all six face orientations, transparency, lighting, and top/bottom texture selection remain unchanged.
- No per-voxel renderer, entity, or physics object is introduced.
- Do not change meshing or GPU behavior as part of this data-model step.

## Shared region contract — Step 4

- `VoxelRegionKey` identifies a region with an explicit resolution, so whole-block regions and 16³ microvoxel pages cannot collide even when their integer coordinates match.
- `VoxelRegionChangeTracker` owns dirty/version semantics for both storage backends. A snapshot acknowledgement only clears the exact captured version; edits made after capture remain dirty.
- Both backends expose immutable payload snapshots through `VoxelRegionSnapshot<T>`, while the normal backend retains its existing `RleChunkSnapshot` adapter for autosave compatibility.
- `IVoxelMaterialLookup<TCoordinate>` provides the same material/occupancy query contract for whole-block and microvoxel coordinates. The physical storage, coordinate precision, and meshing algorithms remain separate.
- Tiny-page changes, removals, and clears now invalidate the matching micro region. Normal RLE edits continue to invalidate their existing 32×256×32 region sections through the shared tracker.
- Regression checks cover resolution isolation, version increments, stale snapshot acknowledgement, and independent tracker cloning.

## Step 1 exit criteria

- Current representations and ownership boundaries are documented.
- A shared logical contract and storage migration path are defined.
- Serialization and coordinate invariants are explicit.
- The next implementation change can be isolated to shared material IDs and microvoxel storage, without simultaneously rewriting meshing, rendering, or collision.

## Next implementation slice

Completed in Step 3: tiny voxel storage now uses 16³ pages, occupancy bitsets, and `ushort` material arrays. The dictionary-compatible access surface keeps render/edit/save/undo call sites stable. Next, consolidate region snapshots and dirty/version tracking.

# Engine rewrite compatibility

The replacement engine is being built beside the current app. The current renderer and world systems remain active until the new pipeline reaches feature parity.

## Systems that must be replaced or adapted

| Existing system | Compatibility with the replacement | Required action |
|---|---|---|
| RLE plus hierarchical write-through storage | The hierarchy is a cache/write-through layer over RLE and microvoxel backends. It does not satisfy the new single region-source contract. | Import existing projects through a one-time compatibility adapter. The new region source becomes the sole live authority; retire old stores after verified migration. |
| Microvoxel storage and compressed regions | Existing microvoxels carry per-cell materials and compressed uniform/repeated descriptors. | Preserve these in the canonical region payload and edit journal. Do not retain a second live microvoxel authority. |
| Legacy chunk build queue | Its snapshot input is coupled to the old RLE, custom-shape, and lighting stores. | Replace with separate revisioned background jobs for far model generation, near chunk materialization, chunk meshing, and collision preparation. |
| Legacy near/far chunk renderer | Existing far LOD ownership conflicts with model-only distant regions and editable near chunks. | Replace with one representation-state manager: ModelOnly, PreparingChunks, EditableChunks, ReturningToModel. One owner per region. |
| Region/cave culling and render caches | Existing culling is tied to old region and far-chunk draw lists. | Rebuild culling around bounded model tiles and individually owned editable chunks. Reuse only tested algorithms that respect the new ownership states. |
| GPU/RAM budgets and eviction | Existing resource rules assume legacy resident chunks and far-region meshes. | Use one budget manager for model tiles, materialized chunks, meshes, and colliders. Protect the edit area and chunk warm-up ring from eviction. |
| Far shadow, material, and edge effects | Legacy rendering features can schedule shadows, shader variants, texture bindings, and distance fades independently of model/chunk ownership. | Replace with distance-tiered render policy: only the close gameplay ring casts shadows; far representations use shared simple materials, lower texture mips, and no expensive specular/extra passes. Fog controls the visible edge while a small residency hysteresis buffer prevents pop-in. |
| Collision occupancy projection | Existing projection reads legacy stores and may cover more data than the new edit residency. | Rebuild collision from canonical region data for nearby/prepared chunks. A model-only region is not editable block collision authority. |
| Placement, mining, selection, undo, and project save/load | Existing paths are coupled to MainWindow and old stores; long/infinite reach may bypass the representation state. | Route every edit through engine transactions, enforce the 4-world-block maximum in the engine, and reject ModelOnly/PreparingChunks targets. Preserve import/export with explicit adapters. |

## Data-model blocker to resolve before feature migration

The first engine foundation uses one `ushort` material ID per grid cell. That is enough to validate chunk addressing, batch edits, snapshots, and revision invalidation. It is **not** yet a complete replacement for the existing data model:

- Custom 3D blocks can carry a 16³ occupancy shape and per-cell material indices.
- Microvoxels can be stored individually or as compressed repeated/uniform regions.
- Existing world/project data also has descriptors and metadata that must survive save/load and undo.

Before connecting the new store to the player-facing app, define an immutable canonical cell payload and asset/descriptor ownership that can represent ordinary blocks, custom shapes, and microvoxel detail without creating parallel authorities. The material-only store is a tested foundation, not a feature-complete migration format.

## Canonical source and model/chunk conversion

The authoritative region source holds all information needed to regenerate the exact world: voxel/material payload, custom-shape occupancy, microvoxel descriptors, procedural generation inputs, asset references, and committed edits. Distant 3D model tiles and nearby 16³ chunks are disposable derived representations of this source. Never reconstruct editable data from simplified GPU triangles.

When a region approaches the player's activation radius, generate its editable chunks, local meshes, and collision from immutable source snapshots on background workers. Keep the model visible and edits disabled until the required chunk state is ready, then atomically transfer ownership. On departure, commit edits to the source, build the current model tile, and release chunk resources only after the model is ready.

## Interaction and render-distance rules

The initial hard mining and placement maximum is 4 world blocks; there is no infinite-range mode. Range checks and representation-state checks run in the engine transaction path, not only in pointer/UI code. ModelOnly and PreparingChunks regions never accept block selection, mining, or placement. Start conversion at least one full chunk before the edit boundary, with separate enter/exit thresholds to prevent thrashing.

Render distance applies horizontally and vertically to model tiles and editable chunks. Only the local edit/collision area plus a warm-up ring is materialized as chunks. Farther areas remain model-only. One shared manager controls representation ownership, render distance, streaming priority, culling, memory budgets, upload limits, and eviction.

Every derived result records its source revisions and may publish only if they still match. Changes invalidate the affected chunk, boundary neighbors where required, and only the model tile(s) covering changed source data. No synchronous conversion or model rebuild may run in input/draw callbacks.


## Far rendering quality rules

- Far model tiles and distant chunks are not shadow casters. Limit shadow-map rendering to the close gameplay ring and use the same distance/representation manager that controls model-to-chunk ownership.
- Far representations use a lightweight shader/material variant: basic lighting, no expensive specular response, no additional material passes, and a small shared material set to reduce state changes.
- Select lower-resolution texture mips as distance increases. Keep near materials and texture quality unchanged.
- Blend the outer model silhouettes into atmospheric fog matched to the sky/horizon. Fog is purely visual and must not affect canonical data, edit reach, collision, or model/chunk conversion.
- Load/refresh model tiles just inside the configured edge and retain them slightly beyond it before unloading. Fog keeps the visible distance at the configured limit; hysteresis only stabilizes residency.
- Do not introduce separate shadow distance, fog distance, or model residency controllers. All derive from the shared render-distance/representation policy.


## Additional replacement modules now present

- `VoxelCellPayload.cs` defines compact ordinary/custom-shape cells, immutable 16³ shape descriptors with material palettes, and uniform/repeated microvoxel descriptors owned by a block chunk.
- `VoxelWorldStore` snapshots now preserve shape descriptors and microvoxel payloads; source changes advance chunk and 2³-chunk model-tile revisions.
- Boundary edits report affected neighboring chunks and invalidate adjacent model tiles when a 2-chunk tile border is crossed. Chunk meshing snapshots capture the full 3×3×3 revision neighborhood.
- `RegionModelBuildCoordinator` runs an injected CPU model builder on a bounded worker queue, validates immutable output geometry, rejects stale results, and leaves GPU upload to the host.
- `RegionRepresentationManager` owns the four model/chunk states and the hysteresis policy. `WorldEditService` checks edit distance and editable ownership under the same transition lock before committing edits atomically.

These modules are engine foundations only. The production model builder, storage serialization/edit journal, chunk materialization worker, near renderer, collision builder, and application host are still required.


## Initial far model builder limitation

The replacement's first `VoxelRegionModelBuilder` builds ordinary solid-block geometry with visible-face removal. It reads the 2×2×2 tile interior and six-face boundary snapshots, so internal faces are removed across chunk and tile edges. It fails the build explicitly when custom-shape descriptors or microvoxel regions are present. The existing valid model must remain visible on this failure; do not substitute a cube or discard detail. Custom-shape and microvoxel model meshing must be implemented and tested before the new far renderer can be considered feature-complete.


## GPU pressure and render-distance speed

The replacement now has a `RenderDistanceBudgetController`. It accepts GPU/RAM budget and resident use, pending uploads, estimated near/far resource costs, allocation-refusal counts, and average frame time. It does not modify or increase the configured GPU limit. It keeps a protected reserve, admits distant model tiles at a resource- and frame-time-dependent rate, gives nearby chunk materialization its own priority/rate, and limits per-frame near/far upload bytes to the existing configured cap. A GPU allocation refusal triggers a temporary increasing backoff; a failed upload must leave the previous valid representation active.

The model and chunk queues require one-use resource admissions, have bounded work/result capacity, and avoid duplicate builds while a current result is awaiting installation. The live telemetry adapter, actual render-radius cap, GPU resource install/rollback, and integration with the renderer are not implemented yet. Do not describe the current engine code as having fixed the legacy disappearing-chunk symptom until those paths are connected and tested on the target GPU.

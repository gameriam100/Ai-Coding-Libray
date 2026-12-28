# Engine rewrite compatibility

The replacement engine is being built beside the current app. The current renderer and world systems remain active until the new pipeline reaches feature parity.

## Systems that must be replaced or adapted

| Existing system | Compatibility with the replacement | Required action |
|---|---|---|
| `RleVoxelStorage` plus `HierarchicalVoxelWorldStore` | The hierarchy is a lazy cache/write-through layer over the RLE and microvoxel stores. It is not the new engine's one independent source of truth. | Keep current persistence working during the transition. Later import/export through an adapter; do not make the old stores live authorities inside the new engine. |
| `MicroVoxelStorage` and compressed microvoxel regions | These carry per-cell detail and large compressed descriptors that a plain material ID cannot represent. | Define a canonical voxel-cell payload before migrating custom 3D blocks and microvoxels. |
| `ChunkBuildQueue` | It prepares legacy RLE, shape, lighting, occupancy, and boundary data before worker meshing. That input contract is tied to the current world stores. | Replace its input with immutable snapshots from the new store. Keep heavy preparation and meshing off input/render threads. |
| Current near-chunk and far-chunk renderer | Its far-chunk LOD ownership, draw lists, and transitions are coupled to legacy region resources. Runtime merged clusters would add a second competing owner and can create rebuild/upload spikes. | Replace with one per-chunk representation manager. Each chunk keeps its own mesh/LOD resource and can be culled/evicted independently. Do not merge chunk geometry at runtime as the default path. |
| Region/cave culling and render caches | These are coupled to legacy region and far-chunk draw lists. | Rebuild a simple two-stage culler: small spatial groups for broad-phase rejection, then per-chunk distance/frustum tests. Grouping never merges geometry or owns visibility of a member chunk. Port advanced occlusion only after measurement. |
| GPU eviction and upload budgets | Current protection rules refer to legacy chunk and far-region resources. | Rebase budgets on independent per-chunk mesh/LOD handles. Preserve active-view protection and bounded per-frame upload budgets; do not require cluster rebuilds for normal edits. |
| Collision occupancy projection | The current projection reads the legacy world/hierarchy. | Rebuild collision data as derived data from the new authoritative store. It must never become another world-data authority. |
| Placement, selection, undo, and project save/load | Several paths are coupled to MainWindow and the old stores. | Preserve behavior, but route new edits through engine transactions. Use explicit save/import/export adapters during migration. |

## Data-model blocker to resolve before feature migration

The first engine foundation uses one `ushort` material ID per grid cell. That is enough to validate chunk addressing, batch edits, snapshots, and revision invalidation. It is **not** yet a complete replacement for the existing data model:

- Custom 3D blocks can carry a 16³ occupancy shape and per-cell material indices.
- Microvoxels can be stored individually or as compressed repeated/uniform regions.
- Existing world/project data also has descriptors and metadata that must survive save/load and undo.

Before connecting the new store to the player-facing app, define an immutable canonical cell payload and asset/descriptor ownership that can represent ordinary blocks, custom shapes, and microvoxel detail without creating parallel authorities. The material-only store is a tested foundation, not a feature-complete migration format.

## Integration rule

Every derived system must identify the exact source chunk revisions it consumed. An edit updates the authoritative store first, invalidates the edited chunk's mesh/collision and only the boundary-neighbor meshes that need it, then marks that chunk's distant LOD cache stale. Jobs run from immutable snapshots. A result may publish only if all recorded source revisions still match. Do not rebuild a group mesh because one chunk changed. Render distance, per-chunk LOD transitions, culling, GPU budgets, and eviction use the same per-chunk representation ownership map.


## Rendering decision — updated

The replacement uses **per-chunk mesh ownership at every distance**. It does not runtime-merge distant chunks into 2³/4³ geometry by default. Spatial groups may hold bounds for broad-phase visibility and streaming priority only.

Draw-call pressure is handled by batching draw submissions by pass/material while retaining per-chunk index ranges and bounds. A batch must not make its member chunks inseparable for edits, culling, LOD swaps, or eviction.

Distant detail uses cached/precomputed per-chunk LODs. Missing LODs are generated at low priority on workers with strict job/upload budgets; the previous valid chunk mesh stays active until the new LOD is ready. The legacy far-chunk renderer is therefore a replacement target, not a feature to run alongside the new manager. Optional pre-baked cluster geometry is limited to a later measured experiment for static/exported worlds, never the ordinary editable-world path.

# Engine rewrite compatibility

The replacement engine is being built beside the current app. The current renderer and world systems remain active until the new pipeline reaches feature parity.

## Systems that must be replaced or adapted

| Existing system | Compatibility with the replacement | Required action |
|---|---|---|
| `RleVoxelStorage` plus `HierarchicalVoxelWorldStore` | The hierarchy is a lazy cache/write-through layer over the RLE and microvoxel stores. It is not the new engine's one independent source of truth. | Keep current persistence working during the transition. Later import/export through an adapter; do not make the old stores live authorities inside the new engine. |
| `MicroVoxelStorage` and compressed microvoxel regions | These carry per-cell detail and large compressed descriptors that a plain material ID cannot represent. | Define a canonical voxel-cell payload before migrating custom 3D blocks and microvoxels. |
| `ChunkBuildQueue` | It prepares legacy RLE, shape, lighting, occupancy, and boundary data before worker meshing. That input contract is tied to the current world stores. | Replace its input with immutable snapshots from the new store. Keep heavy preparation and meshing off input/render threads. |
| Current near-chunk and far-chunk renderer | The existing far-chunk path and the planned merged-cluster path would compete to own the same distance bands. | Replace the old far-chunk owner with one explicit near/far representation manager. Never render an individual chunk and a cluster for the same owned region. |
| Region/cave culling and render caches | These are coupled to the current region and far-chunk draw lists. | Rebuild visibility around the new representation ownership. Port individual algorithms only after measuring and validating them. |
| GPU eviction and upload budgets | Current protection rules refer to resident/cached chunks and existing far-region resources. | Rebase budgets on near-mesh and cluster resource ownership; keep active-view protection and bounded uploads as requirements. |
| Collision occupancy projection | The current projection reads the legacy world/hierarchy. | Rebuild collision data as derived data from the new authoritative store. It must never become another world-data authority. |
| Placement, selection, undo, and project save/load | Several paths are coupled to MainWindow and the old stores. | Preserve behavior, but route new edits through engine transactions. Use explicit save/import/export adapters during migration. |

## Data-model blocker to resolve before feature migration

The first engine foundation uses one `ushort` material ID per grid cell. That is enough to validate chunk addressing, batch edits, snapshots, and revision invalidation. It is **not** yet a complete replacement for the existing data model:

- Custom 3D blocks can carry a 16³ occupancy shape and per-cell material indices.
- Microvoxels can be stored individually or as compressed repeated/uniform regions.
- Existing world/project data also has descriptors and metadata that must survive save/load and undo.

Before connecting the new store to the player-facing app, define an immutable canonical cell payload and asset/descriptor ownership that can represent ordinary blocks, custom shapes, and microvoxel detail without creating parallel authorities. The material-only store is a tested foundation, not a feature-complete migration format.

## Integration rule

Every derived system must identify the exact source chunk revisions it consumed. An edit updates the authoritative store first, invalidates affected near meshes and collision, and marks containing far clusters dirty. Jobs run from immutable snapshots. A result may publish only if all recorded source revisions still match. Render distance, transitions, GPU budgets, and resource eviction must use the same representation ownership map.

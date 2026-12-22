# Update Plans

## Completed

- Unified voxel data Step 2: added one shared `VoxelMaterialRegistry` for normal and tiny voxels; tiny world values now store `ushort` material IDs instead of `BlockDefinition` references. Project, autosave, and undo data continue to use stable block ID strings.

- Unified voxel data Step 1 audit: documented current normal, microvoxel, custom-shape, collision, rendering, and persistence representations; defined the shared logical data contract, scale-specific storage strategy, and migration invariants in `Documentation/UnifiedVoxelData.md`.
- FPS limiting preserves fractional target rates while discarding multi-frame backlog after a slow callback, preventing brief above-cap catch-up bursts.

- GPU mesh uploads are spread across frames using adaptive count and byte budgets; oversized meshes no longer block smaller queued uploads, and chunk GPU ranges grow in place when adjacent space is free.

- Replaced the `IDictionary` compatibility wrapper with a typed `RleVoxelWorld` backed directly by `RleVoxelStorage`; editor, project, undo/redo, and export paths now use the RLE world API. The separate microvoxel layer remains isolated because it uses a different coordinate scale.
- Autosave now writes versioned per-chunk RLE span files and atomically swaps a manifest; unchanged chunks are reused, removed chunks are dropped, and legacy `autosave.json` remains readable.
- Added a Worlds library with fixed search, create/load/delete controls, per-world incremental autosaves, and ZIP import/export containing a complete binary world snapshot.
- Removed Minecraft structure export and resource-pack importing; Voxel Forge now uses its built-in block textures only.
- S4: Structure files now use a block palette and RLE runs (including compact air runs) instead of one nullable entry per cell; legacy structure files are migrated on load.
- Rendering P1-P6: shared static quad indices, an opaque no-discard interior pass, front-to-back region ordering, invalidation-driven rendering with animation redraws, back-face culling disabled after startup visibility regression; reconsider only after visual verification of generated mesh winding, and per-region model-view-projection matrices.
- Chunk visibility uses conservative region and chunk frustum bounds; camera/frustum parameters are precomputed once per frame and reused without background culling jobs or per-frame allocations.
- Region occlusion culling uses a small round-robin budget of delayed OpenGL queries; stale or unavailable results draw normally, and camera, projection, or mesh changes invalidate cached occlusion.
- Greedy block meshing groups exposed faces by atlas texture layer, face direction, plane, and sunlight bucket, allowing compatible faces from different block IDs to share quads; microvoxels retain their separate fine-grid mesher.
- Distance LOD keeps regular block geometry solid and renders microvoxel detail in a separate pass with an optional 256-block (sixteen-chunk) start with a long gradual fade capped at 15% microvoxel coverage reduction; the graphics settings include a persistent toggle for A/B testing. The microvoxel LOD fade uses a screen-space ordered Bayer pattern instead of irregular hash noise; render-distance edge fading blends toward the horizon color rather than discarding fragments, keeping block silhouettes solid. Distant texture minification blends mip levels while retaining nearest-neighbor texel sampling. Disabling LOD draws all visible microvoxel detail without the LOD cutoff; normal render-distance edge fading remains active.

## Next

1. Unified voxel data Step 3: replace the per-voxel tiny-block dictionary with chunk-local palette/occupancy storage. Preserve the shared material IDs, stable serialized block IDs, micro-coordinate precision, negative-coordinate behavior, and existing render/undo APIs.
2. Add binary project round-trip tests, including malformed files and legacy JSON compatibility.
3. Add chunk-index tests for span splitting, merging, negative coordinates, and chunk-boundary edits.
4. Build and run the standalone tests on Windows, including the six-face winding regression.
5. Visually verify all generated greedy and microvoxel face windings before reconsidering back-face culling; measure idle redraw behavior and GPU frame times on the target integrated GPU.
6. Recheck autosave recovery after interrupted writes and dispatcher responsiveness with copied in-game diagnostics.

## Later

- Reduce project-loading allocations and review remaining chunk snapshots.
- Keep render performance stable during large edits and fast movement.
- Measure chunk-streaming queue efficiency and stale-result rejection under rapid camera movement.
- Validate single-file cleanup and integrated-GPU upload pacing on Windows.
- Keep documentation short and update this plan as priorities change.

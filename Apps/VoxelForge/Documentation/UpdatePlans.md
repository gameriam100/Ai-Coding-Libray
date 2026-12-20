# Update Plans

## Completed

- Replaced the `IDictionary` compatibility wrapper with a typed `RleVoxelWorld` backed directly by `RleVoxelStorage`; editor, project, undo/redo, and export paths now use the RLE world API. The separate microvoxel layer remains isolated because it uses a different coordinate scale.

## Next

1. Add binary project round-trip tests, including malformed files and legacy JSON compatibility.
2. Add chunk-index tests for span splitting, merging, negative coordinates, and chunk-boundary edits.
3. Build and run the standalone tests on Windows.
4. Recheck dispatcher responsiveness and chunk streaming with copied in-game diagnostics.

## Later

- Move autosave to the versioned binary format and save only changed chunks.
- Compress saved structures with a palette and RLE runs.
- Reduce project-loading allocations and review remaining chunk snapshots.
- Keep render performance stable during large edits and fast movement.
- Measure chunk-streaming queue efficiency and stale-result rejection under rapid camera movement.
- Validate single-file cleanup and integrated-GPU upload pacing on Windows.
- Keep documentation short and update this plan as priorities change.

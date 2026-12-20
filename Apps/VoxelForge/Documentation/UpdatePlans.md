# Update Plans

## Next

1. Finish the compressed binary project format using a block palette and RLE runs. Keep JSON loading for old projects.
2. Add chunk-index tests for span splitting, merging, negative coordinates, and chunk-boundary edits.
3. Build and run the standalone tests on Windows.
4. Recheck dispatcher responsiveness and chunk streaming with copied in-game diagnostics.

## Later

- Reduce project-loading allocations and review remaining chunk snapshots.
- Keep render performance stable during large edits and fast movement.
- Measure chunk-streaming queue efficiency and stale-result rejection under rapid camera movement.
- Validate single-file cleanup and integrated-GPU upload pacing on Windows.
- Keep documentation short and update this plan as priorities change.


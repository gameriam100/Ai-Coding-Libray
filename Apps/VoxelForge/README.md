# VoxelForge

**Version:** 1.5.106  
**For:** Windows  
**Built with:** C#, .NET 10, WPF, and OpenGL 3.3

## 1. Build and run

1. Install the **.NET 10 SDK** for Windows.
2. Download or clone this repository.
3. Open the `Apps/VoxelForge` folder.
4. Double-click `Build-EXE.bat`.
5. When it finishes, VoxelForge starts automatically.

The app is saved here:

`Apps/VoxelForge/artifacts/VoxelForge-EXE/VoxelForge.exe`

Keep the local `bin` and `obj` folders. They help later builds run faster.

## 2. 32-bit Windows build and memory budget

VoxelForge opens Blocks, Brush, Selection, Structures, Waypoints, Settings, Export and Keybinds as separate menu screens, each with a Back button. Settings has its own pages for Graphics and Performance, World Time, Controls, World and Effects. The Settings panel provides a 1 GB or 2 GB application memory-pressure budget, defaulting to 2 GB. This value adjusts VoxelForge's internal pressure thresholds for process memory, managed-heap size and chunk admission; it is not a hard CLR heap limit or a hard Windows process-memory cap. Internal pressure safeguards can still reduce the effective render distance when memory or physical-RAM pressure rises. Graphics presets configure render distance, render resolution, anti-aliasing, lighting, meshing and effects, but never change grid visibility or grid spacing. Grid size is controlled separately with 4-, 2- or 1-block spacing. The FPS setting includes a Display refresh mode that follows the monitor VoxelForge is currently on; other FPS caps are limited by that monitor's refresh rate. Frame rate and VSync remain independent from graphics presets. Empty-chunk ray picking keeps bounded traversal and derives placement face normals from the actual chunk boundary, keeping preview targets stable while moving the camera. The earlier 10/30/50% CPU/GPU resource-use selector has been removed; worker concurrency and chunk-upload scheduling use the established fixed/adaptive system.

The 2 GB setting is an internal pressure budget, not a promise that the app can reserve or allocate 2 GB on every 32-bit system. Available x86 address space, Windows memory pressure, OpenGL driver allocations and other running applications still constrain actual use. .NET 10 does not support Windows 7 or Windows 8.1; verify that the installed Windows edition is listed as supported by .NET 10 before building or running.

## 3. Render distance and chunk streaming

The render-distance setting is measured in 16-block chunks and uses one effective radius for chunk streaming, camera clipping, and grid range. The slider range is 2–31 chunks. Memory pressure may temporarily lower the effective radius; the Performance report displays both the requested and effective distance. The separate emergency freeze fallback can temporarily cap the draw pass at 96 blocks while it lowers other visual costs. Chunk loading is capped and dispatched in small batches to avoid large loading spikes.

The world streams in all three axes around the camera. The render candidate list includes a small safety margin around the selected radius so chunks at the edge are not clipped before their geometry is considered.

## 4. Chunk visibility and frame workload

The renderer no longer keeps a separate world-wide visible-candidate list. It caches only meshes currently resident in the GPU buffers, sorts that small list by render region when uploads or removals occur, and submits each region in a grouped batch. The draw pass no longer performs candidate-membership checks or per-chunk dictionary lookups.

The world streamer still limits which chunks are built and retained around the camera, preserving horizontal and vertical render distance while keeping GPU residency bounded. Hidden-face removal and greedy meshing remain at mesh-build time because removing them increases geometry and GPU work.

## 5. Lightweight sky rendering

The sky uses one full-screen triangle drawn after opaque chunks with far-depth testing. Its shader calculates a time-driven color gradient, simple sun/moon discs, and a dark below-horizon abyss. The former translucent void floor has been removed, leaving a dark below-horizon gradient beneath floating builds. The render-test toggle controls this open-void gradient. Region-level and per-chunk frustum/render-distance culling skip 32-block regions and individual 16-block chunks outside the camera view or effective range. Editor ray picking now respects the Build range slider whenever Infinite range is off, in both orbit/editor and player modes; when enabled, it reaches the visible render distance plus camera orbit offset. This prevents near-horizontal preview rays from searching the full world when the user selected a short build range. Viewport rendering is driven by WPF CompositionTarget.Rendering while the window is active. Its FPS limiter uses a refresh-rate accumulator, distributing skipped compositor callbacks across the refresh cycle so a 50 FPS target on a 60 Hz display averages 50 rather than collapsing to 30. The selected cap is clamped to the display refresh rate; selecting 120 FPS on a 60 Hz display therefore means 60 FPS maximum. The frame loop pauses when the app loses focus or closes. Full-block ray hits, placement validity, and preview occupancy checks use the chunked collision bitset instead of repeatedly querying the compressed voxel store. Raycasts now skip entire empty 16×16×16 chunks (and 256×256×256 micro-block chunks) rather than testing each empty cell along the ray. The occupancy bitset supports negative X/Z coordinates, matching the world bounds. Preview uploads are skipped when the preview is already empty. The full diagnostic test now runs once per click, retains a bounded sample history, writes compact JSON, and keeps only the three newest captures. The memory slider changes the app's internal pressure thresholds, not a hard process-memory cap. Disabling the Blocks and chunk meshes render-test pass pauses new chunk streaming and defers pending GPU chunk uploads, so it can isolate non-chunk rendering costs. The editor grid is limited to one 16×16 chunk around the active position; it does not expand with the world render distance. The full chunk-priority sort refreshes only after four chunks of movement, a world manifest change, or a render-distance change. Clouds, stars, sky geometry buffers, and sky texture allocations remain removed. Day/night colors remain driven by the existing keyframes and normalized time-of-day clock.

## 6. Batched, packed chunk rendering

The logical world chunk size remains 16×16×16. Each mesh is stored in shared growable vertex and index buffers rather than creating a separate OpenGL buffer pair for every chunk. Two-by-two-by-two logical chunks are grouped into 32×32×32 render regions. Visible meshes in each region use one `glMultiDrawElementsBaseVertex` submission with per-chunk index offsets and base vertices. OpenGL 3.3 supports this multi-draw operation without requiring OpenGL 4.x features.

The indexed mesh keeps four vertices and six 32-bit indices per quad. Its worker-built vertex format is packed to 16 bytes per vertex instead of 44 bytes in the previous float layout: positions and UVs use normalized 16-bit values, face normals use a small direction index, texture layers use 16 bits, and ambient-occlusion/sunlight values use 8 bits each. Packing runs on mesh workers, not in the render callback. Replacements receive fresh buffer ranges before old ranges are released, preventing uploads from overwriting geometry that the GPU may still be drawing.

Particle rendering already uses instanced drawing; it remains a separate pass. Diagnostics report shared buffer capacity, active chunk ranges, packed vertex stride, visible candidates, and draw submissions.

## 7. Runtime data storage — 5 steps

1. [x] **RLE storage core:** Added compact voxel runs to `Core/World/RleVoxelStorage.cs`, using 32×256×32 storage sections.
2. [x] **Connect world storage:** The world now uses an RLE-backed dictionary.
3. [x] **Update editing and saves:** Multi-block edits use grouped RLE writes. Undo/redo uses compact RLE snapshots. Project and structure loading uses batch writes, and manual project saves use a temporary file before replacing the old save.
4. [x] **Optimize vertical work:** Fill and Clear use direct vertical RLE spans. Surface transitions are read from run boundaries, and each X/Z column can cache its height and biome ID across vertical sections.
5. [ ] **Test and switch over:** RLE is connected to world storage and undo snapshots. Added deterministic regression tests and memory benchmarks; run the standalone tests and in-app Performance benchmark on Windows to complete validation.

Note: Biome IDs can be cached when supplied by a world-generation system. VoxelForge does not currently generate biomes.

## 8. Run storage and renderer tests

Run the standalone tests with the .NET 10 SDK:

`dotnet run --project Apps/VoxelForge/Tests/RleStorage.Tests.csproj -c Release`

The test project checks RLE storage, signed-coordinate collision occupancy, indexed triangle order, packed vertex quantization and 16-byte layout, region offsets for negative and positive chunk coordinates, GPU range allocation/coalescing, and chunk-visibility candidate bounds. The VoxelForge Performance benchmark measures the live editor, rendering, process memory, and audio. Run it on the target PC before comparing performance.

## 9. Where to make changes

- `UI` — windows, menus, and controls.
- `Features` — world, camera, blocks, tools, audio, and rendering.
- `Core` — shared engine systems.
- `Diagnostics` — tests and performance reports.

## 10. Important rule

Make small, focused changes. Keep working features intact. Build and test after each change.
